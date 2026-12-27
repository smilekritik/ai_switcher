using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CheckBox = System.Windows.Controls.CheckBox;
using static AgentSwitcher.App.L10n;

namespace AgentSwitcher.App;

public partial class WindowBatchDialog : Window
{
    private sealed record Choice(WindowModel Model, string Label);
    private readonly CodexWindowService _service;
    private readonly bool _settingsOnly;
    private readonly WindowSelection _selection = new();
    private readonly List<WindowStep> _rows = [];
    private readonly Dictionary<Guid, CheckBox> _checks = [];
    private CancellationTokenSource? _running;
    private bool _closePending;
    internal bool Started { get; private set; }

    private WindowModel? SelectedModel => (Models.SelectedItem as Choice)?.Model;

    internal WindowBatchDialog(CodexWindowService service, bool settingsOnly)
    {
        InitializeComponent();
        WindowTheme.Attach(this);
        _service = service;
        _settingsOnly = settingsOnly;
        MaxHeight = SystemParameters.WorkArea.Height - 24;
        Heading.Text = settingsOnly ? Get("WindowModels") : Get("WindowSettings");
        Explanation.Text = Get(settingsOnly ? "WindowDefault" : "WindowHelp");
        ScanButton.Content = T("Сканировать", "Scan models");
        SaveButton.Content = settingsOnly ? T("Сохранить", "Save") : T("Отправить «1»", "Send “1”");
        Loaded += async (_, _) => await RunAsync(null);
        Closing += (_, e) =>
        {
            if (_running == null) return;
            e.Cancel = true;
            _closePending = true;
            _running.Cancel();
        };
    }

    private async void Scan_Click(object sender, RoutedEventArgs e) => await RunAsync(null);

    private async Task RunAsync(WindowRequest? request)
    {
        if (_running != null || Started) return;
        using var lifetime = _running = new CancellationTokenSource();
        var preferred = SelectedModel?.Id ?? _service.Selected?.Id ?? "gpt-6-luna";
        if (request != null)
        {
            Started = true;
            Selection.Visibility = SaveButton.Visibility = Visibility.Collapsed;
            Explanation.Text = request.Model.Name + "  ·  " + T("Запрос «1»", "Prompt “1”");
        }

        _rows.Clear();
        _checks.Clear();
        ResultRows.Children.Clear();
        RowsFrame.Visibility = ToggleAll.Visibility = Visibility.Collapsed;
        Models.ItemsSource = null;
        ScanButton.IsEnabled = Models.IsEnabled = SaveButton.IsEnabled = false;
        CancelButton.Content = T("Остановить", "Stop");
        var activity = Started ? T("Отправка", "Sending") : T("Поиск моделей", "Scanning models");
        Status.Text = activity + "…";
        ProgressBar.Visibility = Visibility.Visible;
        ProgressBar.IsIndeterminate = true;
        var progress = new Progress<WindowStep>(step =>
        {
            if (_running != lifetime) return;
            Status.Text = $"{activity} · {step.Index}/{step.Total} · {step.Name}";
            ProgressBar.IsIndeterminate = false;
            ProgressBar.Maximum = step.Total;
            ProgressBar.Value = step.Index;
            if (step.Result == null) return;
            _rows.Add(step);
            AddRow(step, false);
        });
        try
        {
            await Task.Run(() => _service.RunAsync(request, progress, lifetime.Token));
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            if (_rows.Count == 0) Status.Text = T("Нет доступных аккаунтов Codex.", "No eligible Codex accounts.");
            else if (!Started)
            {
                var options = CodexWindowService.Choices(_rows.Select(r => r.Result!))
                    .Select(x => new Choice(x.Model, $"{x.Model.Name}  ·  {x.Count}/{_rows.Count}")).ToList();
                Models.ItemsSource = options;
                Models.SelectedItem = options.FirstOrDefault(x => x.Model.Id == preferred);
                Status.Text = options.Count == 0 ? T("Модели не найдены.", "No models found.")
                    : T("Выберите модель. Справа указано число аккаунтов с ней.", "Choose a model. The count shows how many accounts list it.");
            }
            else
            {
                var sent = _rows.Count(x => x.Result?.Outcome == WindowOutcome.Sent);
                Status.Text = T($"Отправлено · {sent} из {request!.ProfileIds.Count}", $"Sent · {sent} of {request!.ProfileIds.Count}");
            }
        }
        catch (OperationCanceledException)
        {
            Status.Text = Started ? T("Остановлено. Отправленные запросы учитываются в лимитах.", "Stopped. Requests already sent still count toward usage.")
                : T("Сканирование остановлено.", "Scan stopped.");
        }
        catch (Exception) { Status.Text = T("Не удалось завершить операцию.", "Could not finish the operation."); }
        finally
        {
            _running = null;
            ProgressBar.Visibility = Visibility.Collapsed;
            ScanButton.IsEnabled = Models.IsEnabled = !Started;
            CancelButton.Content = T("Закрыть", "Close");
            UpdateSelection();
            if (_closePending) Close();
        }
    }

    private void Selection_Changed(object sender, SelectionChangedEventArgs e) => UpdateSelection();

    private void UpdateSelection()
    {
        if (_running != null || Started || SelectedModel == null) return;
        if (_settingsOnly) { SaveButton.IsEnabled = true; return; }
        _checks.Clear();
        ResultRows.Children.Clear();
        foreach (var row in _rows) AddRow(row, true);
        RefreshCount();
    }

