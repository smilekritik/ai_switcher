using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AgentSwitcher.Core;

namespace AgentSwitcher.App;

public partial class ApiConnectionDialog : Window
{
    private readonly IApiConnectionService _service;
    private readonly ApiConnectionKind _kind;
    private readonly ApiConnectionProfile? _existing;
    public ApiConnectionProfile? SavedProfile { get; private set; }

    public ApiConnectionDialog(IApiConnectionService service, ApiConnectionKind kind, ApiConnectionProfile? existing = null)
    {
        InitializeComponent(); WindowTheme.Attach(this); _service = service; _kind = kind; _existing = existing;
        var officialOpenAi = kind == ApiConnectionKind.OfficialOpenAi; var officialAnthropic = kind == ApiConnectionKind.OfficialAnthropic;
        HeaderText.Text = officialOpenAi ? L10n.T("Официальный OpenAI API", "Official OpenAI API") : officialAnthropic ? L10n.T("Официальный Anthropic API", "Official Anthropic API") : L10n.T("Универсальный API-шлюз", "Universal API gateway");
        HeaderHelp.Text = kind == ApiConnectionKind.Gateway ? L10n.T("Один защищённый профиль можно применить к Codex, Claude или обоим клиентам.", "One protected profile can be applied to Codex, Claude, or both clients.") : L10n.T("Официальное подключение остаётся внутри раздела своего клиента.", "The official connection stays inside its client section.");
        NameBox.Text = existing?.DisplayName ?? (officialOpenAi ? "OpenAI API" : officialAnthropic ? "Anthropic API" : "");
        UrlBox.Text = existing?.BaseUrl ?? (officialOpenAi ? "https://api.openai.com/v1" : officialAnthropic ? "https://api.anthropic.com" : "");
        CustomBalanceUrlBox.Text = existing?.CustomBalanceUrl ?? "";
        AuthBox.SelectedIndex = existing?.AuthScheme == ApiAuthScheme.ApiKey || officialAnthropic ? 1 : 0;
        CodexBox.IsChecked = existing?.Targets.HasFlag(ApiTarget.Codex) ?? (officialOpenAi || kind == ApiConnectionKind.Gateway);
        ClaudeBox.IsChecked = existing?.Targets.HasFlag(ApiTarget.Claude) ?? (officialAnthropic || kind == ApiConnectionKind.Gateway);
        TokenLimitBox.Text = existing?.MonthlyTokenLimit is null ? "∞" : (existing?.MonthlyTokenLimit ?? 10_000_000).ToString("N0");
        TokenLimitBox.IsReadOnly = existing?.MonthlyTokenLimit is null;
        if (kind != ApiConnectionKind.Gateway) { NameBox.IsReadOnly = true; UrlBox.IsReadOnly = true; CustomBalanceUrlBox.IsReadOnly = true; AuthBox.IsEnabled = false; CodexBox.IsEnabled = false; ClaudeBox.IsEnabled = false; }
        UpdateWarning();
    }

    private ApiConnectionProfile Build()
    {
        long? tokenLimit = null;
        if (!TokenLimitBox.IsReadOnly)
        {
            var raw = TokenLimitBox.Text.Replace(" ", "").Replace("\u00A0", "").Replace(",", "");
            if (!long.TryParse(raw, out var parsed) || parsed <= 0) throw new InvalidOperationException(L10n.T("Введите положительное количество токенов или выберите ∞.", "Enter a positive token count or select ∞."));
            tokenLimit = parsed;
        }
        var customBalance = string.IsNullOrWhiteSpace(CustomBalanceUrlBox.Text) ? null : CustomBalanceUrlBox.Text.Trim();
        var displayName = string.IsNullOrWhiteSpace(NameBox.Text) ? SuggestedName(UrlBox.Text) : NameBox.Text.Trim();
        return new(_existing?.Id ?? Guid.NewGuid(), displayName, UrlBox.Text, _kind,
            (AuthBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "ApiKey" ? ApiAuthScheme.ApiKey : ApiAuthScheme.Bearer,
            (CodexBox.IsChecked == true ? ApiTarget.Codex : ApiTarget.None) | (ClaudeBox.IsChecked == true ? ApiTarget.Claude : ApiTarget.None),
            _existing?.IsActiveCodex ?? false, _existing?.IsActiveClaude ?? false, _existing?.CreatedAt ?? DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            tokenLimit, _existing?.MonthlyTokensUsed, _existing?.MonthlyCostUsd, _existing?.BalanceUsd, _existing?.UsageUpdatedAt, _existing?.UsageMessage ?? "",
            IsActiveAntigravity: false,
            CustomBalanceUrl: customBalance,
            ConnectionStatus: _existing?.ConnectionStatus ?? ApiConnectionStatus.NotTested,
            UsageStatus: _existing?.UsageStatus ?? ApiUsageStatus.Unknown,
            StatusDetail: _existing?.StatusDetail ?? "");
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        try
        {
            var result = await _service.TestAsync(Build(), KeyBox.Text, UsageKeyBox.Text);
            StateText.Text = L10n.ApiMessage(result.Message);
            StateText.Foreground = (Brush)FindResource(result.Success ? "SuccessBrush" : "DangerBrush");
        }
        catch (Exception ex)
        {
            StateText.Text = L10n.ApiMessage(ex.Message);
            StateText.Foreground = (Brush)FindResource("DangerBrush");
        }
        finally
        {
            SetBusy(false);
        }
    }
    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true); try { SavedProfile = await _service.SaveAsync(Build(), KeyBox.Text, UsageKeyBox.Text); DialogResult = true; }
        catch (Exception ex) { StateText.Text = L10n.ApiMessage(ex.Message); StateText.Foreground = (Brush)FindResource("DangerBrush"); } finally { SetBusy(false); }
    }
    private void AuthBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateWarning();
    private static string SuggestedName(string rawUrl)
    {
        if (Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
            return uri.Host.Replace("www.", "", StringComparison.OrdinalIgnoreCase);
        return L10n.T("Новый API-шлюз", "New API gateway");
    }
    private void FiftyDollarLimit_Click(object sender, RoutedEventArgs e) { TokenLimitBox.IsReadOnly = false; TokenLimitBox.Text = "10,000,000"; TokenLimitBox.Focus(); TokenLimitBox.CaretIndex = TokenLimitBox.Text.Length; }
    private void UnlimitedLimit_Click(object sender, RoutedEventArgs e) { TokenLimitBox.Text = "∞"; TokenLimitBox.IsReadOnly = true; }
    private void UpdateWarning()
    {
        if (!IsInitialized) return; var apiKey = (AuthBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "ApiKey";
        if (_kind == ApiConnectionKind.Gateway)
        {
            CodexBox.IsEnabled = !apiKey;
            if (apiKey)
            {
                CodexBox.IsChecked = false;
                ClaudeBox.IsChecked = true;
            }
        }
        WarningBox.Visibility = apiKey ? Visibility.Visible : Visibility.Collapsed;
        WarningText.Text = L10n.T("x-api-key подходит для Claude. Для применения к Codex выберите Bearer.", "x-api-key works with Claude. Select Bearer to apply this profile to Codex.");
    }
    private void SetBusy(bool value) { TestButton.IsEnabled = !value; SaveButton.IsEnabled = !value; }
}
