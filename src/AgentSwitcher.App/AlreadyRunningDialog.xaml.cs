using System.Windows;

namespace AgentSwitcher.App;

public partial class AlreadyRunningDialog : Window
{
    public AlreadyRunningDialog()
    {
        InitializeComponent();
        WindowTheme.Attach(this);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
