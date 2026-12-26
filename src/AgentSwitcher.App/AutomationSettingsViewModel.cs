using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using AgentSwitcher.Core;

namespace AgentSwitcher.App;

public sealed record AutoFailoverPolicyOption(string Key, string Title, string Description) { public override string ToString() => Title; }
public sealed record AutoFailoverThresholdOption(int Value, string Title, string Description) { public override string ToString() => Title; }
public sealed record AutoRefreshIntervalOption(int Minutes, string Title) { public override string ToString() => Title; }

public sealed partial class AutomationSettingsViewModel : ObservableObject
{
    private readonly IProfileRepository _repository;
    private readonly Func<Func<AppSettings>> _getSettingsProvider;
    private AutoFailoverPendingContext? _currentFailoverContext;
    private Func<bool>? _isManualSwitchRunning;

    public ObservableCollection<AutoRefreshIntervalOption> AutoRefreshIntervalOptions { get; } = [];
    public ObservableCollection<AutoFailoverPolicyOption> AutoFailoverPolicyOptions { get; } = [];
    public ObservableCollection<AutoFailoverThresholdOption> AutoFailoverThresholdOptions { get; } = [];

    [ObservableProperty] private bool autoRefreshEnabled = true;
    [ObservableProperty] private int autoRefreshIntervalMinutes = 5;

    [ObservableProperty] private bool autoFailoverEnabled;
    [ObservableProperty] private bool autoFailoverCodex = true;
    [ObservableProperty] private bool autoFailoverClaude = true;
    [ObservableProperty] private bool autoFailoverAntigravity = true;
    [ObservableProperty] private string autoFailoverPolicy = "SmartHighestQuota";
    [ObservableProperty] private int autoFailoverThreshold = 5;

    [ObservableProperty] private bool isAutoFailoverCountdownActive;
    [ObservableProperty] private string autoFailoverCountdownText = "";
    [ObservableProperty] private string autoFailoverCountdownReason = "";

    [ObservableProperty] private bool quietHoursEnabled;
    [ObservableProperty] private string quietHoursStart = "23:00";
    [ObservableProperty] private string quietHoursEnd = "08:00";
    [ObservableProperty] private bool quietHoursAllowCritical;

    [ObservableProperty] private bool continueConversationAfterFailover;
    [ObservableProperty] private bool continueConversationCodex = true;
    [ObservableProperty] private bool continueConversationClaude = true;
    [ObservableProperty] private bool continueConversationAntigravity;
    [ObservableProperty] private string continueConversationPrompt = "Continue from where we left off.";

    public event Func<Task>? SettingsChanged;

    public AutomationSettingsViewModel(
        IProfileRepository repository,
        Func<Func<AppSettings>> getSettingsProvider)
    {
        _repository = repository;
        _getSettingsProvider = getSettingsProvider;
    }

    private void PersistSettings()
    {
        if (SettingsChanged is not null)
            _ = SettingsChanged.Invoke();
        else
        {
            var provider = _getSettingsProvider();
            if (provider is not null)
                _ = _repository.SaveSettingsAsync(provider());
        }
    }

    partial void OnAutoRefreshEnabledChanged(bool value) => PersistSettings();
    partial void OnAutoRefreshIntervalMinutesChanged(int value)
    {
        OnPropertyChanged(nameof(AutoRefreshIntervalDescription));
        PersistSettings();
    }
    partial void OnAutoFailoverEnabledChanged(bool value) => PersistSettings();
    partial void OnAutoFailoverCodexChanged(bool value) => PersistSettings();
    partial void OnAutoFailoverClaudeChanged(bool value) => PersistSettings();
    partial void OnAutoFailoverAntigravityChanged(bool value) => PersistSettings();
    partial void OnAutoFailoverPolicyChanged(string value)
    {
        OnPropertyChanged(nameof(AutoFailoverPolicyDescription));
        PersistSettings();
    }
    partial void OnAutoFailoverThresholdChanged(int value)
    {
        OnPropertyChanged(nameof(AutoFailoverThresholdHelpText));
        PersistSettings();
    }

    partial void OnContinueConversationAfterFailoverChanged(bool value) => PersistSettings();
    partial void OnContinueConversationCodexChanged(bool value) => PersistSettings();
    partial void OnContinueConversationClaudeChanged(bool value) => PersistSettings();
    partial void OnContinueConversationAntigravityChanged(bool value)
    {
        if (value)
        {
            ContinueConversationAntigravity = false;
            return;
        }
        PersistSettings();
    }
    partial void OnContinueConversationPromptChanged(string value) => PersistSettings();

