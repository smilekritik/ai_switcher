using System.Windows;

namespace AgentSwitcher.App;

public partial class SafeSwitchDialog : Window
{
    public SafeSwitchDialog(string message)
    {
        InitializeComponent();
        WindowTheme.Attach(this);
        MessageText.Text = message;
    }

    private void Continue_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
