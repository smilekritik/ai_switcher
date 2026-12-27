using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using AgentSwitcher.Core;
using CheckBox = System.Windows.Controls.CheckBox;
using static AgentSwitcher.App.L10n;

namespace AgentSwitcher.App;

public partial class WindowBatchDialog : Window
{
    private sealed record Choice(WindowModel? Model, string Label);
    private readonly CodexWindowService _service;
    private readonly bool _settingsOnly;
    private readonly WindowSelection _selection = new();
    private readonly Guid? _only;
    private readonly Dictionary<Guid, CheckBox> _checks = [];
    private CancellationTokenSource? _running;
    private bool _closePending;
    internal bool Started { get; private set; }

    private WindowModel? SelectedModel => (Models.SelectedItem as Choice)?.Model;

    internal WindowBatchDialog(CodexWindowService service, bool settingsOnly, Guid? only = null)
    {
        InitializeComponent();
        WindowTheme.Attach(this);
        _service = service;
        _settingsOnly = settingsOnly;
        _only = only;
        MaxHeight = SystemParameters.WorkArea.Height - 24;
        Heading.Text = settingsOnly ? Get("WindowModels") : Get(only == null ? "WindowSettings" : "StartOneWindow");
        Explanation.Text = only == null ? Get(settingsOnly ? "WindowDefault" : "WindowHelp")
            : T("Отправить «1» во временный чат этого аккаунта? Запрос расходует лимиты. Активный аккаунт не изменится.",
                "Send “1” in a temporary chat for this account? This uses quota and keeps your current account active.");
        ScanButton.Content = T("Повторить", "Retry");
        SaveButton.Content = settingsOnly ? T("Сохранить", "Save") : T("Отправить «1»", "Send “1”");
        Loaded += async (_, _) => await PrepareAsync();
        Closing += (_, e) =>
        {
            if (_running == null) return;
            e.Cancel = true;
            _closePending = true;
            _running.Cancel();
        };
    }

    private async void Retry_Click(object sender, RoutedEventArgs e) => await PrepareAsync();

    private void Busy(bool busy)
    {
        ProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ProgressBar.IsIndeterminate = busy;
        CancelButton.Content = busy ? T("Остановить", "Stop") : T("Закрыть", "Close");
        Models.IsEnabled = !busy;
        if (!busy)
        {
            _running = null;
            if (_closePending) Close();
        }
    }

    private async Task PrepareAsync()
    {
        if (_running != null || Started) return;
        using var lifetime = _running = new CancellationTokenSource();
        Busy(true);
        var previousChoice = (Models.SelectedItem as Choice)?.Model?.Id;
        Models.ItemsSource = null;
        _checks.Clear();
        ResultRows.Children.Clear();
        RowsFrame.Visibility = ToggleAll.Visibility = ScanButton.Visibility = Visibility.Collapsed;
        SaveButton.IsEnabled = false;
        Status.Text = T("Загрузка моделей…", "Loading models…");
        ModelCatalog? catalog = null;
        List<AccountProfile> accounts = [];
        try
        {
            accounts = await _service.AccountsAsync(_only, lifetime.Token);
            if (accounts.Count == 0)
            {
                Status.Text = T("Нет доступных аккаунтов Codex.", "No eligible Codex accounts.");
                return;
            }
            var first = CodexWindowService.CatalogAccount(accounts) ?? accounts[0];
            catalog = _service.Catalog.Fresh ? _service.Catalog.Current
                : await Task.Run(() => _service.ModelsAsync(first, lifetime.Token));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            Status.Text = T("Загрузка остановлена.", "Loading stopped.");
        }
        catch (Exception ex)
        {
            catalog = _service.Catalog.Current;
            Status.Text = ex is FileNotFoundException { Message: "Codex CLI" }
                ? T("Не найден Codex CLI.", "Codex CLI not found.")
                : T("Не удалось получить модели. Проверьте вход в Codex.", "Could not load models. Check your Codex sign-in.");
        }
        finally { Busy(false); }
        if (_closePending) return;
        if (catalog == null || !_service.Catalog.Fresh) ScanButton.Visibility = Visibility.Visible;
        if (catalog == null || accounts.Count == 0) return;

        var options = catalog.Models.Select(m => new Choice(m, m.Name)).ToList();
        var recommended = options.FirstOrDefault(c => c.Model?.Id == catalog.RecommendedId);
        var preferredId = previousChoice ?? _service.Selected?.Id;
        var preferred = options.FirstOrDefault(c => c.Model?.Id == preferredId);
        if (_settingsOnly)
        {
            var auto = new Choice(null, T("Авто", "Auto") + (recommended == null ? "" : " · " + recommended.Label));
            options.Insert(0, auto);
            preferred ??= auto;
        }
        else
        {
            if (preferredId == null) preferred = recommended;
            foreach (var account in accounts)
            {
                var name = new TextBlock { Text = account.DisplayName, TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = account.DisplayName, VerticalAlignment = VerticalAlignment.Center };
                var box = new CheckBox { Content = name, Margin = new Thickness(0), MinHeight = 36, IsChecked = _selection.Includes(account.Id) };
                AutomationProperties.SetName(box, account.DisplayName);
                _checks.Add(account.Id, box);
                box.Click += (_, _) => { _selection.Set(account.Id, box.IsChecked == true); RefreshCount(); };
                ResultRows.Children.Add(box);
            }
            RowsFrame.Visibility = Visibility.Visible;
        }
        Models.ItemsSource = options;
        Models.SelectedItem = preferred;
        Models.ToolTip = _service.Catalog.Fresh
            ? T("Общий список с одного аккаунта. Доступ может отличаться.", "Shared list from one account. Availability may vary.")
            : T("Используется сохранённый список.", "Using the last saved list.");
        RefreshCount();
    }