    private void RefreshCount()
    {
        var ids = _selection.CreateRequest(_rows, SelectedModel)?.ProfileIds;
        foreach (var (id, box) in _checks) box.IsChecked = ids?.Contains(id) == true;
        var count = ids?.Count ?? 0;
        Status.Text = T($"Выбрано аккаунтов · {count} из {_rows.Count}", $"Accounts selected · {count} of {_rows.Count}");
        ToggleAll.Visibility = Visibility.Visible;
        ToggleAll.Content = count == _checks.Count ? T("Снять все", "Clear all") : T("Выбрать все", "Select all");
        SaveButton.IsEnabled = count > 0;
    }

    private void ToggleAll_Click(object sender, RoutedEventArgs e)
    {
        var select = _checks.Values.Any(box => box.IsChecked != true);
        foreach (var id in _checks.Keys) _selection.Set(id, select);
        RefreshCount();
    }

    private void AddRow(WindowStep step, bool choose)
    {
        var row = step.Result!;
        var line = new DockPanel { MinHeight = 36, LastChildFill = true };
        var supported = WindowSelection.Supports(step, SelectedModel);
        var label = choose && row.Outcome == WindowOutcome.Scanned
            ? supported ? T("Доступна", "Available") : T("Нет модели", "Model unavailable")
            : ResultText(row);
        var status = new TextBlock { Text = label, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        status.SetResourceReference(ForegroundProperty, row.Outcome == WindowOutcome.Sent ? "SuccessBrush" :
            row.Outcome == WindowOutcome.Scanned && (!choose || supported) ? "SecondaryTextBrush" : "WarningBrush");
        DockPanel.SetDock(status, Dock.Right);
        line.Children.Add(status);
        var name = new TextBlock { Text = row.Name, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center, ToolTip = row.Name };
        if (choose)
        {
            var box = new CheckBox { Content = name, IsEnabled = supported, Margin = new Thickness(0) };
            AutomationProperties.SetName(box, row.Name);
            if (supported)
            {
                _checks.Add(step.Id, box);
                box.Click += (_, _) => { _selection.Set(step.Id, box.IsChecked == true); RefreshCount(); };
            }
            line.Children.Add(box);
        }
        else line.Children.Add(name);
        ResultRows.Children.Add(line);
        RowsFrame.Visibility = Visibility.Visible;
    }

    private static string ResultText(WindowResult row)
    {
        return row.Outcome switch
        {
            WindowOutcome.Scanned => T($"Моделей · {row.Models!.Count}", $"Models · {row.Models!.Count}"),
            WindowOutcome.Sent when row.SameWindow && row.ResetAt is { } same && same > DateTimeOffset.Now =>
                T($"Отправлено · тот же сброс в {same.LocalDateTime:HH:mm}", $"Sent · same reset at {same.LocalDateTime:HH:mm}"),
            WindowOutcome.Sent => row.ResetAt is { } time && time > DateTimeOffset.Now
                ? T($"Отправлено · сброс в {time.LocalDateTime:HH:mm}", $"Sent · reset at {time.LocalDateTime:HH:mm}")
                : T("Отправлено · таймер не подтверждён", "Sent · timer unconfirmed"),
            WindowOutcome.Exhausted => T("Лимит исчерпан", "Quota exhausted"),
            WindowOutcome.Login => T("Проверьте вход", "Check sign-in"),
            WindowOutcome.Duplicate => T("Повтор аккаунта", "Duplicate account"),
            WindowOutcome.MissingCli => T("Не найден Codex CLI", "Codex CLI not found"),
            WindowOutcome.Unavailable => T("Модель недоступна", "Model unavailable"),
            WindowOutcome.Timeout => T("Время ожидания истекло", "Timed out"),
            _ => T("Не удалось подтвердить", "Could not confirm")
        };
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_running == null) Close();
        else _running.Cancel();
    }

    private async void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedModel is not { } model || _running != null || Started) return;
        if (!_settingsOnly)
        {
            if (_selection.CreateRequest(_rows, model) is { } request) await RunAsync(request);
            return;
        }
        try
        {
            _service.Save(model);
            DialogResult = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status.Text = T("Не удалось сохранить модель.", "Could not save your selection.");
        }
    }
}

public partial class MainWindow
{
    private readonly CodexWindowService _windows;
    private bool _windowBatchOpen;

    private void RefreshWindowModel()
    {
        SavedWindowModel.Text = _windows.Selected?.Name ?? T("Авто · GPT-6 Luna, если доступна", "Auto · GPT-6 Luna when available");
        StartWindowsButton.ToolTip = Get("WindowHelp");
    }

    private void WindowModels_Click(object sender, RoutedEventArgs e) => OpenWindowBatch(true);

    private async void StartWindows_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsBusy || _addingAccount || _switchingTargetName != null)
        {
            _viewModel.StatusMessage = T("Дождитесь завершения текущей операции.", "Wait for the current operation to finish.");
            return;
        }
        if (OpenWindowBatch(false) && !_quitting)
        {
            try { await _viewModel.ProviderAccounts.ReloadProfilesAsync(false); }
            catch (Exception) { _viewModel.StatusMessage = T("Обновите лимиты вручную.", "Refresh usage to update the cards."); }
        }
    }

    private bool OpenWindowBatch(bool settingsOnly)
    {
        if (_windowBatchOpen) return false;
        _windowBatchOpen = true;
        try
        {
            var dialog = new WindowBatchDialog(_windows, settingsOnly) { Owner = this };
            dialog.ShowDialog();
            RefreshWindowModel();
            return dialog.Started;
        }
        finally { _windowBatchOpen = false; }
    }
}
