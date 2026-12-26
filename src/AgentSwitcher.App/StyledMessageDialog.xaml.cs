using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Color = System.Windows.Media.Color;

namespace AgentSwitcher.App;

public enum StyledDialogType
{
    Error,
    Warning,
    Information,
    Success,
    Question
}

public enum StyledDialogButtons
{
    Ok,
    OkCancel,
    YesNo
}

public partial class StyledMessageDialog : Window
{
    private bool? _dialogResult;

    public StyledMessageDialog(string message, string title, StyledDialogType type, StyledDialogButtons buttons, bool isDestructive = false, string? details = null)
    {
        InitializeComponent();
        Configure(message, title, type, buttons, isDestructive, details);
    }

    private void Configure(string message, string title, StyledDialogType type, StyledDialogButtons buttons, bool isDestructive, string? details)
    {
        TitleText.Text = title;
        MessageText.Text = message;

        if (!string.IsNullOrWhiteSpace(details))
        {
            DetailsText.Text = details;
            DetailsExpander.Visibility = Visibility.Visible;
        }

        switch (type)
        {
            case StyledDialogType.Error:
                IconBadge.Background = new SolidColorBrush(Color.FromRgb(0x32, 0x14, 0x17));
                IconBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
                IconGlyph.Text = "\uEA39";
                IconGlyph.Foreground = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
                break;
            case StyledDialogType.Warning:
                IconBadge.Background = new SolidColorBrush(Color.FromRgb(0x33, 0x24, 0x12));
                IconBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
                IconGlyph.Text = "\uE7BA";
                IconGlyph.Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
                break;
            case StyledDialogType.Success:
                IconBadge.Background = new SolidColorBrush(Color.FromRgb(0x12, 0x2C, 0x24));
                IconBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));
                IconGlyph.Text = "\uE73E";
                IconGlyph.Foreground = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));
                break;
            case StyledDialogType.Question:
                IconBadge.Background = new SolidColorBrush(Color.FromRgb(0x1C, 0x25, 0x3B));
                IconBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6));
                IconGlyph.Text = "\uE897";
                IconGlyph.Foreground = new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6));
                break;
            default: // Information
                IconBadge.Background = new SolidColorBrush(Color.FromRgb(0x13, 0x25, 0x3A));
                IconBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x2F, 0x80, 0xED));
                IconGlyph.Text = "\uE946";
                IconGlyph.Foreground = new SolidColorBrush(Color.FromRgb(0x2F, 0x80, 0xED));
                break;
        }

        switch (buttons)
        {
            case StyledDialogButtons.YesNo:
                CancelButton.Visibility = Visibility.Visible;
                CancelButton.Content = L10n.T("Нет", "No");
                PrimaryButton.Content = L10n.T("Да", "Yes");
                if (isDestructive && TryFindResource("DangerButton") is Style dangerStyle)
                {
                    PrimaryButton.Style = dangerStyle;
                }
                break;
            case StyledDialogButtons.OkCancel:
                CancelButton.Visibility = Visibility.Visible;
                CancelButton.Content = L10n.T("Отмена", "Cancel");
                PrimaryButton.Content = L10n.T("ОК", "OK");
                break;
            default: // Ok
                CancelButton.Visibility = Visibility.Collapsed;
                PrimaryButton.Content = L10n.T("ОК", "OK");
                break;
        }
    }

    private void Window_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed) DragMove();
    }

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            _dialogResult = false;
            Close();
        }
    }

    private void Primary_Click(object sender, RoutedEventArgs e)
    {
        _dialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _dialogResult = false;
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        _dialogResult = false;
        Close();
    }

    public static bool? Show(Window? owner, string message, string title, StyledDialogType type, StyledDialogButtons buttons = StyledDialogButtons.Ok, bool isDestructive = false, string? details = null)
    {
        if (Application.Current is not null && !Application.Current.Dispatcher.CheckAccess())
        {
            return Application.Current.Dispatcher.Invoke(() => Show(owner, message, title, type, buttons, isDestructive, details));
        }

        var resolvedOwner = owner ?? GetActiveWindow();
        var friendlyMessage = type == StyledDialogType.Error ? L10n.FriendlyError(message) : message;
        var dialog = new StyledMessageDialog(friendlyMessage, title, type, buttons, isDestructive, details);

        if (resolvedOwner is not null && resolvedOwner.IsVisible)
        {
            dialog.Owner = resolvedOwner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        dialog.ShowDialog();
        return dialog._dialogResult;
    }

    private static Window? GetActiveWindow()
    {
        try
        {
            var app = Application.Current;
            if (app is null) return null;
            return app.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsVisible)
                ?? app.MainWindow;
        }
        catch { return null; }
    }
}

public static class AppDialog
{
    public static void ShowError(string message, string? title = null, Window? owner = null, string? details = null) =>
        StyledMessageDialog.Show(owner, message, title ?? L10n.T("Ошибка", "Error"), StyledDialogType.Error, StyledDialogButtons.Ok, false, details);

    public static void ShowWarning(string message, string? title = null, Window? owner = null) =>
        StyledMessageDialog.Show(owner, message, title ?? L10n.T("Предупреждение", "Warning"), StyledDialogType.Warning, StyledDialogButtons.Ok);

    public static void ShowInfo(string message, string? title = null, Window? owner = null) =>
        StyledMessageDialog.Show(owner, message, title ?? L10n.T("Информация", "Information"), StyledDialogType.Information, StyledDialogButtons.Ok);

    public static bool ShowConfirm(string message, string? title = null, bool isDestructive = false, Window? owner = null) =>
        StyledMessageDialog.Show(owner, message, title ?? L10n.T("Подтверждение", "Confirmation"),
            isDestructive ? StyledDialogType.Warning : StyledDialogType.Question,
            StyledDialogButtons.YesNo, isDestructive) == true;
}