    private async Task SendAsync(WindowRequest request)
    {
        using var lifetime = _running = new CancellationTokenSource();
        Started = true;
        Selection.Visibility = SaveButton.Visibility = ToggleAll.Visibility = Visibility.Collapsed;
        Explanation.Text = request.Model.Name + "  ·  " + T("Запрос «1»", "Prompt “1”");
        ResultRows.Children.Clear();
        RowsFrame.Visibility = Visibility.Collapsed;
        Busy(true);
        var sent = 0;
        var activity = T("Отправка", "Sending");
        Status.Text = activity + "…";
        var progress = new Progress<WindowStep>(step =>
        {
            if (_running != lifetime) return;
            Status.Text = $"{activity} · {step.Index}/{step.Total} · {step.Name}";
            ProgressBar.IsIndeterminate = false;
            ProgressBar.Maximum = step.Total;
            ProgressBar.Value = step.Index;
            if (step.Result is not { } result) return;
            if (result.Outcome == WindowOutcome.Sent) sent++;
            var line = new DockPanel { MinHeight = 36 };
            var status = new TextBlock { Text = ResultText(result), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            status.SetResourceReference(ForegroundProperty, result.Outcome == WindowOutcome.Sent ? "SuccessBrush" : "WarningBrush");
            DockPanel.SetDock(status, Dock.Right);
            line.Children.Add(status);
            line.Children.Add(new TextBlock { Text = step.Name, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center, ToolTip = step.Name });
            ResultRows.Children.Add(line);
            RowsFrame.Visibility = Visibility.Visible;
        });
        try
        {
            await Task.Run(() => _service.RunAsync(request, progress, lifetime.Token));
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            Status.Text = T($"Отправлено · {sent} из {request.ProfileIds.Count}", $"Sent · {sent} of {request.ProfileIds.Count}");
        }
        catch (OperationCanceledException) { Status.Text = T("Остановлено. Отправленные запросы учитываются в лимитах.", "Stopped. Requests already sent still count toward usage."); }
        catch (Exception) { Status.Text = T("Не удалось завершить операцию.", "Could not finish the operation."); }
        finally { Busy(false); }
    }

    private void Selection_Changed(object sender, SelectionChangedEventArgs e) => RefreshCount();

    private void RefreshCount()
    {
        if (_running != null || Started) return;
        if (_settingsOnly)
        {
            SaveButton.IsEnabled = Models.SelectedItem is Choice;
            Status.Text = T("Список обновляется раз в сутки у одного аккаунта.", "Models are refreshed daily from one account.");
            return;
        }
        var count = _checks.Values.Count(box => box.IsChecked == true);
        Status.Text = SelectedModel == null ? T("Выберите модель.", "Choose a model.")
            : T($"Выбрано аккаунтов · {count} из {_checks.Count}", $"Accounts selected · {count} of {_checks.Count}");
        ToggleAll.Visibility = _checks.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        ToggleAll.Content = count == _checks.Count ? T("Снять все", "Clear all") : T("Выбрать все", "Select all");
        SaveButton.IsEnabled = count > 0 && SelectedModel != null;
    }

    private void ToggleAll_Click(object sender, RoutedEventArgs e)
    {
        var select = _checks.Values.Any(box => box.IsChecked != true);
        foreach (var (id, box) in _checks)
        {
            box.IsChecked = select;
            _selection.Set(id, select);
        }
        RefreshCount();
    }

    private static string ResultText(WindowResult row)
    {
        return row.Outcome switch
        {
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
        if (Models.SelectedItem is not Choice choice || _running != null || Started) return;
        if (!_settingsOnly)
        {
            if (_selection.CreateRequest(_checks.Keys, choice.Model) is { } request) await SendAsync(request);
            return;
        }
        try
        {
            _service.Save(choice.Model);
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

    private void AutoWindowAccount_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item && ContextRow(item) is { IsCodex: true } row)
            SetWindowAutomation(row.Profile.Id, item.IsChecked);
    }

    private void AutoWindowToggle_Click(object sender, RoutedEventArgs e) =>
        SetWindowAutomation(null, AutoWindowToggle.IsChecked == true);

    private void SetWindowAutomation(Guid? id, bool enabled)
    {
        try
        {
            if (id is { } profileId) _windows.Automation.SetIncluded(profileId, enabled);
            else _windows.Automation.SetEnabled(enabled);
            _viewModel.StatusMessage = !_windows.Automation.Enabled
                ? T("Автозапуск выключен в общих настройках.", "Auto-start is off in General settings.")
                : enabled ? T("Автозапуск включён.", "Auto-start enabled.")
                          : T("Аккаунт исключён из автозапуска.", "Account excluded from auto-start.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AutoWindowToggle.IsChecked = _windows.Automation.Enabled;
            _viewModel.StatusMessage = T("Не удалось сохранить настройку автозапуска.", "Could not save auto-start settings.");
        }
    }

    private void RefreshWindowModel()
    {
        var catalog = _windows.Catalog.Current;
        var auto = catalog?.Models.FirstOrDefault(m => m.Id == catalog.RecommendedId);
        SavedWindowModel.Text = _windows.Selected?.Name ?? (T("Авто", "Auto") + (auto == null ? "" : " · " + auto.Name));
        StartWindowsButton.ToolTip = Get("WindowHelp");
    }

    private void WindowModels_Click(object sender, RoutedEventArgs e) => OpenWindowBatch(true);

    private async void StartWindows_Click(object sender, RoutedEventArgs e) => await StartWindowsAsync(null);

    private async void StartOneWindow_Click(object sender, RoutedEventArgs e)
    {
        if (ContextRow(sender) is { IsCodex: true, IsPaused: false } row)
            await StartWindowsAsync(row.Profile.Id);
    }

    private async Task StartWindowsAsync(Guid? only)
    {
        if (_viewModel.IsBusy || _addingAccount || _switchingTargetName != null)
        {
            _viewModel.StatusMessage = T("Дождитесь завершения текущей операции.", "Wait for the current operation to finish.");
            return;
        }
        if (OpenWindowBatch(false, only) && !_quitting)
        {
            try { await _viewModel.ProviderAccounts.ReloadProfilesAsync(false); }
            catch (Exception) { _viewModel.StatusMessage = T("Обновите лимиты вручную.", "Refresh usage to update the cards."); }
        }
    }

    private bool OpenWindowBatch(bool settingsOnly, Guid? only = null)
    {
        if (_windowBatchOpen) return false;
        _windowBatchOpen = true;
        try
        {
            var dialog = new WindowBatchDialog(_windows, settingsOnly, only) { Owner = this };
            dialog.ShowDialog();
            RefreshWindowModel();
            return dialog.Started;
        }
        finally { _windowBatchOpen = false; }
    }
}
