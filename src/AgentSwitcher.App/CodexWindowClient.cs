using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace AgentSwitcher.App;

// One app-server per profile. No shared login, project directory, or persistent thread.
internal sealed class CodexWindowClient : IAsyncDisposable
{
    private readonly Process _process;
    private readonly string _home;
    internal CodexWindowProtocol Protocol { get; }

    private static string FindCli()
    {
        var npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"npm\node_modules\@openai\codex\node_modules\@openai\codex-win32-x64\vendor\x86_64-pc-windows-msvc\bin\codex.exe");
        var desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"OpenAI\Codex\bin");
        if (Directory.Exists(desktop) && Directory.EnumerateFiles(desktop, "codex.exe", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() is { } exe) return exe;
        if (File.Exists(npm)) return npm;
        throw new FileNotFoundException("Codex CLI");
    }

    internal CodexWindowClient()
    {
        var cli = FindCli();
        _home = Directory.CreateTempSubdirectory("AgentSwitcher-Codex-").FullName;
        try
        {
            var work = Directory.CreateDirectory(Path.Combine(_home, "empty")).FullName;
            var start = new ProcessStartInfo(cli)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = work,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
            };
            foreach (var key in start.Environment.Keys.Where(k =>
                         k.StartsWith("CODEX_", StringComparison.OrdinalIgnoreCase) ||
                         k.StartsWith("OPENAI_", StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(key);
            start.Environment["CODEX_HOME"] = _home;
            start.ArgumentList.Add("app-server");
            start.ArgumentList.Add("--listen");
            start.ArgumentList.Add("stdio://");
            foreach (var setting in new[] { "cli_auth_credentials_store=\"ephemeral\"", "web_search=\"disabled\"",
                         "features.plugins=false", "features.apps=false",
                         "features.shell_tool=false", "features.multi_agent=false", "model_provider=\"openai\"" })
            {
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add(setting);
            }
            _process = Process.Start(start) ?? throw new IOException();
            _process.BeginErrorReadLine();
            Protocol = new CodexWindowProtocol(_process.StandardOutput, _process.StandardInput, work);
        }
        catch
        {
            Cleanup(_home);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _process.StandardInput.Close();
            using var timeout = new CancellationTokenSource(1500);
            await _process.WaitForExitAsync(timeout.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException)
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync();
            }
        }
        finally
        {
            _process.Dispose();
            Cleanup(_home);
        }
    }

    internal static void Cleanup(string home)
    {
        try
        {
            // Git can leave read-only pack files in a temporary plugin checkout.
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in new DirectoryInfo(home).EnumerateFiles("*", options))
                if (file.IsReadOnly) file.IsReadOnly = false;
            Directory.Delete(home, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

internal sealed class CodexWindowProtocol(TextReader reader, TextWriter writer, string work)
{
    private int _id;

    internal async Task LoginAsync(string accessToken, string accountId, CancellationToken token)
    {
        await CallAsync("initialize", new
        {
            clientInfo = new { name = "agent_switcher", title = "Agent Switcher",
                version = typeof(App).Assembly.GetName().Version!.ToString(3) },
            capabilities = new { experimentalApi = true }
        }, token);
        await WriteAsync(new { method = "initialized" }, token);
        var login = await CallAsync("account/login/start", new { type = "chatgptAuthTokens", accessToken, chatgptAccountId = accountId }, token);
        if (login.GetProperty("type").GetString() != "chatgptAuthTokens") throw new UnauthorizedAccessException();
        var account = (await CallAsync("account/read", new { refreshToken = false }, token)).GetProperty("account");
        if (account.ValueKind != JsonValueKind.Object || account.GetProperty("type").GetString() != "chatgpt")
            throw new UnauthorizedAccessException();
    }

    internal async Task<List<WindowModel>> ModelsAsync(CancellationToken token)
    {
        var list = new List<WindowModel>();
        string? cursor = null;
        do
        {
            var page = await CallAsync("model/list", new { cursor, limit = 100, includeHidden = false }, token);
            foreach (var item in page.GetProperty("data").EnumerateArray())
            {
                var id = item.GetProperty("model").GetString();
                if (string.IsNullOrWhiteSpace(id) || item.TryGetProperty("hidden", out var hidden) && hidden.GetBoolean()) continue;
                list.Add(new WindowModel(id, item.GetProperty("displayName").GetString() ?? id));
            }
            cursor = page.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
        } while (!string.IsNullOrEmpty(cursor));
        return list.DistinctBy(m => m.Id).ToList();
    }

    internal async Task<string> StartThreadAsync(string model, CancellationToken token)
    {
        var thread = await CallAsync("thread/start", new
        {
            model, modelProvider = "openai", allowProviderModelFallback = false, ephemeral = true,
            sandbox = "read-only", approvalPolicy = "never", cwd = work,
            developerInstructions = "Reply only with the number 1. Do not use tools."
        }, token);
        if (thread.GetProperty("model").GetString() != model || thread.GetProperty("modelProvider").GetString() != "openai")
            throw new NotSupportedException();
        return thread.GetProperty("thread").GetProperty("id").GetString() ?? throw new InvalidDataException();
    }

    internal async Task SendOneAsync(string model, CancellationToken token, Func<Task<bool>>? beforeSend = null)
    {
        var threadId = await StartThreadAsync(model, token);
        token.ThrowIfCancellationRequested();
        if (beforeSend != null && !await beforeSend()) throw new WindowSkippedException();
        var result = await CallAsync("turn/start", new
        {
            threadId, model, input = new[] { new { type = "text", text = "1", text_elements = Array.Empty<object>() } }
        }, token);
        var turn = result.GetProperty("turn");
        var turnId = turn.GetProperty("id").GetString();
        while (turn.GetProperty("status").GetString() == "inProgress")
        {
            var message = await ReadAsync(token);
            if (!message.TryGetProperty("method", out var method) || method.GetString() != "turn/completed") continue;
            var data = message.GetProperty("params");
            if (data.GetProperty("threadId").GetString() == threadId && data.GetProperty("turn").GetProperty("id").GetString() == turnId)
                turn = data.GetProperty("turn");
        }
        if (turn.GetProperty("status").GetString() != "completed")
        {
            if (turn.TryGetProperty("error", out var error) && ModelRejected(error)) throw new NotSupportedException();
            throw new InvalidOperationException();
        }
    }

    internal static bool ModelRejected(JsonElement error)
    {
        if (error.ValueKind != JsonValueKind.Object) return false;
        if (error.TryGetProperty("code", out var code) && code.ToString() is "model_not_found" or "unsupported_model") return true;
        if (!error.TryGetProperty("message", out var detail) || detail.ValueKind != JsonValueKind.String) return false;
        var message = detail.GetString()!.ToLowerInvariant();
        return message.Contains("model") && (message.Contains("not supported") || message.Contains("unsupported")
            || message.Contains("not found") || message.Contains("not available") || message.Contains("does not exist")
            || message.Contains("no access") || message.Contains("do not have access"));
    }

    private Task WriteAsync(object message, CancellationToken token) =>
        writer.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), token);

    private async Task<JsonElement> CallAsync(string method, object args, CancellationToken token)
    {
        var id = ++_id;
        await WriteAsync(new { id, method, @params = args }, token);
        while (true)
        {
            var reply = await ReadAsync(token);
            if (!reply.TryGetProperty("id", out var serial) || serial.ValueKind != JsonValueKind.Number || serial.GetInt32() != id) continue;
            if (reply.TryGetProperty("error", out var error))
            {
                if (method is "thread/start" or "turn/start" && ModelRejected(error)) throw new NotSupportedException();
                throw new InvalidOperationException(method);
            }
            return reply.GetProperty("result");
        }
    }

    private async Task<JsonElement> ReadAsync(CancellationToken token)
    {
        var line = await reader.ReadLineAsync(token) ?? throw new EndOfStreamException();
        var value = JsonSerializer.Deserialize<JsonElement>(line);
        if (value.TryGetProperty("id", out _) && value.TryGetProperty("method", out var request))
        {
            if (request.GetString() == "account/chatgptAuthTokens/refresh") throw new UnauthorizedAccessException();
            throw new InvalidOperationException();
        }
        return value;
    }

}
