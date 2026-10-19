using System.Windows;

namespace AgentSwitcher.App;

public partial class PasswordPromptDialog : Window
{
    private readonly bool _isExport;

    public string Password { get; private set; } = "";

    public PasswordPromptDialog(bool isExport)
    {
        InitializeComponent();
        _isExport = isExport;

        if (_isExport)
        {
            Title = L10n.T("Экспорт зашифрованного пакета (.agpack)", "Export Encrypted Package (.agpack)");
            DialogTitleText.Text = L10n.T("Защита экспорта паролем", "Password-Protect Export");
            DialogHelpText.Text = L10n.T(
                "Все профили, API-шлюзы и сохраненные токены будут зашифрованы алгоритмом AES-256-GCM. Задайте мастер-пароль для распаковки на другом компьютере.",
                "All profiles, API gateways, and saved session tokens will be encrypted with AES-256-GCM. Enter a master password for unpacking on another machine.");
            ConfirmContainer.Visibility = Visibility.Visible;
            SubmitButton.Content = L10n.T("Экспортировать", "Export");
        }
        else
        {
            Title = L10n.T("Импорт зашифрованного пакета (.agpack)", "Import Encrypted Package (.agpack)");
            DialogTitleText.Text = L10n.T("Ввод мастер-пароля", "Enter Master Password");
            DialogHelpText.Text = L10n.T(
                "Введите мастер-пароль, заданный при создании пакета, для расшифровки и добавления профилей.",
                "Enter the master password set during export to decrypt and restore profiles.");
            ConfirmContainer.Visibility = Visibility.Collapsed;
            SubmitButton.Content = L10n.T("Импортировать", "Import");
        }

        PasswordLabel.Text = L10n.T("Мастер-пароль", "Master password");
        ConfirmLabel.Text = L10n.T("Подтверждение пароля", "Confirm password");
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

        if (_isExport)
        {
            if (pwd.Length < 6)
            {
                ShowError(L10n.T("Пароль должен содержать минимум 6 символов.", "Password must be at least 6 characters long."));
                return;
            }

            if (pwd != ConfirmPasswordInput.Password)
            {
                ShowError(L10n.T("Введенные пароли не совпадают.", "Passwords do not match."));
                return;
            }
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
