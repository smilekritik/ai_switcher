using System.Windows;

namespace AgentSwitcher.App;

public partial class AboutDialog : Window
{
    public AboutDialog()
    {
        InitializeComponent();
        VersionLabel.Text = $"Agent Switcher {GitHubUpdates.Display(GitHubUpdates.Installed)} · .NET 8 / WPF · Windows";
        WindowTheme.Attach(this);
    }
}