    partial void OnQuietHoursEnabledChanged(bool value) => PersistSettings();
    partial void OnQuietHoursStartChanged(string value) => PersistSettings();
    partial void OnQuietHoursEndChanged(string value) => PersistSettings();
    partial void OnQuietHoursAllowCriticalChanged(bool value) => PersistSettings();

    public string AutomationSettingsText => T("Автоматизация", "Automation");
    public string AutoRefreshTitle => L10n.Get("AutoRefreshTitle");
    public string AutoRefreshHelp => L10n.Get("AutoRefreshHelp");
    public string EnableAutoRefreshText => L10n.Get("EnableAutoRefresh");
    public string AutoRefreshIntervalText => L10n.Get("AutoRefreshInterval");
    public string AutoRefreshIntervalDescription => T($"Лимиты и квоты опрашиваются каждые {AutoRefreshIntervalMinutes} мин.", $"Quotas are checked automatically every {AutoRefreshIntervalMinutes} min.");

    public string AutoFailoverTitle => L10n.Get("AutoFailoverTitle");
    public string AutoFailoverHelp => L10n.Get("AutoFailoverHelp");
    public string EnableAutoFailoverText => T("Включить автоматическое переключение (Auto-Failover)", "Enable Automatic Failover (Auto-Failover)");
    public string AutoFailoverAgentsText => L10n.Get("AutoFailoverAgents");
    public string AutoFailoverCodexText => L10n.Get("AutoFailoverCodex");
    public string AutoFailoverClaudeText => L10n.Get("AutoFailoverClaude");
    public string AutoFailoverAntigravityText => L10n.Get("AutoFailoverAntigravity");
    public string AutoFailoverPolicyText => L10n.Get("AutoFailoverPolicy");
    public string AutoFailoverThresholdText => L10n.Get("AutoFailoverThreshold");
    public string AutoFailoverPolicyDescription => AutoFailoverPolicy switch
    {
        "RoundRobin" => L10n.Get("PolicyRoundRobinDesc"),
        "PriorityOrder" => L10n.Get("PolicyPriorityDesc"),
        _ => L10n.Get("PolicySmartDesc")
    };
    public string AutoFailoverThresholdHelpText => T("Порог для предупреждающих оповещений (Auto-Failover срабатывает при 0% квоты).", "Warning notification threshold (Auto-Failover triggers when 5h quota reaches 0%).");

    public string QuietHoursTitle => L10n.Get("QuietHoursTitle");
    public string QuietHoursHelp => L10n.Get("QuietHoursHelp");
    public string EnableQuietHoursText => L10n.Get("EnableQuietHours");
    public string QuietHoursStartText => L10n.Get("QuietHoursStart");
    public string QuietHoursEndText => L10n.Get("QuietHoursEnd");
    public string QuietHoursAllowCriticalText => L10n.Get("QuietHoursAllowCritical");
    public string QuietHoursAllowCriticalHelpText => L10n.Get("QuietHoursAllowCriticalHelp");
    public string QuietHoursCrossMidnightHintText => L10n.Get("QuietHoursCrossMidnightHint");

    public string ContinueConversationTitle => L10n.Get("ContinueConversationTitle");
    public string ExperimentalBadgeText => L10n.Get("ExperimentalBadgeText");
    public string ContinueConversationHelp => L10n.Get("ContinueConversationHelp");
    public string EnableContinueConversationText => L10n.Get("EnableContinueConversationText");
    public string ContinueConversationProvidersText => L10n.Get("ContinueConversationProvidersText");
    public string CodexContinuationStatusText => T("(CLI возобновление)", "(CLI resume)");
    public string ClaudeContinuationStatusText => T("(CLI возобновление)", "(CLI resume)");
    public string AntigravityContinuationStatusText => T("(Не поддерживается)", "(Not supported)");

