using System.Windows;
using System.Windows.Media;
using AgentSwitcher.Core;

namespace AgentSwitcher.App;

public partial class ApplyApiDialog : Window
{
    private readonly ApiConnectionsViewModel _viewModel;
    private readonly ApiConnectionProfile _profile;
    private readonly Func<ApiTarget, bool> _confirmApply;
    public ApiApplyResult? ApplyResult { get; private set; }

    public ApplyApiDialog(ApiConnectionsViewModel viewModel, ApiConnectionProfile profile, Func<ApiTarget, bool> confirmApply)
    {
        InitializeComponent();
        WindowTheme.Attach(this);
        _viewModel = viewModel;
        _profile = profile;
        _confirmApply = confirmApply;

        HeaderText.Text = L10n.T($"Применить шлюз «{profile.DisplayName}»", $"Apply gateway \"{profile.DisplayName}\"");
        HeaderHelp.Text = L10n.T(
            "Выберите инструменты для маршрутизации запросов через этот API-шлюз. Настройки будут применены безопасно с возможностью отката.",
            "Select tools to route API requests through this gateway. Configuration will be updated safely with rollback capability.");

        // Codex Target
        var supportsCodex = profile.Targets.HasFlag(ApiTarget.Codex);
        CodexCard.Visibility = supportsCodex ? Visibility.Visible : Visibility.Collapsed;
        CodexCheckbox.IsChecked = profile.IsActiveCodex || (supportsCodex && !profile.IsActiveClaude);
        CodexActiveText.Text = profile.IsActiveCodex
            ? L10n.T("Сейчас активно", "Currently applied")
            : L10n.T("Не активно", "Not active");
        CodexActiveText.Foreground = (Brush)FindResource(profile.IsActiveCodex ? "SuccessBrush" : "SecondaryTextBrush");
        CodexPreviewText.Text = L10n.T(
            "Изменяет config.toml: model_provider = \"agent_switcher\", wire_api = \"responses\", auth = AgentSwitcher credential helper.",
            "Updates config.toml: model_provider = \"agent_switcher\", wire_api = \"responses\", auth = AgentSwitcher credential helper.");

        if (profile.AuthScheme != ApiAuthScheme.Bearer)
        {
            CodexCheckbox.IsEnabled = false;
            CodexCheckbox.IsChecked = false;
            CodexWarningBox.Visibility = Visibility.Visible;
            CodexWarningText.Text = L10n.T(
                "Codex поддерживает только Bearer-аутентификацию. Этот профиль настроен на x-api-key.",
                "Codex only supports Bearer authentication. This profile is configured with x-api-key.");
        }

        // Claude Target
        var supportsClaude = profile.Targets.HasFlag(ApiTarget.Claude);
        ClaudeCard.Visibility = supportsClaude ? Visibility.Visible : Visibility.Collapsed;
        ClaudeCheckbox.IsChecked = profile.IsActiveClaude || (supportsClaude && !profile.IsActiveCodex);
        ClaudeActiveText.Text = profile.IsActiveClaude
            ? L10n.T("Сейчас активно", "Currently applied")
            : L10n.T("Не активно", "Not active");
        ClaudeActiveText.Foreground = (Brush)FindResource(profile.IsActiveClaude ? "SuccessBrush" : "SecondaryTextBrush");
        ClaudePreviewText.Text = L10n.T(
            "Изменяет ~/.claude/settings.json (ANTHROPIC_BASE_URL, apiKeyHelper) и профиль Claude Desktop в configLibrary.",
            "Updates ~/.claude/settings.json (ANTHROPIC_BASE_URL, apiKeyHelper) and Claude Desktop configLibrary.");
    }

    private void TargetChecked_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        ResultBox.Visibility = Visibility.Collapsed;
    }

    private async void ApplyButton_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        ResultBox.Visibility = Visibility.Collapsed;

        var selected = ApiTarget.None;
        if (CodexCheckbox.IsChecked == true) selected |= ApiTarget.Codex;
        if (ClaudeCheckbox.IsChecked == true) selected |= ApiTarget.Claude;

        var affectedTargets = selected;
        if (_profile.IsActiveCodex) affectedTargets |= ApiTarget.Codex;
        if (_profile.IsActiveClaude) affectedTargets |= ApiTarget.Claude;
        if (!_confirmApply(affectedTargets))
        {
            SetBusy(false);
            return;
        }

        try
        {
            var result = await _viewModel.ApplyGatewayAsync(_profile, selected);
            ApplyResult = result;
            if (result is not null && !result.OverallSuccess)
            {
                ResultBox.Visibility = Visibility.Visible;
                ResultBox.Background = (Brush)FindResource(result.PartialSuccess ? "WarningBackgroundBrush" : "DangerBackgroundBrush");
                ResultText.Foreground = (Brush)FindResource(result.PartialSuccess ? "WarningBrush" : "DangerBrush");
                ResultText.Text = L10n.ApiMessage(result.SummaryMessage);
                return;
            }

            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            ResultBox.Visibility = Visibility.Visible;
            ResultBox.Background = (Brush)FindResource("DangerBackgroundBrush");
            ResultText.Foreground = (Brush)FindResource("DangerBrush");
            ResultText.Text = L10n.ApiMessage(ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        ApplyButton.IsEnabled = !busy;
        CodexCheckbox.IsEnabled = !busy && _profile.AuthScheme == ApiAuthScheme.Bearer;
        ClaudeCheckbox.IsEnabled = !busy;
    }
}
