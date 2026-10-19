using System.Text.Json;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace AgentSwitcher.Cli;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
        {
            PrintHelp();
            return 0;
        }

        var services = BuildServices();
        var repository = services.GetRequiredService<IProfileRepository>();
        await repository.InitializeAsync();
        var apiConnections = services.GetRequiredService<IApiConnectionService>();
        await apiConnections.InitializeAsync();
        var stateSync = services.GetRequiredService<IStateSyncService>();

        var command = args[0].ToLowerInvariant();
        var jsonMode = args.Any(x => x is "--json" or "-j");

        try
        {
            switch (command)
            {
                case "status":
                    return await HandleStatusAsync(services, repository, stateSync, jsonMode);

                case "list" or "ls":
                    return await HandleListAsync(repository, args, jsonMode);

                case "switch":
                    return await HandleSwitchAsync(services, repository, stateSync, args);

                case "balance":
                    return await HandleBalanceAsync(apiConnections, jsonMode);

                case "refresh":
                    return await HandleRefreshAsync(services, stateSync);

                default:
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine($"Unknown command: '{args[0]}'");
                    Console.ResetColor();
                    PrintHelp();
                    return 1;
            }
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Error: {ex.Message}");
            Console.ResetColor();
            return 1;
        }
    }

    private static async Task<int> HandleStatusAsync(IServiceProvider services, IProfileRepository repository, IStateSyncService stateSync, bool jsonMode)
    {
        var profiles = await repository.GetProfilesAsync();
        var activeProfiles = profiles.Where(x => x.IsActive).ToList();
        var liveDetector = services.GetRequiredService<ILiveSessionDetector>();

        if (jsonMode)
        {
            var data = new List<object>();
            foreach (var p in activeProfiles)
            {
                var usage = await repository.GetLatestUsageAsync(p.Id);
                var minPct = usage?.Windows.Where(x => x.PercentLeft.HasValue).Select(x => x.PercentLeft!.Value).DefaultIfEmpty(100.0).Min() ?? 100.0;
                data.Add(new
                {
                    provider = p.Provider.ToString(),
                    id = p.Id,
                    name = p.DisplayName,
                    email = p.Email,
                    plan = usage?.PlanType ?? "",
                    percentLeft = minPct,
                    resetAt = usage?.Windows.FirstOrDefault(x => x.ResetAt.HasValue)?.ResetAt
                });
            }
            Console.WriteLine(JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("=== AgentSwitcher: Active Profiles ===");
        Console.ResetColor();

        foreach (var prov in new[] { AccountProvider.Codex, AccountProvider.Claude, AccountProvider.Antigravity })
        {
            var active = activeProfiles.FirstOrDefault(x => x.Provider == prov);
            var icon = prov switch { AccountProvider.Codex => "⚙", AccountProvider.Claude => "✳", _ => "✦" };

            Console.Write($"{icon} {prov,-12}: ");
            if (active is null)
            {
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.WriteLine("None active");
                Console.ResetColor();
            }
            else
            {
                var usage = await repository.GetLatestUsageAsync(active.Id);
                var minPct = usage?.Windows.Where(x => x.PercentLeft.HasValue).Select(x => x.PercentLeft!.Value).DefaultIfEmpty(100.0).Min() ?? 100.0;
                var plan = string.IsNullOrWhiteSpace(usage?.PlanType) ? "" : $" [{usage.PlanType}]";

                Console.ForegroundColor = ConsoleColor.White;
                Console.Write($"{active.DisplayName}{plan} ");

                Console.ForegroundColor = minPct > 20 ? ConsoleColor.Green : minPct > 5 ? ConsoleColor.Yellow : ConsoleColor.Red;
                Console.Write($"({minPct:0}% quota)");
                Console.ResetColor();

                if (usage?.Windows.FirstOrDefault(x => x.ResetAt.HasValue)?.ResetAt is { } resetAt)
                {
                    Console.ForegroundColor = ConsoleColor.DarkGray;
                    Console.Write($" · resets {resetAt.ToLocalTime():HH:mm}");
                    Console.ResetColor();
                }
                Console.WriteLine();
            }

            try
            {
                var live = await liveDetector.DetectAsync(prov, fetchUsage: true);
                if (live is not null && live.IsMismatch)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    var liveEmailOrName = !string.IsNullOrWhiteSpace(live.Email) ? live.Email : live.DisplayName;
                    var livePct = live.Usage?.Windows.Where(x => x.PercentLeft.HasValue).Select(x => x.PercentLeft!.Value).DefaultIfEmpty(100.0).Min();
                    var pctText = livePct.HasValue ? $" ({livePct.Value:0}% quota)" : "";
                    Console.WriteLine($"   ⚠ External session on PC: {liveEmailOrName}{pctText} (run app to import)");
                    Console.ResetColor();
                }
            }
            catch { }
        }

        await stateSync.SyncStateAsync();
        return 0;
    }

    private static async Task<int> HandleListAsync(IProfileRepository repository, string[] args, bool jsonMode)
    {
        var profiles = await repository.GetProfilesAsync();

        string? providerFilter = null;
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] is "--provider" or "-p" && i + 1 < args.Length)
            {
                providerFilter = args[i + 1];
                break;
            }
        }

        if (!string.IsNullOrEmpty(providerFilter))
        {
            profiles = profiles.Where(x => x.Provider.ToString().Equals(providerFilter, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (jsonMode)
        {
            var data = new List<object>();
            foreach (var p in profiles)
            {
                var usage = await repository.GetLatestUsageAsync(p.Id);
                var minPct = usage?.Windows.Where(x => x.PercentLeft.HasValue).Select(x => x.PercentLeft!.Value).DefaultIfEmpty(100.0).Min() ?? 100.0;
                data.Add(new
                {
                    id = p.Id,
                    name = p.DisplayName,
                    email = p.Email,
                    provider = p.Provider.ToString(),
                    isActive = p.IsActive,
                    status = p.Status.ToString(),
                    plan = usage?.PlanType ?? "",
                    percentLeft = minPct
                });
            }
            Console.WriteLine(JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine($"{"ACTIVE",-8} {"PROVIDER",-12} {"NAME",-24} {"PLAN",-10} {"QUOTA",-10} {"STATUS",-12}");
        Console.WriteLine(new string('-', 80));
        Console.ResetColor();

        foreach (var p in profiles.OrderBy(x => x.Provider).ThenByDescending(x => x.IsActive).ThenBy(x => x.DisplayName))
        {
            var usage = await repository.GetLatestUsageAsync(p.Id);
            var minPct = usage?.Windows.Where(x => x.PercentLeft.HasValue).Select(x => x.PercentLeft!.Value).DefaultIfEmpty(100.0).Min() ?? 100.0;

            if (p.IsActive)
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.Write($"{"● ACTIVE",-8} ");
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.Write($"{"  -",-8} ");
            }

            Console.ForegroundColor = ConsoleColor.White;
            Console.Write($"{p.Provider,-12} {p.DisplayName,-24} {usage?.PlanType ?? "—",-10} ");

            Console.ForegroundColor = minPct > 20 ? ConsoleColor.Green : minPct > 5 ? ConsoleColor.Yellow : ConsoleColor.Red;
            Console.Write($"{minPct,3:0}%      ");

            Console.ForegroundColor = p.Status == AccountStatus.Available || p.Status == AccountStatus.Active ? ConsoleColor.DarkGray : ConsoleColor.Magenta;
            Console.WriteLine($"{p.Status,-12}");

            Console.ResetColor();
        }

        return 0;
    }

    private static async Task<int> HandleSwitchAsync(IServiceProvider services, IProfileRepository repository, IStateSyncService stateSync, string[] args)
    {
        if (args.Length < 2)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("Usage: as switch <account-name-or-id> [--relaunch]");
            Console.ResetColor();
            return 1;
        }

        var targetQuery = args[1];
        var relaunch = args.Any(x => x is "--relaunch" or "-r");

        var profiles = await repository.GetProfilesAsync();
        AccountProfile? target = null;

        if (Guid.TryParse(targetQuery, out var id))
        {
            target = profiles.FirstOrDefault(x => x.Id == id);
        }
        else
        {
            var matches = profiles.Where(x => x.DisplayName.Equals(targetQuery, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0)
                matches = profiles.Where(x => x.DisplayName.Contains(targetQuery, StringComparison.OrdinalIgnoreCase)).ToList();

            if (matches.Count == 1) target = matches[0];
            else if (matches.Count > 1)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"Multiple matching profiles found for '{targetQuery}':");
                foreach (var m in matches) Console.WriteLine($"  - {m.DisplayName} ({m.Provider}, ID: {m.Id})");
                Console.WriteLine("Please specify the exact name or ID.");
                Console.ResetColor();
                return 1;
            }
        }

        if (target is null)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Profile '{targetQuery}' not found.");
            Console.ResetColor();
            return 1;
        }

        Console.WriteLine($"Switching to {target.Provider} profile: {target.DisplayName}...");

        SwitchResult result = target.Provider switch
        {
            AccountProvider.Claude => await services.GetRequiredService<IClaudeSessionService>().SwitchAsync(target.Id, relaunch),
            AccountProvider.Antigravity => await services.GetRequiredService<IAntigravitySessionService>().SwitchAsync(target.Id, relaunch),
            _ => await services.GetRequiredService<IAccountSwitchService>().SwitchAsync(target.Id, true)
        };

        if (result.Success)
        {
            await stateSync.SyncStateAsync();
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"✓ Successfully switched to '{target.DisplayName}'.");
            Console.ResetColor();
            return 0;
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"✗ Failed to switch: {result.Message}");
            Console.ResetColor();
            return 1;
        }
    }

    private static async Task<int> HandleBalanceAsync(IApiConnectionService apiConnections, bool jsonMode)
    {
        var profiles = await apiConnections.GetAllAsync();

        if (jsonMode)
        {
            var list = profiles.Select(p => new
            {
                id = p.Id,
                name = p.DisplayName,
                url = p.BaseUrl,
                targets = p.Targets.ToString(),
                monthlyTokensUsed = p.MonthlyTokensUsed,
                monthlyTokenLimit = p.MonthlyTokenLimit,
                balanceUsd = p.BalanceUsd
            });
            Console.WriteLine(JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("=== API Connections & Balances ===");
        Console.WriteLine($"{"NAME",-24} {"TARGETS",-16} {"TOKENS USED",-16} {"LIMIT",-12} {"BALANCE",-10}");
        Console.WriteLine(new string('-', 80));
        Console.ResetColor();

        foreach (var p in profiles)
        {
            var used = p.MonthlyTokensUsed?.ToString("N0") ?? "—";
            var limit = p.MonthlyTokenLimit?.ToString("N0") ?? "∞";
            var balance = p.BalanceUsd is not null ? $"${p.BalanceUsd:F2}" : "—";

            Console.WriteLine($"{p.DisplayName,-24} {p.Targets,-16} {used,-16} {limit,-12} {balance,-10}");
        }

        return 0;
    }

    private static async Task<int> HandleRefreshAsync(IServiceProvider services, IStateSyncService stateSync)
    {
        Console.WriteLine("Refreshing usage data for all profiles and API gateways...");
        var usage = services.GetRequiredService<IUsageRefreshService>();
        await usage.RefreshAllAsync();
        var apis = services.GetRequiredService<IApiConnectionService>();
        foreach (var p in await apis.GetAllAsync())
            await apis.RefreshUsageAsync(p.Id);

        await stateSync.SyncStateAsync();
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("✓ Quotas and balances updated successfully.");
        Console.ResetColor();
        return 0;
    }

    private static void PrintHelp()
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("AgentSwitcher CLI (as.exe)");
        Console.WriteLine("Fast terminal account switcher and status monitor for Codex, Claude, and Antigravity IDE.\n");
        Console.ResetColor();

        Console.WriteLine("USAGE:");
        Console.WriteLine("  as <command> [options]\n");
        Console.WriteLine("COMMANDS:");
        Console.WriteLine("  status                 Show currently active profiles and quotas");
        Console.WriteLine("  list, ls               List all configured profiles and quotas");
        Console.WriteLine("  switch <name|id>       Switch to the specified profile");
        Console.WriteLine("  balance                Show API gateways balance and token usage");
        Console.WriteLine("  refresh                Refresh usage quotas and API balances");
        Console.WriteLine("  help                   Show this help message\n");
        Console.WriteLine("OPTIONS:");
        Console.WriteLine("  --json, -j             Output in JSON format for scripts and integrations");
        Console.WriteLine("  --provider, -p <name>  Filter list by provider (Codex, Claude, Antigravity)");
        Console.WriteLine("  --relaunch, -r         Relaunch IDE or app after switching\n");
        Console.WriteLine("EXAMPLES:");
        Console.WriteLine("  as status");
        Console.WriteLine("  as switch \"Work\"");
        Console.WriteLine("  as switch \"Claude Pro\" --relaunch");
        Console.WriteLine("  as list --provider Claude --json");
    }

    private static IServiceProvider BuildServices()
    {
        var services = new ServiceCollection();
        var paths = AppPaths.ForCurrentUser();
        paths.EnsureDirectories();
        services.AddSingleton(paths);
        services.AddSingleton<IProfileRepository, SqliteProfileRepository>();
        services.AddSingleton<ICredentialVault, DpapiCredentialVault>();
        services.AddSingleton<IAuthSessionInspector, JsonAuthSessionInspector>();
        services.AddSingleton<ILiveAuthStore, LiveAuthFileStore>();
        services.AddSingleton<ICodexProcessService, CodexProcessService>();
        services.AddSingleton<IBackupService, EncryptedBackupService>();
        services.AddSingleton<IAccountSwitchService, AccountSwitchService>();
        services.AddSingleton<IClaudeSessionService, ClaudeSessionService>();
        services.AddSingleton(AntigravityPaths.Default);
        services.AddSingleton<IAntigravityLiveClient, AntigravityLanguageServerClient>();
        services.AddSingleton<IAntigravityProcessController, AntigravityProcessController>();
        services.AddSingleton<IAntigravitySessionService, AntigravitySessionService>();
        services.AddSingleton<IContinuationProcessLauncher, DefaultContinuationProcessLauncher>();
        services.AddSingleton<IContinuationToolInspector, DefaultContinuationToolInspector>();
        services.AddSingleton<IConversationContinuationService, ConversationContinuationService>();
        services.AddSingleton<IApiConnectionService, ApiConnectionService>();
        services.AddSingleton<IMigrationService, LegacyMigrationService>();
        services.AddSingleton<ICredentialStoreConfigurator, CredentialStoreConfigurator>();
        services.AddSingleton(new HttpClient { Timeout = TimeSpan.FromSeconds(12) });
        services.AddSingleton<IUsageProvider, CodexUsageProvider>();
        services.AddSingleton<IClaudeUsageProvider, ClaudeUsageProvider>();
        services.AddSingleton<IAntigravityUsageProvider, AntigravityUsageProvider>();
        services.AddSingleton<INotificationSettingsRepository, SqliteNotificationSettingsRepository>();
        services.AddSingleton<INotificationSecretStore, DpapiNotificationSecretStore>();
        services.AddSingleton<INotificationEventDetector, NotificationEventDetector>();
        services.AddSingleton<INotificationSender, TelegramNotificationSender>();
        services.AddSingleton<INotificationSender, DiscordNotificationSender>();
        services.AddSingleton<INotificationDispatcher, NotificationDispatcher>();
        services.AddSingleton<IAutoFailoverService, AutoFailoverService>();
        services.AddSingleton<IProfilePackageService, ProfilePackageService>();
        services.AddSingleton<IStateSyncService, StateSyncService>();
        services.AddSingleton<IUsageRefreshService, UsageRefreshService>();
        services.AddSingleton<ILiveSessionDetector, LiveSessionDetector>();
        return services.BuildServiceProvider();
    }
}