    public void Initialize(AppSettings settings, IAutoFailoverService? autoFailover = null, Func<bool>? isManualSwitchRunning = null)
    {
        _isManualSwitchRunning = isManualSwitchRunning;
        AutoFailoverEnabled = settings.AutoFailoverEnabled;
        AutoFailoverCodex = settings.AutoFailoverCodex;
        AutoFailoverClaude = settings.AutoFailoverClaude;
        AutoFailoverAntigravity = settings.AutoFailoverAntigravity;
        AutoRefreshEnabled = settings.AutoRefreshEnabled;
        AutoRefreshIntervalMinutes = settings.AutoRefreshIntervalMinutes;
        QuietHoursEnabled = settings.QuietHoursEnabled;
        QuietHoursStart = string.IsNullOrWhiteSpace(settings.QuietHoursStart) ? "23:00" : settings.QuietHoursStart;
        QuietHoursEnd = string.IsNullOrWhiteSpace(settings.QuietHoursEnd) ? "08:00" : settings.QuietHoursEnd;
        QuietHoursAllowCritical = settings.QuietHoursAllowCritical;
        ContinueConversationAfterFailover = settings.ContinueConversationAfterFailover;
        ContinueConversationCodex = settings.ContinueConversationCodex;
        ContinueConversationClaude = settings.ContinueConversationClaude;
        ContinueConversationAntigravity = false;
        ContinueConversationPrompt = string.IsNullOrWhiteSpace(settings.ContinueConversationPrompt) ? "Continue from where we left off." : settings.ContinueConversationPrompt;

        AutoFailoverPolicy = string.IsNullOrWhiteSpace(settings.AutoFailoverPolicy) ? "SmartHighestQuota" : settings.AutoFailoverPolicy;
        AutoFailoverThreshold = settings.AutoFailoverThreshold <= 0 ? 5 : settings.AutoFailoverThreshold;

        RebuildAutoRefreshOptions();
        RebuildAutoFailoverOptions();

        if (autoFailover is not null)
        {
            autoFailover.GracePeriodSeconds = 10;
            autoFailover.IsManualSwitchRunning = () => _isManualSwitchRunning?.Invoke() == true;
            autoFailover.GracePeriodHandler = HandleAutoFailoverGracePeriodAsync;
        }
    }

    public void CancelAutoFailover()
    {
        _currentFailoverContext?.Cancel();
        IsAutoFailoverCountdownActive = false;
    }

    public void SwitchNowAutoFailover()
    {
        _currentFailoverContext?.SwitchNow();
        IsAutoFailoverCountdownActive = false;
    }

    private static void RunOnDispatcher(Action action)
    {
        var app = Application.Current;
        if (app?.Dispatcher is null || app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished)
        {
            action();
            return;
        }

        if (app.Dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            try
            {
                app.Dispatcher.BeginInvoke(action);
            }
            catch
            {
                action();
            }
        }
    }

    public async Task<bool> HandleAutoFailoverGracePeriodAsync(AutoFailoverPendingContext context, CancellationToken cancellationToken)
    {
        _currentFailoverContext = context;

        RunOnDispatcher(() =>
        {
            AutoFailoverCountdownText = context.FormatMessage(L10n.IsEnglish);
            AutoFailoverCountdownReason = context.TargetCandidate.FormatExplanation(L10n.IsEnglish);
            IsAutoFailoverCountdownActive = true;
        });

        try
        {
            for (var i = context.TotalSeconds; i > 0; i--)
            {
                context.SecondsRemaining = i;
                if (context.Task.IsCompleted)
                    return await context.Task;

                if (cancellationToken.IsCancellationRequested || (_isManualSwitchRunning?.Invoke() == true))
                {
                    context.Cancel();
                    return false;
                }

                RunOnDispatcher(() =>
                {
                    AutoFailoverCountdownText = context.FormatMessage(L10n.IsEnglish);
                });

                await Task.Delay(1000, cancellationToken);
            }

            return !context.Task.IsCompleted || await context.Task;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            RunOnDispatcher(() =>
            {
                IsAutoFailoverCountdownActive = false;
            });
            _currentFailoverContext = null;
        }
    }

