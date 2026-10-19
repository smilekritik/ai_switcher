using System.Windows;

namespace AgentSwitcher.App;

public partial class AboutDialog : Window
{
    public AboutDialog()
    {
        InitializeComponent();
        WindowTheme.Attach(this);
    }
}
