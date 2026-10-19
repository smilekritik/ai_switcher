using System.Windows;

namespace AgentSwitcher.App;

public partial class SessionEditorDialog : Window
{
    public string AccountName => NameBox.Text.Trim();
    public string Email => EmailBox.Text.Trim();
    public string Note => NoteBox.Text.Trim();

    public SessionEditorDialog(string email = "", string name = "", string note = "", string? title = null)
    {
        InitializeComponent();
        WindowTheme.Attach(this);
        EmailBox.Text = email; NameBox.Text = name; NoteBox.Text = note;
        if (!string.IsNullOrWhiteSpace(title))
        {
            Title = title;
            Heading.Text = title;
            HeadingIcon.Text = "\uE70F";
            HeadingIcon.Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("AccentBrush");
            Description.Text = L10n.T("Измените отображаемое имя, email или заметку. Сохранённая сессия и её токены останутся без изменений.", "Edit the display name, email, or note. The saved session and its tokens will remain unchanged.");
        }
        Loaded += (_, _) => NameBox.Focus();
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
