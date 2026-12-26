using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using AgentSwitcher.Core;

namespace AgentSwitcher.App;

public partial class PackageExportDialog : Window
{
    public sealed class ProfileExportSelectionItem : INotifyPropertyChanged
    {
        private bool _isSelected;
        public AccountProfile Profile { get; }
        public string ProviderText => ProviderDisplay.Name(Profile.Provider);
        public string DisplayName => Profile.DisplayName;
        public string MaskedEmail { get; }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
                }
            }
        }

        public ProfileExportSelectionItem(AccountProfile profile, bool isSelected, bool showFullEmail)
        {
            Profile = profile;
            _isSelected = isSelected;
            MaskedEmail = IdentityMasker.FormatEmail(profile.Email, showFullEmail);
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly List<ProfileExportSelectionItem> _items = [];

    public string Password { get; private set; } = "";
    public PackageExportOptions ExportOptions { get; private set; } = new();

    public PackageExportDialog(IReadOnlyList<AccountProfile> profiles, Guid? preselectedProfileId = null, bool showFullEmail = false)
    {
        InitializeComponent();

        Title = L10n.T("Экспорт зашифрованного пакета (.agpack)", "Export Encrypted Package (.agpack)");
        DialogTitleText.Text = L10n.Get("ExportPackage");
        DialogHelpText.Text = L10n.T(
            "Для переноса на другой ПК оставьте сессии включёнными. Храните пароль отдельно от файла .agpack.",
            "Keep saved sessions enabled to move accounts to another PC. Store the password separately from the .agpack file.");

        ScopeAllRadio.Content = L10n.Get("ExportScopeAll");
        ScopeSelectedRadio.Content = L10n.Get("ExportScopeSelected");

        IncludeSessionsText.Text = L10n.T("Сохранённые сессии и заметки", "Saved sessions and notes");
        IncludeSessionsHelpText.Text = L10n.T(
            "С действующей сессией можно переключиться без входа. Снимите галочку, чтобы сохранить только список аккаунтов.",
            "Valid sessions let you switch without signing in again. Uncheck to save only the account list.");
        IncludeApiText.Text = L10n.T("API-шлюзы и ключи", "API gateways and keys");
        IncludeApiHelpText.Text = L10n.T("Добавить все API-шлюзы независимо от выбора аккаунтов.", "Include all gateways regardless of the accounts selected.");
        WeakPasswordHint.Text = L10n.T("Короткий пароль легко угадать. Не передавайте файл другим людям.",
            "Short passwords are easy to guess. Keep this file private.");

        PasswordLabel.Text = L10n.T("Пароль файла", "File password");
        ConfirmLabel.Text = L10n.T("Подтверждение пароля", "Confirm password");
        CancelButton.Content = L10n.T("Отмена", "Cancel");
        SubmitButton.Content = L10n.T("Сохранить как…", "Save as…");

        foreach (var p in profiles)
        {
            bool isSelected = preselectedProfileId == null || p.Id == preselectedProfileId.Value;
            _items.Add(new ProfileExportSelectionItem(p, isSelected, showFullEmail));
        }

        ProfileItemsControl.ItemsSource = _items;

        if (preselectedProfileId != null)
        {
            ScopeSelectedRadio.IsChecked = true;
            ProfileListContainer.Visibility = Visibility.Visible;
        }

        Loaded += (_, _) => PasswordInput.Focus();
    }

    private void ScopeRadio_Changed(object sender, RoutedEventArgs e)
    {
        if (ProfileListContainer != null)
        {
            ProfileListContainer.Visibility = ScopeSelectedRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void Sessions_Unchecked(object sender, RoutedEventArgs e) => IncludeApiCheckbox.IsChecked = false;

    private void Password_Changed(object sender, RoutedEventArgs e)
    {
        using var password = PasswordInput.SecurePassword;
        WeakPasswordHint.Visibility = password.Length is > 0 and < 12 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Submit_Click(object sender, RoutedEventArgs e)
    {
        var pwd = PasswordInput.Password;
        if (string.IsNullOrWhiteSpace(pwd))
        {
            ShowError(L10n.T("Пароль не может быть пустым.", "Password cannot be empty."));
            return;
        }

        if (pwd != ConfirmPasswordInput.Password)
        {
            ShowError(L10n.T("Введенные пароли не совпадают.", "Passwords do not match."));
            return;
        }

        List<Guid>? selectedIds = null;
        if (ScopeSelectedRadio.IsChecked == true)
        {
            selectedIds = _items.Where(x => x.IsSelected).Select(x => x.Profile.Id).ToList();
            if (selectedIds.Count == 0)
            {
                ShowError(L10n.T("Выберите хотя бы один аккаунт для экспорта.", "Select at least one account to export."));
                return;
            }
        }

        Password = pwd;
        ExportOptions = new PackageExportOptions(
            ProfileIds: selectedIds,
            IncludeApiConnections: IncludeSessionsCheckbox.IsChecked == true && IncludeApiCheckbox.IsChecked == true,
            ProfilesOnly: IncludeSessionsCheckbox.IsChecked != true);

        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void ShowError(string msg)
    {
        ErrorText.Text = msg;
        ErrorBanner.Visibility = Visibility.Visible;
    }
}
