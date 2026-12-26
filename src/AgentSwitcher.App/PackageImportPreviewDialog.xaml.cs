using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using AgentSwitcher.Core;

namespace AgentSwitcher.App;

public partial class PackageImportPreviewDialog : Window
{
    public sealed class ProfileImportDisplayItem : INotifyPropertyChanged
    {
        private bool _isSelected;
        public PackageProfilePreviewItem Item { get; }
        public string ProviderText => ProviderDisplay.Name(Item.Profile.Provider);
        public string DisplayName => Item.Profile.DisplayName;
        public string MaskedEmail { get; }
        public bool HasEmail => !string.IsNullOrWhiteSpace(Item.Profile.Email);
        public string SessionText => Item.HasCredentials
            ? L10n.T("Сессия в файле", "Saved session included")
            : L10n.T("Без сессии", "No saved session");
        public string? ConflictReason => Item.ConflictReason;
        public bool HasConflictReason => !string.IsNullOrWhiteSpace(Item.ConflictReason);

        public string BadgeText { get; }
        public Brush BadgeBackground { get; }
        public Brush BadgeForeground { get; }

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

        public ProfileImportDisplayItem(PackageProfilePreviewItem item, bool showFullEmail)
        {
            Item = item;
            _isSelected = item.ConflictStatus == ProfileImportConflictStatus.NewAccount || item.CanRestoreSession;
            MaskedEmail = IdentityMasker.FormatEmail(item.Profile.Email, showFullEmail);

            switch (item.ConflictStatus)
            {
                case ProfileImportConflictStatus.SameRealAccount:
                    BadgeText = item.CanRestoreSession
                        ? L10n.T("Восстановить вход", "Restore session")
                        : L10n.T("Уже есть", "Already exists");
                    BadgeBackground = (Brush)Application.Current.FindResource("ControlBrush");
                    BadgeForeground = (Brush)Application.Current.FindResource(item.CanRestoreSession ? "FocusBrush" : "SecondaryTextBrush");
                    break;
                case ProfileImportConflictStatus.Conflict:
                    BadgeText = L10n.T("Конфликт / Внимание", "Conflict / Ambiguous");
                    BadgeBackground = (Brush)Application.Current.FindResource("DangerBackgroundBrush");
                    BadgeForeground = (Brush)Application.Current.FindResource("DangerBrush");
                    break;
                default:
                    BadgeText = L10n.T("Новый аккаунт", "New account");
                    BadgeBackground = (Brush)Application.Current.FindResource("SuccessBadgeBrush");
                    BadgeForeground = (Brush)Application.Current.FindResource("SuccessBrush");
                    break;
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    public sealed class ApiImportDisplayItem : INotifyPropertyChanged
    {
        private bool _isSelected;
        public PackageApiConnectionPreviewItem Item { get; }
        public string DisplayName => Item.ApiConnection.DisplayName;
        public string BaseUrl => Item.ApiConnection.BaseUrl;
        public bool AlreadyExists => Item.AlreadyExists;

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

        public ApiImportDisplayItem(PackageApiConnectionPreviewItem item)
        {
            Item = item;
            _isSelected = false;
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly List<ProfileImportDisplayItem> _profileItems = [];
    private readonly List<ApiImportDisplayItem> _apiItems = [];

    public PackageImportOptions ImportOptions { get; private set; } = new();

    public PackageImportPreviewDialog(PackageImportPreview preview, bool showFullEmail = false)
    {
        InitializeComponent();

        Title = L10n.T("Предпросмотр импорта пакета", "Package Import Preview");
        DialogTitleText.Text = L10n.T("Импорт аккаунтов", "Import accounts");
        var sessionCount = preview.Profiles.Count(p => p.HasCredentials);
        DialogHelpText.Text = L10n.T(
            $"Аккаунтов в файле — {preview.Profiles.Count}. Сохранённых сессий — {sessionCount}.",
            $"The file contains {preview.Profiles.Count} accounts and {sessionCount} saved sessions.");
        if (sessionCount < preview.Profiles.Count)
            DialogHelpText.Text += L10n.T(" Для новых аккаунтов без сессии потребуется вход.",
                " New accounts without a session will require sign-in.");
        if (preview.Profiles.Any(p => p.CanRestoreSession))
            DialogHelpText.Text += L10n.T(" Для ранее добавленных профилей без сессии выбран режим «Восстановить вход».",
                " Restore session is selected for matching profiles without a local session.");
        if (preview.Profiles.Any(p => p.ConflictStatus == ProfileImportConflictStatus.SameRealAccount && !p.CanRestoreSession))
            DialogHelpText.Text += L10n.T(" Выбор «Уже есть» обновит профиль и заменит его сессию, если она есть в файле.",
                " Selecting an existing account updates its profile and replaces its session if the file includes one.");

        FormatLabel.Text = L10n.T("Формат: ", "Format: ");
        DateLabel.Text = L10n.T("Дата: ", "Date: ");
        AccountsSectionTitle.Text = L10n.T("Аккаунты для импорта", "Accounts to import");
        SelectAllButton.Content = L10n.T("Выбрать все", "Select all");
        NewOnlyButton.Content = L10n.T("Только новые", "New only");
        DeselectAllButton.Content = L10n.T("Снять выбор", "Deselect all");
        ApiSectionTitle.Text = L10n.T("API-шлюзы для импорта", "API gateways to import");
        CancelButton.Content = L10n.T("Отмена", "Cancel");

        FormatValueText.Text = preview.FormatVersion;
        DateValueText.Text = preview.ExportedAt.ToLocalTime().ToString("g");

        foreach (var p in preview.Profiles)
        {
            _profileItems.Add(new ProfileImportDisplayItem(p, showFullEmail));
        }
        ProfilesItemsControl.ItemsSource = _profileItems;

        if (preview.ApiConnections.Count > 0)
        {
            ApiSectionContainer.Visibility = Visibility.Visible;
            foreach (var a in preview.ApiConnections)
            {
                _apiItems.Add(new ApiImportDisplayItem(a));
            }
            ApiItemsControl.ItemsSource = _apiItems;
        }

        UpdateSubmitButtonText();
    }

    private void Item_Click(object sender, RoutedEventArgs e) => UpdateSubmitButtonText();

    private void UpdateSubmitButtonText()
    {
        int count = _profileItems.Count(x => x.IsSelected) + _apiItems.Count(x => x.IsSelected);
        SubmitButton.Content = L10n.T($"Импортировать ({count})", $"Import ({count})");
        SubmitButton.IsEnabled = count > 0;
    }

    private void NewOnly_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _profileItems) item.IsSelected = item.Item.ConflictStatus == ProfileImportConflictStatus.NewAccount;
        foreach (var item in _apiItems) item.IsSelected = false;
        UpdateSubmitButtonText();
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _profileItems) item.IsSelected = true;
        foreach (var item in _apiItems) item.IsSelected = true;
        UpdateSubmitButtonText();
    }

    private void DeselectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _profileItems) item.IsSelected = false;
        foreach (var item in _apiItems) item.IsSelected = false;
        UpdateSubmitButtonText();
    }

    private void Submit_Click(object sender, RoutedEventArgs e)
    {
        var selectedProfiles = _profileItems.Where(x => x.IsSelected).Select(x => x.Item.Profile.Id).ToList();
        var selectedApis = _apiItems.Where(x => x.IsSelected).Select(x => x.Item.ApiConnection.Id).ToList();

        ImportOptions = new PackageImportOptions(
            SelectedProfileIds: selectedProfiles,
            SelectedApiConnectionIds: selectedApis,
            UpdateExistingProfiles: _profileItems.Any(x => x.IsSelected && !x.Item.CanRestoreSession &&
                x.Item.ConflictStatus != ProfileImportConflictStatus.NewAccount),
            RestoreMissingSessionIds: _profileItems.Where(x => x.IsSelected && x.Item.CanRestoreSession)
                .Select(x => x.Item.Profile.Id).ToList());

        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
