using System.Diagnostics;
using System.Windows;

namespace AgentSwitcher.App;

public partial class UpdateDialog : Window
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Func<bool> _busy;
    private bool _install;
    internal AvailableUpdate? Latest { get; private set; }

    internal UpdateDialog(GitHubUpdates updates, Func<bool> busy)
    {
        InitializeComponent();
        WindowTheme.Attach(this);
        _busy = busy;
        Heading.Text = L10n.T("Обновления Agent Switcher", "Agent Switcher updates");
        Versions.Text = L10n.T("Установлено ", "Installed ") + GitHubUpdates.Display(GitHubUpdates.Installed);
        Status.Text = L10n.T("Проверяем GitHub…", "Checking GitHub…");
        CloseButton.Content = L10n.T("Отмена", "Cancel");
        Closed += (_, _) => { _lifetime.Cancel(); _lifetime.Dispose(); };
        Loaded += async (_, _) =>
        {
            try { Latest = await updates.LatestAsync(GitHubUpdates.Installed, _lifetime.Token); }
            catch (OperationCanceledException) { return; }
            if (!IsVisible) return;
            Download.Visibility = Visibility.Collapsed;
            CloseButton.Content = L10n.T("Закрыть", "Close");
            if (Latest is null)
            {
                ShowFallback(L10n.T("Не удалось проверить обновления. Проверьте подключение или откройте GitHub.",
                    "Could not check for updates. Check your connection or open GitHub."));
                return;
            }
            Versions.Text += "   ·   GitHub " + GitHubUpdates.Display(Latest.Version);
            if (Latest.Version <= GitHubUpdates.Installed)
            {
                Status.Text = L10n.T("Более новых версий нет.", "No newer version is available.");
                return;
            }
            if (Latest.Package is null || !UpdateInstaller.IsStandalone)
            {
                ShowFallback(L10n.T("Эту версию можно установить вручную со страницы релиза.",
                    "Install this version manually from the release page."));
                return;
            }
            _install = true;
            var size = Math.Ceiling(Latest.Package.Size / 1048576d);
            Status.Text = L10n.T($"Скачаем {size} МБ, проверим архив и перезапустим Agent Switcher. Аккаунты и настройки сохранятся.",
                $"Agent Switcher will download {size} MB, verify the archive and restart. Your accounts and settings will stay in place.");
            ActionButton.Content = L10n.T("Обновить и перезапустить", "Update and restart");
            ActionButton.Visibility = Visibility.Visible;
        };
    }

    private void ShowFallback(string message)
    {
        _install = false;
        Status.Text = message;
        Download.Visibility = Visibility.Collapsed;
        CloseButton.Content = L10n.T("Закрыть", "Close");
        ActionButton.Content = L10n.T("Открыть GitHub", "Open GitHub");
        ActionButton.Visibility = Visibility.Visible;
    }

    private async void Action_Click(object sender, RoutedEventArgs e)
    {
        if (!_install)
        {
            var url = Latest?.ReleasePage.AbsoluteUri ?? $"https://github.com/{GitHubUpdates.Repository}/releases";
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); }
            catch (System.ComponentModel.Win32Exception ex) { Status.Text = ex.Message; }
            return;
        }
        if (_busy())
        {
            Status.Text = L10n.T("Дождитесь завершения текущей операции и повторите попытку.", "Wait for the current operation to finish and try again.");
            return;
        }
        ActionButton.Visibility = Visibility.Collapsed;
        CloseButton.Content = L10n.T("Отмена", "Cancel");
        Download.IsIndeterminate = false;
        Download.Visibility = Visibility.Visible;
        Status.Text = L10n.T("Скачиваем обновление…", "Downloading update…");
        try
        {
            await UpdateInstaller.InstallAsync(Latest!, new Progress<int>(percent =>
            {
                Download.Value = percent;
                if (percent == 100) Status.Text = L10n.T("Проверяем архив…", "Verifying archive…");
            }), _lifetime.Token);
            DialogResult = true;
        }
        catch (Exception) when (!IsVisible) { }
        catch (Exception)
        {
            ShowFallback(L10n.T("Не удалось скачать, проверить или установить обновление. Попробуйте ещё раз или откройте GitHub.",
                "Could not download, verify or install the update. Try again or open GitHub."));
        }
    }
}
