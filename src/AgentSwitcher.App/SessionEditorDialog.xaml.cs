using System.Windows;
using System.Globalization;
using AgentSwitcher.Core;

namespace AgentSwitcher.App;

public partial class SessionEditorDialog : Window
{
    public string AccountName => NameBox.Text.Trim();
    public string Email => EmailBox.Text.Trim();
    public string UserNote => NoteBox.Text.Trim();
    public string? SubscriptionEnd => SubscriptionDate.SelectedDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public string Note => SubscriptionEnd is { } date ? $"{UserNote};subscription_date={date}" : UserNote;

    public SessionEditorDialog(string email = "", string name = "", string note = "", string? title = null, bool editing = false)
    {
        InitializeComponent();
        WindowTheme.Attach(this);
        EmailBox.Text = email; NameBox.Text = name;
        SubscriptionLabel.Text = L10n.T("Подписка до (пусто — автоматически)", "Subscription end (leave blank for automatic)");
        var metadata = AccountProfileExtensions.ParseMetadata(note);
        if (DateTime.TryParseExact(metadata.GetValueOrDefault("subscription_date"), "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var manual))
            SubscriptionDate.SelectedDate = manual;
        NoteBox.Text = metadata.GetValueOrDefault("note") ?? "";
        if (editing) SaveButton.Content = L10n.Get("Save");
        if (!string.IsNullOrWhiteSpace(title))
        {
            Title = title;
            Heading.Text = title;
            HeadingIcon.Text = "\uE70F";
            HeadingIcon.Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("AccentBrush");
            Description.Text = editing
                ? L10n.T("Здесь можно изменить данные карточки. Сохранённая сессия останется прежней.", "Edit the account details without changing the saved session.")
                : L10n.T("Укажите имя, по которому узнаете этот аккаунт в списке и трее.", "Choose a name you will recognize in the account list and tray.");
        }
        Loaded += (_, _) => { NameBox.Focus(); NameBox.SelectAll(); };
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(NameBox.Text))
        {
            AppDialog.ShowWarning(L10n.T("Введите название аккаунта.", "Enter an account name."), L10n.T("Проверка", "Validation"), this);
            NameBox.Focus(); return;
        }
        DialogResult = true;
    }
}
