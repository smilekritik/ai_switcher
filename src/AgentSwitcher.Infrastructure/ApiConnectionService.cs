using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentSwitcher.Core;
using Microsoft.Data.Sqlite;

namespace AgentSwitcher.Infrastructure;

public sealed partial class ApiConnectionService(AppPaths paths, ICredentialVault vault, HttpClient http) : IApiConnectionService
{
    private string ConnectionString => new SqliteConnectionStringBuilder { DataSource = paths.Database, Pooling = false }.ToString();
    private string CodexConfig => Path.Combine(paths.CodexHome, "config.toml");
    // Resolves via CLAUDE_CONFIG_DIR (see ClaudeConfigPaths). Without this the path was the real
    // profile even under the test host, so ApplyAsync(..., Claude) rewrote the developer's own
    // settings.json (injecting a stray gateway base URL).
    private static string ClaudeSettings => ClaudeConfigPaths.Settings;
    private static string? ClaudeDesktopRoot => FindClaudeDesktopRoot();

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS api_connections (
              id TEXT PRIMARY KEY, display_name TEXT NOT NULL, base_url TEXT NOT NULL, kind INTEGER NOT NULL,
              auth_scheme INTEGER NOT NULL, targets INTEGER NOT NULL, is_active_codex INTEGER NOT NULL DEFAULT 0,
              is_active_claude INTEGER NOT NULL DEFAULT 0, created_at TEXT NOT NULL, updated_at TEXT NOT NULL);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await EnsureColumnAsync(connection, "monthly_token_limit", "INTEGER NULL DEFAULT 10000000", cancellationToken);
        await EnsureColumnAsync(connection, "monthly_tokens_used", "INTEGER NULL", cancellationToken);
        await EnsureColumnAsync(connection, "monthly_cost_usd", "REAL NULL", cancellationToken);
        await EnsureColumnAsync(connection, "balance_usd", "REAL NULL", cancellationToken);
        await EnsureColumnAsync(connection, "usage_updated_at", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(connection, "usage_message", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        await EnsureColumnAsync(connection, "custom_balance_url", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(connection, "connection_status", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, "usage_status", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, "status_detail", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        await ReconcileClaudeActiveStateAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ApiConnectionProfile>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM api_connections ORDER BY updated_at DESC";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<ApiConnectionProfile>();
        while (await reader.ReadAsync(cancellationToken))
            result.Add(Read(reader));
        return result;
    }

    public async Task<ApiConnectionProfile?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM api_connections WHERE id=$id";
        command.Parameters.AddWithValue("$id", id.ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    public async Task<ApiConnectionProfile> SaveAsync(
        ApiConnectionProfile profile,
        string? apiKey,
        string? usageApiKey = null,
        CancellationToken cancellationToken = default)
    {
        Validate(profile);
        var existing = await GetAsync(profile.Id, cancellationToken);
        if (string.IsNullOrWhiteSpace(apiKey) && (existing is null || !await vault.ExistsAsync(profile.Id, cancellationToken)))
            throw new InvalidOperationException("Введите API-ключ.");

        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            var bytes = Encoding.UTF8.GetBytes(apiKey.Trim());
            try { await vault.SaveAsync(profile.Id, bytes, cancellationToken); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        if (!string.IsNullOrWhiteSpace(usageApiKey))
        {
            var bytes = Encoding.UTF8.GetBytes(usageApiKey.Trim());
            try { await vault.SaveNamedAsync(profile.Id, "usage", bytes, cancellationToken); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }

        var now = DateTimeOffset.UtcNow;
        var customBalance = string.IsNullOrWhiteSpace(profile.CustomBalanceUrl) ? null : profile.CustomBalanceUrl.Trim();
        var saved = profile with
        {
            BaseUrl = profile.BaseUrl.TrimEnd('/'),
            CustomBalanceUrl = customBalance,
            CreatedAt = existing?.CreatedAt ?? now,
            UpdatedAt = now
        };

        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO api_connections(id,display_name,base_url,kind,auth_scheme,targets,is_active_codex,is_active_claude,created_at,updated_at,monthly_token_limit,custom_balance_url,connection_status,usage_status,status_detail)
            VALUES($id,$name,$url,$kind,$auth,$targets,$codex,$claude,$created,$updated,$token_limit,$custom_balance,$conn_status,$usage_status,$status_detail)
            ON CONFLICT(id) DO UPDATE SET display_name=$name,base_url=$url,kind=$kind,auth_scheme=$auth,targets=$targets,
              monthly_token_limit=$token_limit,custom_balance_url=$custom_balance,connection_status=$conn_status,usage_status=$usage_status,status_detail=$status_detail,updated_at=$updated
            """;
        Add(command, "$id", saved.Id.ToString());
        Add(command, "$name", saved.DisplayName.Trim());
        Add(command, "$url", saved.BaseUrl);
        Add(command, "$kind", (int)saved.Kind);
        Add(command, "$auth", (int)saved.AuthScheme);
        Add(command, "$targets", (int)saved.Targets);
        Add(command, "$codex", saved.IsActiveCodex ? 1 : 0);
        Add(command, "$claude", saved.IsActiveClaude ? 1 : 0);
        Add(command, "$created", saved.CreatedAt.ToString("O"));
        Add(command, "$updated", saved.UpdatedAt.ToString("O"));
        Add(command, "$token_limit", saved.MonthlyTokenLimit is null ? DBNull.Value : saved.MonthlyTokenLimit.Value);
        Add(command, "$custom_balance", (object?)saved.CustomBalanceUrl ?? DBNull.Value);
        Add(command, "$conn_status", (int)saved.ConnectionStatus);
        Add(command, "$usage_status", (int)saved.UsageStatus);
        Add(command, "$status_detail", saved.StatusDetail);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return saved;
    }

    public async Task<ApiConnectionProfile> UpdateStatusAsync(
        Guid id,
        ApiConnectionStatus connectionStatus,
        ApiUsageStatus usageStatus,
        string statusDetail,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetAsync(id, cancellationToken) ?? throw new InvalidOperationException("API-подключение не найдено.");
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE api_connections SET
              connection_status=$conn_status,
              usage_status=$usage_status,
              status_detail=$status_detail,
              updated_at=$updated
            WHERE id=$id
            """;
        Add(command, "$conn_status", (int)connectionStatus);
        Add(command, "$usage_status", (int)usageStatus);
        Add(command, "$status_detail", statusDetail);
        Add(command, "$updated", DateTimeOffset.UtcNow.ToString("O"));
        Add(command, "$id", id.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken);
        return profile with
        {
            ConnectionStatus = connectionStatus,
            UsageStatus = usageStatus,
            StatusDetail = statusDetail,
            UpdatedAt = DateTimeOffset.UtcNow
        };
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var profile = await GetAsync(id, cancellationToken);
        if (profile is null) return;
        if (profile.IsActiveCodex || profile.IsActiveClaude)
            throw new InvalidOperationException("Сначала отключите активное API-подключение от используемых приложений.");
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM api_connections WHERE id=$id";
        command.Parameters.AddWithValue("$id", id.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken);
        await vault.DeleteAsync(id, cancellationToken);
    }

    public async Task<ApiConnectionTestResult> TestAsync(
        ApiConnectionProfile profile,
        string? apiKey,
        string? usageApiKey = null,
        CancellationToken cancellationToken = default)
    {
        Validate(profile);
        byte[]? stored = null;
        try
        {
            var key = apiKey?.Trim();
            if (string.IsNullOrEmpty(key))
            {
                stored = await vault.ReadAsync(profile.Id, cancellationToken);
                key = Encoding.UTF8.GetString(stored);
            }

            // 1. Separate Inference Endpoint Validation
            var connStatus = ApiConnectionStatus.Connected;
            string? techDetail = null;
            var targetMessages = new List<string>();

            if (profile.Targets.HasFlag(ApiTarget.Codex))
            {
                var codexUrl = ModelsUrl(profile.BaseUrl, false);
                using var req = new HttpRequestMessage(HttpMethod.Get, codexUrl);
                if (profile.AuthScheme == ApiAuthScheme.ApiKey)
                    req.Headers.TryAddWithoutValidation("x-api-key", key);
                else
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

                try
                {
                    using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                    var code = (int)resp.StatusCode;
                    if (code is 401 or 403)
                    {
                        connStatus = ApiConnectionStatus.InvalidCredentials;
                        techDetail = $"Codex: HTTP {code}";
                        targetMessages.Add($"Codex: Неверный API-ключ (HTTP {code})");
                    }
                    else if (!resp.IsSuccessStatusCode)
                    {
                        connStatus = ApiConnectionStatus.ValidationFailed;
                        techDetail = $"Codex: HTTP {code}";
                        targetMessages.Add($"Codex: Ошибка проверки (HTTP {code})");
                    }
                    else
                    {
                        targetMessages.Add("Codex: подключение и ключ проверены.");
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
                {
                    connStatus = ApiConnectionStatus.Unreachable;
                    techDetail = ex.Message;
                    targetMessages.Add($"Codex: Шлюз недоступен ({ex.Message})");
                }
            }

            if (profile.Targets.HasFlag(ApiTarget.Claude) && connStatus != ApiConnectionStatus.InvalidCredentials && connStatus != ApiConnectionStatus.Unreachable)
            {
                var claudeUrl = profile.BaseUrl.TrimEnd('/');
                using var req = new HttpRequestMessage(HttpMethod.Get, claudeUrl);
                try
                {
                    using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                    var code = (int)resp.StatusCode;
                    if (code >= 500)
                    {
                        connStatus = ApiConnectionStatus.ValidationFailed;
                        techDetail = $"Claude: HTTP {code}";
                        targetMessages.Add($"Claude: Ошибка шлюза (HTTP {code})");
                    }
                    else
                    {
                        targetMessages.Add("Claude: endpoint доступен; ключ будет проверен первым запросом Claude.");
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
                {
                    connStatus = ApiConnectionStatus.Unreachable;
                    techDetail = ex.Message;
                    targetMessages.Add($"Claude: Шлюз недоступен ({ex.Message})");
                }
            }

            // If inference connection failed, return immediately without conflating usage
            if (connStatus != ApiConnectionStatus.Connected)
            {
                var failMessage = string.Join("; ", targetMessages);
                try { await UpdateStatusAsync(profile.Id, connStatus, ApiUsageStatus.Unknown, techDetail ?? failMessage, cancellationToken); } catch { }
                return new ApiConnectionTestResult(false, failMessage, connStatus, ApiUsageStatus.Unknown, techDetail ?? "");
            }

            // 2. Separate Usage / Balance Endpoint Probing (Optional)
            var usageStatus = ApiUsageStatus.Unknown;
            string usageMessage = "";
            try
            {
                var usageSnapshot = await ProbeUsageAsync(profile, key, usageApiKey, cancellationToken);
                await SaveUsageAsync(usageSnapshot, cancellationToken);
                usageStatus = usageSnapshot.Success ? ApiUsageStatus.Available : (usageSnapshot.Message.Contains("unsupported", StringComparison.OrdinalIgnoreCase) || usageSnapshot.Message.Contains("не поддерживается", StringComparison.OrdinalIgnoreCase) || usageSnapshot.Message.Contains("неподдерживаем", StringComparison.OrdinalIgnoreCase) ? ApiUsageStatus.Unsupported : ApiUsageStatus.Unavailable);
                usageMessage = usageSnapshot.Message;
            }
            catch (Exception ex)
            {
                usageStatus = ApiUsageStatus.Unavailable;
                usageMessage = $"Баланс: {ex.Message}";
            }

            var combinedPrimary = connStatus switch
            {
                ApiConnectionStatus.Connected when usageStatus == ApiUsageStatus.Available => "Подключено · Баланс обновлён",
                ApiConnectionStatus.Connected when usageStatus == ApiUsageStatus.Unsupported => "Подключено · Формат баланса не поддерживается",
                ApiConnectionStatus.Connected => "Подключено · Баланс недоступен",
                _ => "Проверка завершена"
            };

            var fullReport = string.Join(Environment.NewLine, targetMessages.Append(usageMessage));
            try { await UpdateStatusAsync(profile.Id, connStatus, usageStatus, techDetail ?? usageMessage, cancellationToken); } catch { }

            return new ApiConnectionTestResult(
                Success: true,
                Message: fullReport,
                ConnectionStatus: connStatus,
                UsageStatus: usageStatus,
                TechnicalDetail: techDetail ?? "");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException or FileNotFoundException)
        {
            var status = ex is UriFormatException ? ApiConnectionStatus.ValidationFailed : ApiConnectionStatus.Unreachable;
            try { await UpdateStatusAsync(profile.Id, status, ApiUsageStatus.Unknown, ex.Message, cancellationToken); } catch { }
            return new ApiConnectionTestResult(false, ex.Message, status, ApiUsageStatus.Unknown, ex.Message);
        }
        finally
        {
            if (stored is not null) CryptographicOperations.ZeroMemory(stored);
        }
    }

    public async Task<ApiUsageSnapshot> RefreshUsageAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var profile = await GetAsync(id, cancellationToken) ?? throw new InvalidOperationException("API-подключение не найдено.");
        byte[]? inferenceBytes = null;
        byte[]? usageBytes = null;
        try
        {
            inferenceBytes = await vault.ReadAsync(id, cancellationToken);
            var inferenceKey = Encoding.UTF8.GetString(inferenceBytes);
            string? usageKey = null;
            if (await vault.ExistsNamedAsync(id, "usage", cancellationToken))
            {
                usageBytes = await vault.ReadNamedAsync(id, "usage", cancellationToken);
                usageKey = Encoding.UTF8.GetString(usageBytes);
            }

            var snapshot = await ProbeUsageAsync(profile, inferenceKey, usageKey, cancellationToken);
            await SaveUsageAsync(snapshot, cancellationToken);

            var usageStatus = snapshot.Success ? ApiUsageStatus.Available : (snapshot.Message.Contains("не поддерживается", StringComparison.OrdinalIgnoreCase) || snapshot.Message.Contains("неподдерживаем", StringComparison.OrdinalIgnoreCase) || snapshot.Message.Contains("unsupported", StringComparison.OrdinalIgnoreCase) ? ApiUsageStatus.Unsupported : ApiUsageStatus.Unavailable);
            try
            {
                var connStatus = profile.ConnectionStatus == ApiConnectionStatus.NotTested ? ApiConnectionStatus.Connected : profile.ConnectionStatus;
                await UpdateStatusAsync(profile.Id, connStatus, usageStatus, snapshot.Message, cancellationToken);
            }
            catch { }

            return snapshot;
        }
        finally
        {
            if (inferenceBytes is not null) CryptographicOperations.ZeroMemory(inferenceBytes);
            if (usageBytes is not null) CryptographicOperations.ZeroMemory(usageBytes);
        }
    }

    public async Task<ApiApplyResult> ApplyAsync(Guid id, ApiTarget targets, CancellationToken cancellationToken = default)
    {
        var profile = await GetAsync(id, cancellationToken) ?? throw new InvalidOperationException("API-подключение не найдено.");
        if (profile.MonthlyTokenLimit is not null)
        {
            var tokens = profile.MonthlyTokensUsed;
            if (profile.UsageUpdatedAt is null || DateTimeOffset.UtcNow - profile.UsageUpdatedAt > TimeSpan.FromMinutes(1))
                tokens = (await RefreshUsageAsync(id, cancellationToken)).MonthlyTokensUsed ?? tokens;
            if (tokens is not null && tokens >= profile.MonthlyTokenLimit)
                throw new InvalidOperationException($"Месячный лимит {profile.MonthlyTokenLimit:N0} токенов исчерпан. Увеличьте лимит или выберите ∞.");
        }

        targets &= profile.Targets;
        if (targets == ApiTarget.None)
            throw new InvalidOperationException("Не выбрано приложение для подключения.");

        var targetResults = new List<ApiTargetApplyResult>();

        if (targets.HasFlag(ApiTarget.Codex))
        {
            try
            {
                if (profile.AuthScheme != ApiAuthScheme.Bearer)
                    throw new InvalidOperationException("Codex поддерживает только Bearer-аутентификацию.");
                await ApplyCodexAsync(profile, cancellationToken);
                targetResults.Add(new(ApiTarget.Codex, true, "Конфигурация Codex успешно обновлена."));
            }
            catch (Exception ex)
            {
                targetResults.Add(new(ApiTarget.Codex, false, $"Ошибка применения Codex: {ex.Message}"));
            }
        }

        if (targets.HasFlag(ApiTarget.Claude))
        {
            try
            {
                await ApplyClaudeAsync(profile, cancellationToken);
                targetResults.Add(new(ApiTarget.Claude, true, "Конфигурация Claude успешно обновлена."));
            }
            catch (Exception ex)
            {
                targetResults.Add(new(ApiTarget.Claude, false, $"Ошибка применения Claude: {ex.Message}"));
            }
        }

        var codexSuccess = targetResults.Any(r => r.Target == ApiTarget.Codex && r.Success);
        var claudeSuccess = targetResults.Any(r => r.Target == ApiTarget.Claude && r.Success);

        await using var connection = await OpenAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);
        if (codexSuccess)
            await SetActiveAsync(connection, (SqliteTransaction)tx, id, "is_active_codex", cancellationToken);
        if (claudeSuccess)
            await SetActiveAsync(connection, (SqliteTransaction)tx, id, "is_active_claude", cancellationToken);
        await tx.CommitAsync(cancellationToken);

        var overallSuccess = targetResults.All(r => r.Success);
        var partialSuccess = targetResults.Any(r => r.Success) && !overallSuccess;
        var summary = string.Join(" ", targetResults.Select(r => r.Message));

        return new ApiApplyResult(overallSuccess, partialSuccess, targetResults, summary);
    }

    public async Task DeactivateAsync(ApiTarget targets, CancellationToken cancellationToken = default)
    {
        if (targets.HasFlag(ApiTarget.Codex))
            await RestoreBackupAsync(CodexConfig, cancellationToken);
        if (targets.HasFlag(ApiTarget.Claude))
        {
            await RestoreBackupAsync(ClaudeSettings, cancellationToken);
            await RestoreClaudeDesktopAsync(cancellationToken);
        }

        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        var sets = new List<string>();
        if (targets.HasFlag(ApiTarget.Codex)) sets.Add("is_active_codex=0");
        if (targets.HasFlag(ApiTarget.Claude)) sets.Add("is_active_claude=0");
        if (sets.Count > 0)
        {
            command.CommandText = "UPDATE api_connections SET " + string.Join(',', sets);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private async Task ApplyCodexAsync(ApiConnectionProfile profile, CancellationToken ct)
    {
        Directory.CreateDirectory(paths.CodexHome);
        var text = File.Exists(CodexConfig) ? await File.ReadAllTextAsync(CodexConfig, ct) : "";
        EnsureOriginalBackup(CodexConfig);
        text = ManagedCodexBlock().Replace(text, "").TrimEnd();
        var firstTable = Regex.Match(text, "(?m)^\\s*\\[");
        var prefix = firstTable.Success ? text[..firstTable.Index] : text;
        var suffix = firstTable.Success ? text[firstTable.Index..] : "";
        prefix = RootProvider().IsMatch(prefix)
            ? RootProvider().Replace(prefix, "model_provider = \"agent_switcher\"")
            : "model_provider = \"agent_switcher\"\r\n" + prefix;
        var exe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName
            ?? throw new InvalidOperationException("Не найден путь Agent Switcher.");
        var block = $"""

            # BEGIN AGENT SWITCHER API
            [model_providers.agent_switcher]
            name = {Toml(profile.DisplayName)}
            base_url = {Toml(profile.BaseUrl)}
            wire_api = "responses"

            [model_providers.agent_switcher.auth]
            command = {Toml(exe)}
            args = ["--credential-helper", "{profile.Id:D}"]
            # END AGENT SWITCHER API
            """;
        await AtomicWriteAsync(CodexConfig, (prefix.TrimEnd() + Environment.NewLine + suffix.TrimStart() + block).Trim() + Environment.NewLine, ct);
    }

    private async Task ApplyClaudeAsync(ApiConnectionProfile profile, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(ClaudeSettings)!;
        Directory.CreateDirectory(directory);
        JsonObject root;
        try { root = File.Exists(ClaudeSettings) ? JsonNode.Parse(await File.ReadAllTextAsync(ClaudeSettings, ct))?.AsObject() ?? new() : new(); }
        catch (JsonException ex) { throw new InvalidOperationException("Файл Claude settings.json содержит ошибку JSON.", ex); }
        EnsureOriginalBackup(ClaudeSettings);
        var env = root["env"] as JsonObject ?? new JsonObject();
        root["env"] = env;
        env["ANTHROPIC_BASE_URL"] = profile.BaseUrl;
        env.Remove("ANTHROPIC_AUTH_TOKEN");
        env.Remove("ANTHROPIC_API_KEY");
        var exe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName
            ?? throw new InvalidOperationException("Не найден путь Agent Switcher.");
        root["apiKeyHelper"] = $"\"{exe}\" --credential-helper {profile.Id:D}";
        await AtomicWriteAsync(ClaudeSettings, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine, ct);
        var secret = await vault.ReadAsync(profile.Id, ct);
        try { await ApplyClaudeDesktopAsync(profile, Encoding.UTF8.GetString(secret), ct); }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    private static async Task ApplyClaudeDesktopAsync(ApiConnectionProfile profile, string apiKey, CancellationToken ct)
    {
        var desktopRoot = ClaudeDesktopRoot;
        if (desktopRoot is null) return;

        var library = Path.Combine(desktopRoot, "configLibrary");
        Directory.CreateDirectory(library);
        var desktopStatePath = Path.Combine(desktopRoot, "claude_desktop_config.json");
        var metaPath = Path.Combine(library, "_meta.json");
        JsonObject meta;
        try { meta = File.Exists(metaPath) ? JsonNode.Parse(await File.ReadAllTextAsync(metaPath, ct))?.AsObject() ?? new() : new(); }
        catch (JsonException ex) { throw new InvalidOperationException("Локальная конфигурация Claude Desktop содержит ошибку JSON.", ex); }

        var appliedId = meta["appliedId"]?.GetValue<string>();
        if (!Guid.TryParse(appliedId, out var parsedId))
        {
            parsedId = Guid.NewGuid();
            appliedId = parsedId.ToString("D");
            meta["appliedId"] = appliedId;
            meta["entries"] = new JsonArray(new JsonObject { ["id"] = appliedId, ["name"] = "Agent Switcher" });
        }
        else if (meta["entries"] is not JsonArray entries || !entries.OfType<JsonObject>().Any(x => x["id"]?.GetValue<string>() == appliedId))
        {
            meta["entries"] = new JsonArray(new JsonObject { ["id"] = appliedId, ["name"] = "Agent Switcher" });
        }

        var configPath = Path.Combine(library, parsedId.ToString("D") + ".json");
        JsonObject config;
        try { config = File.Exists(configPath) ? JsonNode.Parse(await File.ReadAllTextAsync(configPath, ct))?.AsObject() ?? new() : new(); }
        catch (JsonException ex) { throw new InvalidOperationException("Профиль Claude Desktop содержит ошибку JSON.", ex); }

        EnsureOriginalBackup(metaPath);
        EnsureOriginalBackup(configPath);
        EnsureOriginalBackup(desktopStatePath);
        config["inferenceCredentialKind"] = "static";
        config.Remove("inferenceCredentialHelper");
        config.Remove("inferenceCredentialHelperTtlSec");
        config.Remove("inferenceCredentialHelperTimeoutSec");
        config.Remove("inferenceCredentialHelperSilentRefreshEnabled");

        if (profile.Kind == ApiConnectionKind.OfficialAnthropic)
        {
            config["inferenceProvider"] = "anthropic";
            config["inferenceAnthropicApiKey"] = apiKey;
            config.Remove("inferenceGatewayApiKey");
            config.Remove("inferenceGatewayBaseUrl");
            config.Remove("inferenceGatewayAuthScheme");
        }
        else
        {
            config["inferenceProvider"] = "gateway";
            config["inferenceGatewayApiKey"] = apiKey;
            config.Remove("inferenceAnthropicApiKey");
            config["inferenceGatewayBaseUrl"] = profile.BaseUrl;
            config["inferenceGatewayAuthScheme"] = profile.AuthScheme == ApiAuthScheme.ApiKey ? "x-api-key" : "bearer";
        }

        if (config["userContentRendererUrl"] is JsonValue renderer &&
            renderer.TryGetValue<string>(out var rendererUrl) &&
            !Uri.TryCreate(rendererUrl, UriKind.Absolute, out var rendererUri))
            config.Remove("userContentRendererUrl");

        await AtomicWriteAsync(configPath, config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine, ct);
        await AtomicWriteAsync(metaPath, meta.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine, ct);

        JsonObject desktopState;
        try { desktopState = File.Exists(desktopStatePath) ? JsonNode.Parse(await File.ReadAllTextAsync(desktopStatePath, ct))?.AsObject() ?? new() : new(); }
        catch (JsonException ex) { throw new InvalidOperationException("Файл состояния Claude Desktop содержит ошибку JSON.", ex); }
        desktopState["deploymentMode"] = "3p";
        desktopState.Remove("awaitingSignIn");
        await AtomicWriteAsync(desktopStatePath, desktopState.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine, ct);

        if (!await IsClaudeDesktopAppliedAsync(profile, ct))
            throw new InvalidOperationException("Claude Desktop не подтвердил локальную конфигурацию API.");
    }

    private static async Task RestoreClaudeDesktopAsync(CancellationToken ct)
    {
        var desktopRoot = ClaudeDesktopRoot;
        if (desktopRoot is null) return;
        var library = Path.Combine(desktopRoot, "configLibrary");
        var metaPath = Path.Combine(library, "_meta.json");
        string? appliedId = null;
        try
        {
            if (File.Exists(metaPath)) appliedId = JsonNode.Parse(await File.ReadAllTextAsync(metaPath, ct))?["appliedId"]?.GetValue<string>();
        }
        catch (JsonException) { }
        if (Guid.TryParse(appliedId, out var parsedId))
            await RestoreBackupAsync(Path.Combine(library, parsedId.ToString("D") + ".json"), ct);
        await RestoreBackupAsync(metaPath, ct);
        await RestoreBackupAsync(Path.Combine(desktopRoot, "claude_desktop_config.json"), ct);
    }

    private async Task ReconcileClaudeActiveStateAsync(CancellationToken ct)
    {
        if (ClaudeDesktopRoot is null) return;
        await using var connection = await OpenAsync(ct);
        var query = connection.CreateCommand();
        query.CommandText = "SELECT * FROM api_connections WHERE is_active_claude=1 LIMIT 1";
        await using var reader = await query.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return;
        var active = Read(reader);
        await reader.DisposeAsync();
        if (await IsClaudeDesktopAppliedAsync(active, ct)) return;
        var clear = connection.CreateCommand();
        clear.CommandText = "UPDATE api_connections SET is_active_claude=0";
        await clear.ExecuteNonQueryAsync(ct);
    }

    private static async Task<bool> IsClaudeDesktopAppliedAsync(ApiConnectionProfile profile, CancellationToken ct)
    {
        var desktopRoot = ClaudeDesktopRoot;
        if (desktopRoot is null) return true;
        try
        {
            var statePath = Path.Combine(desktopRoot, "claude_desktop_config.json");
            if (!File.Exists(statePath)) return false;
            var state = JsonNode.Parse(await File.ReadAllTextAsync(statePath, ct));
            if (state?["deploymentMode"]?.GetValue<string>() != "3p") return false;

            var library = Path.Combine(desktopRoot, "configLibrary");
            var meta = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(library, "_meta.json"), ct));
            if (!Guid.TryParse(meta?["appliedId"]?.GetValue<string>(), out var id)) return false;
            var config = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(library, id.ToString("D") + ".json"), ct));
            var expectedProvider = profile.Kind == ApiConnectionKind.OfficialAnthropic ? "anthropic" : "gateway";
            if (config?["inferenceProvider"]?.GetValue<string>() != expectedProvider) return false;
            if (config["inferenceCredentialKind"]?.GetValue<string>() != "static") return false;
            var keyName = expectedProvider == "anthropic" ? "inferenceAnthropicApiKey" : "inferenceGatewayApiKey";
            if (string.IsNullOrWhiteSpace(config[keyName]?.GetValue<string>())) return false;
            if (expectedProvider == "gateway" && !string.Equals(config["inferenceGatewayBaseUrl"]?.GetValue<string>()?.TrimEnd('/'), profile.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static string? FindClaudeDesktopRoot()
    {
        var overridden = Environment.GetEnvironmentVariable("AGENT_SWITCHER_CLAUDE_3P_ROOT");
        if (!string.IsNullOrWhiteSpace(overridden)) return Path.GetFullPath(overridden);
        var packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
        if (!Directory.Exists(packages)) return null;
        return Directory.EnumerateDirectories(packages, "Claude_*")
            .Select(x => Path.Combine(x, "LocalCache", "Local", "Claude-3p"))
            .OrderByDescending(Directory.Exists)
            .FirstOrDefault();
    }

    private async Task<ApiUsageSnapshot> ProbeUsageAsync(ApiConnectionProfile profile, string inferenceKey, string? usageKey, CancellationToken ct)
    {
        var key = string.IsNullOrWhiteSpace(usageKey) ? inferenceKey : usageKey.Trim();

        // If custom balance URL is provided, prefer probing that endpoint first
        if (!string.IsNullOrWhiteSpace(profile.CustomBalanceUrl))
        {
            return await ProbeCustomBalanceAsync(profile, key, ct);
        }

        return profile.Kind switch
        {
            ApiConnectionKind.OfficialOpenAi => await ProbeOpenAiUsageAsync(profile, key, usageKey is not null, ct),
            ApiConnectionKind.OfficialAnthropic => await ProbeAnthropicUsageAsync(profile, key, usageKey is not null, ct),
            _ => await ProbeGatewayUsageAsync(profile, key, ct)
        };
    }

    private async Task<ApiUsageSnapshot> ProbeCustomBalanceAsync(ApiConnectionProfile profile, string key, CancellationToken ct)
    {
        var url = profile.CustomBalanceUrl!;
        var response = await GetJsonAsync(url, key, profile.AuthScheme, false, ct);
        using (response.Document)
        {
            if (response.Document is null)
            {
                var detail = response.Status > 0 ? $" (HTTP {response.Status})" : "";
                return FailedUsage(profile.Id, $"Пользовательский endpoint баланса недоступен{detail}.");
            }

            var root = response.Document.RootElement;
            if (TryReadGatewayUsage(root, url, out var tokens, out var spent, out var balance))
            {
                return SuccessfulUsage(profile.Id, tokens, spent, balance, "Пользовательский endpoint: остаток и расход обновлены.");
            }

            return FailedUsage(profile.Id, "Пользовательский endpoint вернул неподдерживаемый формат данных.");
        }
    }

    private async Task<ApiUsageSnapshot> ProbeOpenAiUsageAsync(ApiConnectionProfile profile, string key, bool separateUsageKey, CancellationToken ct)
    {
        var start = new DateTimeOffset(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var end = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var root = profile.BaseUrl.TrimEnd('/');
        if (!root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) root += "/v1";
        var usageUrl = $"{root}/organization/usage/completions?start_time={start}&end_time={end}&bucket_width=1d&limit=31";
        var costUrl = $"{root}/organization/costs?start_time={start}&end_time={end}&bucket_width=1d&limit=31";
        var usage = await GetJsonAsync(usageUrl, key, ApiAuthScheme.Bearer, false, ct);
        var costs = await GetJsonAsync(costUrl, key, ApiAuthScheme.Bearer, false, ct);
        if (usage.Document is null && costs.Document is null)
        {
            var hint = separateUsageKey ? "Admin API не вернул статистику." : "Добавьте отдельный OpenAI Admin key в поле статистики.";
            return FailedUsage(profile.Id, $"OpenAI usage недоступен (HTTP {Math.Max(usage.Status, costs.Status)}). {hint}");
        }
        using (usage.Document) using (costs.Document)
        {
            var tokens = usage.Document is null ? null : TotalTokens(usage.Document.RootElement);
            var spent = costs.Document is null ? null : SumAmountValues(costs.Document.RootElement, cents: false);
            return SuccessfulUsage(profile.Id, tokens, spent, null, "OpenAI: usage за текущий месяц обновлён.");
        }
    }

    private async Task<ApiUsageSnapshot> ProbeAnthropicUsageAsync(ApiConnectionProfile profile, string key, bool separateUsageKey, CancellationToken ct)
    {
        var start = new DateTimeOffset(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var end = DateTimeOffset.UtcNow;
        var root = profile.BaseUrl.TrimEnd('/');
        var usageUrl = $"{root}/v1/organizations/usage_report/messages?starting_at={Uri.EscapeDataString(start.ToString("O"))}&ending_at={Uri.EscapeDataString(end.ToString("O"))}&bucket_width=1d&limit=31";
        var costUrl = $"{root}/v1/organizations/cost_report?starting_at={Uri.EscapeDataString(start.ToString("O"))}&ending_at={Uri.EscapeDataString(end.ToString("O"))}&bucket_width=1d&limit=31";
        var usage = await GetJsonAsync(usageUrl, key, ApiAuthScheme.ApiKey, true, ct);
        var costs = await GetJsonAsync(costUrl, key, ApiAuthScheme.ApiKey, true, ct);
        if (usage.Document is null && costs.Document is null)
        {
            var hint = separateUsageKey ? "Admin API не вернул статистику." : "Добавьте отдельный Anthropic Admin key в поле статистики.";
            return FailedUsage(profile.Id, $"Anthropic usage недоступен (HTTP {Math.Max(usage.Status, costs.Status)}). {hint}");
        }
        using (usage.Document) using (costs.Document)
        {
            var tokens = usage.Document is null ? null : TotalTokens(usage.Document.RootElement);
            var spent = costs.Document is null ? null : SumAmountValues(costs.Document.RootElement, cents: true);
            return SuccessfulUsage(profile.Id, tokens, spent, null, "Anthropic: usage за текущий месяц обновлён.");
        }
    }

    private async Task<ApiUsageSnapshot> ProbeGatewayUsageAsync(ApiConnectionProfile profile, string key, CancellationToken ct)
    {
        var baseUrl = profile.BaseUrl.TrimEnd('/');
        var origin = new Uri(baseUrl).GetLeftPart(UriPartial.Authority);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var start = new DateTimeOffset(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var candidates = new[]
        {
            origin + "/api/v1/auth/key",
            baseUrl + "/dashboard/billing/credit_grants",
            baseUrl + "/v1/dashboard/billing/credit_grants",
            origin + "/api/usage/token",
            origin + $"/api/log/self/stat?type=0&start_timestamp={start}&end_timestamp={now}",
            baseUrl + "/usage",
            baseUrl + "/balance"
        }.Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var url in candidates)
        {
            var response = await GetJsonAsync(url, key, profile.AuthScheme, false, ct);
            using (response.Document)
            {
                if (response.Document is null) continue;
                var root = response.Document.RootElement;
                if (TryReadGatewayUsage(root, url, out var tokens, out var spent, out var balance))
                    return SuccessfulUsage(profile.Id, tokens, spent, balance, "Шлюз: доступный остаток и usage обновлены.");
            }
        }

        return FailedUsage(profile.Id, "Провайдер не отдаёт баланс/токены по стандартным endpoint-адресам.");
    }

    private async Task<(int Status, JsonDocument? Document)> GetJsonAsync(
        string url,
        string key,
        ApiAuthScheme scheme,
        bool anthropic,
        CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (scheme == ApiAuthScheme.ApiKey)
                request.Headers.TryAddWithoutValidation("x-api-key", key);
            else
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

            if (anthropic)
                request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");

            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true)
                return (status, null);

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            return (status, await JsonDocument.ParseAsync(stream, cancellationToken: ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return (0, null);
        }
    }

    private async Task SaveUsageAsync(ApiUsageSnapshot snapshot, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE api_connections SET
              monthly_tokens_used=COALESCE($tokens,monthly_tokens_used),
              monthly_cost_usd=COALESCE($cost,monthly_cost_usd),
              balance_usd=COALESCE($balance,balance_usd),
              usage_updated_at=$updated,usage_message=$message
            WHERE id=$id
            """;
        Add(command, "$tokens", snapshot.MonthlyTokensUsed is null ? DBNull.Value : snapshot.MonthlyTokensUsed.Value);
        Add(command, "$cost", snapshot.MonthlyCostUsd is null ? DBNull.Value : snapshot.MonthlyCostUsd.Value);
        Add(command, "$balance", snapshot.BalanceUsd is null ? DBNull.Value : snapshot.BalanceUsd.Value);
        Add(command, "$updated", snapshot.FetchedAt.ToString("O"));
        Add(command, "$message", snapshot.Message);
        Add(command, "$id", snapshot.ProfileId.ToString());
        await command.ExecuteNonQueryAsync(ct);
    }

    public static bool TryReadGatewayUsage(JsonElement root, string url, out long? tokens, out decimal? spent, out decimal? balance)
    {
        tokens = TotalTokens(root);
        spent = null;
        balance = null;

        var node = root;
        if (root.ValueKind == JsonValueKind.Object)
        {
            // Inspect common wrapping objects: data, usage, billing, credits, result
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object) node = data;
            else if (root.TryGetProperty("billing", out var billing) && billing.ValueKind == JsonValueKind.Object) node = billing;
            else if (root.TryGetProperty("credits", out var credits) && credits.ValueKind == JsonValueKind.Object) node = credits;
            else if (root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object) node = result;
        }

        // 1. Balance / Remaining
        if (TryDecimal(node, "balance", out var b1)) balance = b1;
        else if (TryDecimal(node, "balance_usd", out var b2)) balance = b2;
        else if (TryDecimal(node, "credits", out var b3)) balance = b3;
        else if (TryDecimal(node, "remaining", out var b4)) balance = b4;
        else if (TryDecimal(node, "limit_remaining", out var b5)) balance = b5;
        else if (TryDecimal(node, "total_available", out var b6)) balance = b6;
        else if (TryDecimal(node, "available_balance", out var b7)) balance = b7;

        // 2. Spent / Usage
        if (TryDecimal(node, "spent", out var s1)) spent = s1;
        else if (TryDecimal(node, "usage", out var s2)) spent = s2;
        else if (TryDecimal(node, "total_used", out var s3)) spent = s3;
        else if (TryDecimal(node, "used", out var s4)) spent = s4;
        else if (TryDecimal(node, "monthly_cost", out var s5)) spent = s5;

        // 3. Tokens
        if (tokens is null)
        {
            if (TryLong(node, "tokens", out var t1)) tokens = t1;
            else if (TryLong(node, "total_tokens", out var t2)) tokens = t2;
        }

        return tokens is not null || spent is not null || balance is not null;
    }

    private static long? TotalTokens(JsonElement root)
    {
        var parts = SumNamedIntegers(root, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "input_tokens", "output_tokens", "cache_creation_input_tokens", "cache_read_input_tokens" });
        if (parts > 0) return parts;
        var total = SumNamedIntegers(root, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "total_tokens" });
        return total > 0 ? total : null;
    }

    private static long SumNamedIntegers(JsonElement element, HashSet<string> names)
    {
        long sum = 0;
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
                sum += names.Contains(property.Name) && property.Value.TryGetInt64(out var value) ? value : SumNamedIntegers(property.Value, names);
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) sum += SumNamedIntegers(item, names);
        return sum;
    }

    private static decimal? SumAmountValues(JsonElement element, bool cents)
    {
        decimal sum = 0;
        var found = false;
        Walk(element);
        return found ? (cents ? sum / 100m : sum) : null;

        void Walk(JsonElement node)
        {
            if (node.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in node.EnumerateObject())
                {
                    if (property.NameEquals("amount"))
                    {
                        if (property.Value.ValueKind == JsonValueKind.Object && TryDecimal(property.Value, "value", out var value)) { sum += value; found = true; continue; }
                        if (DecimalValue(property.Value, out var direct)) { sum += direct; found = true; continue; }
                    }
                    Walk(property.Value);
                }
            }
            else if (node.ValueKind == JsonValueKind.Array)
                foreach (var item in node.EnumerateArray()) Walk(item);
        }
    }

    private static bool TryDecimal(JsonElement node, string name, out decimal value)
    {
        value = 0;
        return node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var property) && DecimalValue(property, out value);
    }

    private static bool TryLong(JsonElement node, string name, out long value)
    {
        value = 0;
        if (node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var property))
        {
            if (property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out value)) return true;
            if (property.ValueKind == JsonValueKind.String && long.TryParse(property.GetString(), out value)) return true;
        }
        return false;
    }

    private static bool DecimalValue(JsonElement node, out decimal value)
    {
        if (node.ValueKind == JsonValueKind.Number) return node.TryGetDecimal(out value);
        if (node.ValueKind == JsonValueKind.String)
            return decimal.TryParse(node.GetString(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out value);
        value = 0;
        return false;
    }

    private static ApiUsageSnapshot SuccessfulUsage(Guid id, long? tokens, decimal? cost, decimal? balance, string message) =>
        new(id, true, tokens, cost, balance, DateTimeOffset.UtcNow, message);
    private static ApiUsageSnapshot FailedUsage(Guid id, string message) =>
        new(id, false, null, null, null, DateTimeOffset.UtcNow, message);

    private static async Task EnsureColumnAsync(SqliteConnection connection, string name, string definition, CancellationToken ct)
    {
        var info = connection.CreateCommand();
        info.CommandText = "PRAGMA table_info(api_connections)";
        await using var reader = await info.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            if (reader.GetString(1).Equals(name, StringComparison.OrdinalIgnoreCase)) return;
        await reader.DisposeAsync();
        var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE api_connections ADD COLUMN {name} {definition}";
        await alter.ExecuteNonQueryAsync(ct);
    }

    private static async Task SetActiveAsync(SqliteConnection connection, SqliteTransaction tx, Guid id, string column, CancellationToken ct)
    {
        var clear = connection.CreateCommand();
        clear.Transaction = tx;
        clear.CommandText = $"UPDATE api_connections SET {column}=0";
        await clear.ExecuteNonQueryAsync(ct);

        var set = connection.CreateCommand();
        set.Transaction = tx;
        set.CommandText = $"UPDATE api_connections SET {column}=1, updated_at=$at WHERE id=$id";
        set.Parameters.AddWithValue("$id", id.ToString());
        set.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        await set.ExecuteNonQueryAsync(ct);
    }

    private static string ModelsUrl(string baseUrl, bool anthropic)
    {
        var url = baseUrl.TrimEnd('/');
        return url.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? url + "/models" : url + "/v1/models";
    }

    private static void Validate(ApiConnectionProfile p)
    {
        if (string.IsNullOrWhiteSpace(p.DisplayName))
            throw new InvalidOperationException("Введите название подключения.");
        if (!Uri.TryCreate(p.BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Base URL должен быть абсолютным HTTPS-адресом.");
        if (!string.IsNullOrWhiteSpace(p.CustomBalanceUrl))
        {
            if (!Uri.TryCreate(p.CustomBalanceUrl, UriKind.Absolute, out var customUri) || customUri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("URL баланса должен быть абсолютным HTTPS-адресом.");
        }
        if (p.Targets == ApiTarget.None)
            throw new InvalidOperationException("Выберите Codex и/или Claude.");
    }

    private static string Toml(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static void EnsureOriginalBackup(string path)
    {
        var backup = path + ".api-switcher.bak";
        if (File.Exists(backup)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path)) File.Copy(path, backup); else File.WriteAllText(backup, "");
    }

    private static async Task RestoreBackupAsync(string path, CancellationToken ct)
    {
        var backup = path + ".api-switcher.bak";
        if (!File.Exists(backup)) return;
        var original = await File.ReadAllTextAsync(backup, ct);
        if (original.Length == 0) { if (File.Exists(path)) File.Delete(path); }
        else await AtomicWriteAsync(path, original, ct);
        File.Delete(backup);
    }

    private static async Task AtomicWriteAsync(string path, string text, CancellationToken ct)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        await File.WriteAllTextAsync(temp, text, new UTF8Encoding(false), ct);
        File.Move(temp, path, true);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqliteConnection(ConnectionString);
        await c.OpenAsync(ct);
        return c;
    }

    private static void Add(SqliteCommand c, string name, object value) => c.Parameters.AddWithValue(name, value);

    private static ApiConnectionProfile Read(SqliteDataReader r)
    {
        var id = Guid.Parse(r.GetString(r.GetOrdinal("id")));
        var displayName = r.GetString(r.GetOrdinal("display_name"));
        var baseUrl = r.GetString(r.GetOrdinal("base_url"));
        var kind = (ApiConnectionKind)r.GetInt32(r.GetOrdinal("kind"));
        var authScheme = (ApiAuthScheme)r.GetInt32(r.GetOrdinal("auth_scheme"));
        var targets = (ApiTarget)r.GetInt32(r.GetOrdinal("targets"));
        var isCodex = r.GetInt32(r.GetOrdinal("is_active_codex")) == 1;
        var isClaude = r.GetInt32(r.GetOrdinal("is_active_claude")) == 1;
        var createdAt = DateTimeOffset.Parse(r.GetString(r.GetOrdinal("created_at")));
        var updatedAt = DateTimeOffset.Parse(r.GetString(r.GetOrdinal("updated_at")));

        var tokenLimit = r.IsDBNull(r.GetOrdinal("monthly_token_limit")) ? null : (long?)r.GetInt64(r.GetOrdinal("monthly_token_limit"));
        var tokensUsed = r.IsDBNull(r.GetOrdinal("monthly_tokens_used")) ? null : (long?)r.GetInt64(r.GetOrdinal("monthly_tokens_used"));
        var costUsd = r.IsDBNull(r.GetOrdinal("monthly_cost_usd")) ? null : (decimal?)r.GetDecimal(r.GetOrdinal("monthly_cost_usd"));
        var balanceUsd = r.IsDBNull(r.GetOrdinal("balance_usd")) ? null : (decimal?)r.GetDecimal(r.GetOrdinal("balance_usd"));
        var usageUpdated = r.IsDBNull(r.GetOrdinal("usage_updated_at")) ? null : (DateTimeOffset?)DateTimeOffset.Parse(r.GetString(r.GetOrdinal("usage_updated_at")));
        var usageMessage = r.GetString(r.GetOrdinal("usage_message"));

        string? customBalance = null;
        var customBalanceOrdinal = TryGetOrdinal(r, "custom_balance_url");
        if (customBalanceOrdinal >= 0 && !r.IsDBNull(customBalanceOrdinal))
            customBalance = r.GetString(customBalanceOrdinal);

        var connStatus = ApiConnectionStatus.NotTested;
        var connStatusOrdinal = TryGetOrdinal(r, "connection_status");
        if (connStatusOrdinal >= 0 && !r.IsDBNull(connStatusOrdinal))
            connStatus = (ApiConnectionStatus)r.GetInt32(connStatusOrdinal);

        var usageStatus = ApiUsageStatus.Unknown;
        var usageStatusOrdinal = TryGetOrdinal(r, "usage_status");
        if (usageStatusOrdinal >= 0 && !r.IsDBNull(usageStatusOrdinal))
            usageStatus = (ApiUsageStatus)r.GetInt32(usageStatusOrdinal);

        var statusDetail = "";
        var statusDetailOrdinal = TryGetOrdinal(r, "status_detail");
        if (statusDetailOrdinal >= 0 && !r.IsDBNull(statusDetailOrdinal))
            statusDetail = r.GetString(statusDetailOrdinal);

        return new ApiConnectionProfile(
            id, displayName, baseUrl, kind, authScheme, targets, isCodex, isClaude, createdAt, updatedAt,
            tokenLimit, tokensUsed, costUsd, balanceUsd, usageUpdated, usageMessage,
            IsActiveAntigravity: false,
            CustomBalanceUrl: customBalance,
            ConnectionStatus: connStatus,
            UsageStatus: usageStatus,
            StatusDetail: statusDetail);
    }

    private static int TryGetOrdinal(SqliteDataReader reader, string name)
    {
        for (int i = 0; i < reader.FieldCount; i++)
            if (reader.GetName(i).Equals(name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    [GeneratedRegex("(?ms)^\\s*# BEGIN AGENT SWITCHER API.*?# END AGENT SWITCHER API\\s*")]
    private static partial Regex ManagedCodexBlock();
    [GeneratedRegex("(?m)^\\s*model_provider\\s*=.*$")]
    private static partial Regex RootProvider();
}