    public void RebuildAutoFailoverOptions()
    {
        AutoFailoverPolicyOptions.Clear();
        AutoFailoverPolicyOptions.Add(new("SmartHighestQuota", L10n.Get("PolicySmartTitle"), L10n.Get("PolicySmartDesc")));
        AutoFailoverPolicyOptions.Add(new("RoundRobin", L10n.Get("PolicyRoundRobinTitle"), L10n.Get("PolicyRoundRobinDesc")));
        AutoFailoverPolicyOptions.Add(new("PriorityOrder", L10n.Get("PolicyPriorityTitle"), L10n.Get("PolicyPriorityDesc")));

        AutoFailoverThresholdOptions.Clear();
        AutoFailoverThresholdOptions.Add(new(0, L10n.Get("Threshold0"), ""));
        AutoFailoverThresholdOptions.Add(new(5, L10n.Get("Threshold5"), ""));
        AutoFailoverThresholdOptions.Add(new(10, L10n.Get("Threshold10"), ""));
        AutoFailoverThresholdOptions.Add(new(15, L10n.Get("Threshold15"), ""));
        AutoFailoverThresholdOptions.Add(new(20, L10n.Get("Threshold20"), ""));
        AutoFailoverThresholdOptions.Add(new(30, L10n.Get("Threshold30"), ""));

        OnPropertyChanged(nameof(AutoFailoverPolicy));
        OnPropertyChanged(nameof(AutoFailoverThreshold));
        OnPropertyChanged(nameof(AutoFailoverPolicyDescription));
        OnPropertyChanged(nameof(AutoFailoverThresholdHelpText));
    }

    public void RebuildAutoRefreshOptions()
    {
        AutoRefreshIntervalOptions.Clear();
        AutoRefreshIntervalOptions.Add(new(1, L10n.Get("Interval1m")));
        AutoRefreshIntervalOptions.Add(new(2, L10n.Get("Interval2m")));
        AutoRefreshIntervalOptions.Add(new(5, L10n.Get("Interval5m")));
        AutoRefreshIntervalOptions.Add(new(10, L10n.Get("Interval10m")));
        AutoRefreshIntervalOptions.Add(new(15, L10n.Get("Interval15m")));
        AutoRefreshIntervalOptions.Add(new(30, L10n.Get("Interval30m")));
        AutoRefreshIntervalOptions.Add(new(60, L10n.Get("Interval60m")));

        OnPropertyChanged(nameof(AutoRefreshIntervalMinutes));
        OnPropertyChanged(nameof(AutoRefreshIntervalDescription));
    }

    public void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(AutomationSettingsText));
        OnPropertyChanged(nameof(AutoRefreshTitle));
        OnPropertyChanged(nameof(AutoRefreshHelp));
        OnPropertyChanged(nameof(EnableAutoRefreshText));
        OnPropertyChanged(nameof(AutoRefreshIntervalText));
        OnPropertyChanged(nameof(AutoRefreshIntervalDescription));
        OnPropertyChanged(nameof(AutoFailoverTitle));
        OnPropertyChanged(nameof(AutoFailoverHelp));
        OnPropertyChanged(nameof(EnableAutoFailoverText));
        OnPropertyChanged(nameof(AutoFailoverAgentsText));
        OnPropertyChanged(nameof(AutoFailoverCodexText));
        OnPropertyChanged(nameof(AutoFailoverClaudeText));
        OnPropertyChanged(nameof(AutoFailoverAntigravityText));
        OnPropertyChanged(nameof(AutoFailoverPolicyText));
        OnPropertyChanged(nameof(AutoFailoverThresholdText));
        OnPropertyChanged(nameof(AutoFailoverPolicyDescription));
        OnPropertyChanged(nameof(AutoFailoverThresholdHelpText));
        OnPropertyChanged(nameof(QuietHoursTitle));
        OnPropertyChanged(nameof(QuietHoursHelp));
        OnPropertyChanged(nameof(EnableQuietHoursText));
        OnPropertyChanged(nameof(QuietHoursStartText));
        OnPropertyChanged(nameof(QuietHoursEndText));
        OnPropertyChanged(nameof(QuietHoursAllowCriticalText));
        OnPropertyChanged(nameof(QuietHoursAllowCriticalHelpText));
        OnPropertyChanged(nameof(QuietHoursCrossMidnightHintText));
        OnPropertyChanged(nameof(ContinueConversationTitle));
        OnPropertyChanged(nameof(ExperimentalBadgeText));
        OnPropertyChanged(nameof(ContinueConversationHelp));
        OnPropertyChanged(nameof(EnableContinueConversationText));
        OnPropertyChanged(nameof(ContinueConversationProvidersText));
        OnPropertyChanged(nameof(CodexContinuationStatusText));
        OnPropertyChanged(nameof(ClaudeContinuationStatusText));
        OnPropertyChanged(nameof(AntigravityContinuationStatusText));
        RebuildAutoRefreshOptions();
        RebuildAutoFailoverOptions();
    }

    private static string T(string ru, string en) => L10n.IsEnglish ? en : ru;
}
