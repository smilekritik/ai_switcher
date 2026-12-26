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

    private readonly bool _profilesOnly;

    public PackageExportDialog(IReadOnlyList<AccountProfile> profiles, Guid? preselectedProfileId = null, bool showFullEmail = false, bool profilesOnly = false)
    {
        InitializeComponent();

        Title = L10n.T("Экспорт зашифрованного пакета (.agpack)", "Export Encrypted Package (.agpack)");
        DialogTitleText.Text = L10n.T("Экспорт профилей и сессий", "Export Profiles & Sessions");
        DialogHelpText.Text = L10n.T(
            "Профили, сохраненные сессии и API-шлюзы будут защищены алгоритмом AES-256-GCM (PBKDF2 600K).",
            "Profiles, saved sessions, and API gateways will be protected with AES-256-GCM (PBKDF2 600K).");

        ScopeLabel.Text = L10n.T("Область экспорта", "Export Scope");
        ScopeAllRadio.Content = L10n.T("Все аккаунты", "All accounts");
        ScopeSelectedRadio.Content = L10n.T("Выбранные аккаунты", "Selected accounts");

        IncludeApiText.Text = L10n.T("Включить API-шлюзы", "Include API connections");
        IncludeApiHelpText.Text = L10n.T("Включить настройки и защищенные ключи API-шлюзов в пакет", "Include API gateway settings and encrypted credentials in the package");

        PasswordLabel.Text = L10n.T("Мастер-пароль", "Master password");
        ConfirmLabel.Text = L10n.T("Подтверждение пароля", "Confirm password");
        CancelButton.Content = L10n.T("Отмена", "Cancel");
        SubmitButton.Content = L10n.T("Экспортировать", "Export");
        _profilesOnly = profilesOnly;
        if (profilesOnly)
        {
            DialogTitleText.Text = L10n.T("Перенос аккаунтов на другой ПК", "Move accounts to another PC");
            DialogHelpText.Text = L10n.T(
                "Список профилей защищён паролем. На другом ПК выберите «Импорт», откройте файл .agpack и войдите в новые аккаунты. Сессии, заметки и ключи не копируются.",
                "Open this password-protected .agpack via Import on the other PC and sign in to the new accounts. Sessions, notes and keys are excluded.");
            IncludeApiCheckbox.Visibility = Visibility.Collapsed;
        }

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

    private void Submit_Click(object sender, RoutedEventArgs e)
    {
        var pwd = PasswordInput.Password;
        if (string.IsNullOrWhiteSpace(pwd))
        {
            ShowError(L10n.T("Пароль не может быть пустым.", "Password cannot be empty."));
            return;
        }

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
            IncludeApiConnections: IncludeApiCheckbox.IsChecked == true,
            ProfilesOnly: _profilesOnly);

        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void ShowError(string msg)
    {
        ErrorText.Text = msg;
        ErrorBanner.Visibility = Visibility.Visible;
    }
}
