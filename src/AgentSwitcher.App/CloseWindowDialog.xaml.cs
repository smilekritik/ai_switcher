using System.Windows;
using System.Windows.Input;
using AgentSwitcher.Core;

namespace AgentSwitcher.App;

public partial class CloseWindowDialog : Window
{
    public WindowCloseAction Choice { get; private set; }
    public bool Remember => RememberBox.IsChecked == true;

    public CloseWindowDialog()
    {
        InitializeComponent();
        WindowTheme.Attach(this);
        Heading.Text = L10n.T("Закрыть Agent Switcher?", "Close Agent Switcher?");
        Explanation.Text = L10n.T(
            "В трее приложение продолжит обновлять лимиты и отправлять уведомления. При выходе эти функции остановятся.",
            "In the tray, Agent Switcher keeps checking usage and sending notifications. Quitting stops both.");
        TrayButton.Content = L10n.T("Свернуть в трей", "Minimize to tray");
        QuitButton.Content = L10n.T("Закрыть полностью", "Quit Agent Switcher");
        RememberBox.Content = L10n.T("Запомнить выбор", "Remember my choice");
    }

    private void Tray_Click(object sender, RoutedEventArgs e)
    {
        Choice = WindowCloseAction.MinimizeToTray;
        DialogResult = true;
    }

    private void Quit_Click(object sender, RoutedEventArgs e)
    {
        Choice = WindowCloseAction.Quit;
        DialogResult = true;
    }

    private void OnDialogKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape) DialogResult = false;
    }
}
