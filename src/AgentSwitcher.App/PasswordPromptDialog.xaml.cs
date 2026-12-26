using System.Windows;

namespace AgentSwitcher.App;

public partial class PasswordPromptDialog : Window
{
    public string Password { get; private set; } = "";

    public PasswordPromptDialog()
    {
        InitializeComponent();
        Title = L10n.Get("ImportPackage");
        DialogTitleText.Text = L10n.T("Открыть файл .agpack", "Open .agpack file");
        DialogHelpText.Text = L10n.T("Введите пароль от файла. На следующем шаге вы сможете выбрать аккаунты.",
            "Enter the file password to preview and select accounts.");
        PasswordLabel.Text = L10n.T("Пароль файла", "File password");
        SubmitButton.Content = L10n.T("Продолжить", "Continue");
        CancelButton.Content = L10n.T("Отмена", "Cancel");
        Loaded += (_, _) => PasswordInput.Focus();
    }

    private void Submit_Click(object sender, RoutedEventArgs e)
    {
        var pwd = PasswordInput.Password;
        if (string.IsNullOrWhiteSpace(pwd))
        {
            ShowError(L10n.T("Пароль не может быть пустым.", "Password cannot be empty."));
            return;
        }

        Password = pwd;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void ShowError(string msg)
    {
        ErrorText.Text = msg;
        ErrorBanner.Visibility = Visibility.Visible;
    }
}
