using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using AgentSwitcher.Core;

namespace AgentSwitcher.App;

public partial class ManualUsageDialog : Window
{
    public IReadOnlyList<QuotaWindow> Windows { get; private set; } = [];
    public ObservableCollection<ManualQuotaEditorRow> Rows { get; } = [];
    public string PreserveHint => L10n.T(
        "Изменятся только отредактированные строки. Остальные лимиты сохранятся без изменений.",
        "Only edited rows will change. All other usage windows will be preserved.");
    public string LimitColumnText => L10n.T("Лимит", "Window");
    public string HoursColumnText => L10n.T("Часы", "Hours");
    public string RemainingColumnText => L10n.T("Остаток, %", "Remaining, %");
    public string ResetColumnText => L10n.T("Дата сброса", "Reset date");

    public ManualUsageDialog(AccountRowViewModel row)
    {
        InitializeComponent();
        WindowTheme.Attach(this);
        DataContext = this;
        foreach (var quota in row.AllQuotas)
            Rows.Add(new ManualQuotaEditorRow(quota.Label, quota.Window));
        if (Rows.Count == 0)
            Rows.Add(new ManualQuotaEditorRow(L10n.T("Новый лимит", "New window"),
                new QuotaWindow("weekly", TimeSpan.FromDays(7).TotalSeconds, 0, null, QuotaSource.Manual)));
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var edited = new List<QuotaWindow>();
        foreach (var row in Rows)
        {
            if (!double.TryParse(row.HoursText, NumberStyles.Number, CultureInfo.CurrentCulture, out var hours) || hours <= 0 || hours > 24 * 366 ||
                !double.TryParse(row.PercentText, NumberStyles.Number, CultureInfo.CurrentCulture, out var percent) || percent is < 0 or > 100)
            {
                AppDialog.ShowWarning(
                    L10n.T($"Проверьте длительность и остаток для «{row.Label}».", $"Check the duration and remaining value for “{row.Label}”."),
                    L10n.T("Проверьте значения", "Check the values"), this);
                return;
            }

            DateTimeOffset? reset = null;
            if (!string.IsNullOrWhiteSpace(row.ResetText))
            {
                if (!DateTime.TryParse(row.ResetText, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out var parsed))
                {
                    AppDialog.ShowWarning(
                        L10n.T($"Проверьте дату сброса для «{row.Label}».", $"Check the reset date for “{row.Label}”."),
                        L10n.T("Проверьте значения", "Check the values"), this);
                    return;
                }
                reset = new DateTimeOffset(parsed);
            }

            var seconds = TimeSpan.FromHours(hours).TotalSeconds;
            if (!row.HasChanged(seconds, percent, reset)) continue;
            edited.Add(new QuotaWindow(row.Kind, seconds, percent, reset, QuotaSource.Manual));
        }

        if (edited.Count == 0)
        {
            AppDialog.ShowWarning(L10n.T("Нет изменений для сохранения.", "There are no changes to save."), L10n.T("Ручные лимиты", "Manual usage"), this);
            return;
        }
        Windows = edited;
        DialogResult = true;
    }
}

public sealed class ManualQuotaEditorRow
{
    private readonly QuotaWindow _original;

    public ManualQuotaEditorRow(string label, QuotaWindow original)
    {
        Label = label;
        _original = original;
        Kind = original.Kind;
        HoursText = ((original.WindowSeconds ?? TimeSpan.FromDays(7).TotalSeconds) / 3600).ToString("0.#", CultureInfo.CurrentCulture);
        PercentText = (original.PercentLeft ?? 0).ToString("0.#", CultureInfo.CurrentCulture);
        ResetText = original.ResetAt?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? "";
    }

    public string Label { get; }
    public string Kind { get; }
    public string HoursText { get; set; }
    public string PercentText { get; set; }
    public string ResetText { get; set; }
    public string SourceHint => _original.Source switch
    {
        QuotaSource.Manual => L10n.T("введено вручную", "manual"),
        QuotaSource.Cached => L10n.T("сохранённые данные", "cached"),
        _ => L10n.T("получено автоматически", "automatic")
    };
    public string HoursAutomationText => L10n.T($"Длительность {Label}, часов", $"{Label} duration in hours");
    public string PercentAutomationText => L10n.T($"Остаток {Label}, процентов", $"{Label} remaining percent");
    public string ResetHint => L10n.T("Можно оставить пустым. Пример: 29.08.2026 18:30", "Optional. Example: 8/29/2026 6:30 PM");

    public bool HasChanged(double seconds, double percent, DateTimeOffset? reset)
    {
        var originalReset = _original.ResetAt?.RoundToNearestMinute();
        var editedReset = reset?.RoundToNearestMinute();
        return Math.Abs((_original.WindowSeconds ?? 0) - seconds) > 0.5 ||
               Math.Abs((_original.PercentLeft ?? 0) - percent) > 0.001 ||
               originalReset != editedReset;
    }
}
