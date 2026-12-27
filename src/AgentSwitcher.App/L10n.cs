using System.Windows;

namespace AgentSwitcher.App;

public static class L10n
{
    public static bool IsEnglish { get; private set; }

    private static readonly IReadOnlyDictionary<string, (string Ru, string En)> Strings =
        new Dictionary<string, (string, string)>
        {
            ["StartWindows"] = ("Запустить 5 ч", "Start 5h windows"),
            ["StartOneWindow"] = ("Запустить окно на 5 ч", "Start 5h window"),
            ["AutoWindowAccount"] = ("Кулдаун 5 ч после сброса", "5h cooldown after reset"),
            ["AutoWindowGlobal"] = ("Запускать 5-часовой кулдаун после сброса", "Start the 5h cooldown after a reset"),
            ["AutoWindowHint"] = ("После планового или подарочного сброса приложение отправит «1» выбранной модели Codex, чтобы запустить отсчёт до следующего сброса. Запрос расходует часть лимита. Исключить аккаунт можно в меню ⋮.",
                "After a scheduled or free reset, the app sends “1” to the selected Codex model to start the countdown to the next reset. This uses quota. Use ⋮ to exclude an account."),
            ["WindowSettings"] = ("Запуск 5-часовых окон", "Start 5-hour windows"),
            ["WindowHelp"] = ("Выберите модель и аккаунты. Каждый отмеченный аккаунт отправит «1» во временный чат Codex. Запрос расходует лимиты. Активный аккаунт не изменится.", "Choose a model and accounts. Each selected account sends “1” in a temporary Codex chat. This uses quota and keeps your current account active."),
            ["WindowDefault"] = ("Модель по умолчанию для «Запустить 5 ч». Перед отправкой можно выбрать другую модель и снять галочки с аккаунтов.", "Default model for Start 5h windows. You can change it and uncheck accounts before sending."),
            ["WindowModels"] = ("Выбрать модель", "Choose model"),
            ["LocalSession"] = ("Локальная сессия обнаружена", "Local session detected"),
            ["LastUsed"] = ("Последнее: ", "Last used: "),
            ["QuotaData"] = ("Данные лимитов", "Usage data"),
            ["Switch"] = ("Переключить", "Switch"),
            ["RefreshUsage"] = ("Обновить лимиты", "Refresh usage"),
            ["Rename"] = ("Изменить аккаунт", "Edit account"),
            ["ManualUsage"] = ("Изменить лимит вручную", "Edit usage manually"),
            ["TogglePause"] = ("Приостановить / возобновить", "Pause / resume"),
            ["MoreActions"] = ("Дополнительные действия", "More actions"),
            ["TestConnection"] = ("Проверить подключение", "Test connection"),
            ["Edit"] = ("Редактировать", "Edit"),
            ["Delete"] = ("Удалить", "Delete"),
            ["NoAccounts"] = ("Сохранённых аккаунтов пока нет", "No saved accounts yet"),
            ["NoAccountsHelp"] = ("Добавьте текущую сессию или войдите в новый аккаунт.", "Save the current session or sign in to another account."),
            ["NoAccountsProvider"] = ("Сохранённых аккаунтов {0} пока нет", "No {0} accounts saved yet"),
            ["NoAccountsHelpProvider"] = ("Войдите в аккаунт {0} и сохраните сессию, чтобы переключаться на неё позже.", "Sign in to {0} account and save the session to switch back to it later."),
            ["SessionPreSaveNotice"] = ("Текущая сессия будет сохранена перед началом входа в новый аккаунт.", "Your current session will be saved before the new sign-in flow starts."),
            ["AddAccount"] = ("Добавить аккаунт", "Add account"),
            ["SaveCurrentSession"] = ("Сохранить текущую сессию", "Save current session"),
            ["UnsavedLiveSessionTitle"] = ("Текущая сессия ещё не сохранена", "Current session is not saved yet"),
            ["UnsavedLiveSessionHelp"] = ("Сохраните текущую авторизованную сессию, чтобы иметь возможность восстановить её позже.", "Save the currently signed-in session so you can restore it later."),
            ["SessionChangedTryAgain"] = ("Текущая сессия изменилась. Попробуйте снова.", "The current session changed. Please try again."),
            ["SessionAlreadySaved"] = ("Текущая сессия уже сохранена.", "The current session is already saved."),
            ["LiveMismatchTitle"] = ("Обнаружена сторонняя сессия на ПК", "External session detected on PC"),
            ["LiveMismatchHelp"] = ("В приложении активен другой профиль, но в системе авторизован этот аккаунт.", "Agent Switcher has another profile active, but this account is signed in on this PC."),
            ["ImportLiveSession"] = ("📥 Импортировать профиль", "📥 Import profile"),
            ["ImportLiveSessionShort"] = ("Импортировать", "Import"),
            ["LiveSessionMismatchStatus"] = ("Сессия отличается", "Session mismatch"),
            ["LiveSessionLimits"] = ("Актуальные лимиты сессии:", "Live session limits:"),
            ["Dismiss"] = ("Скрыть", "Dismiss"),
            ["ConfigureStorage"] = ("Настроить хранение auth.json", "Configure auth.json storage"),
            ["RecoveryHelp"] = ("Импорт сохраняет исходные файлы. Резервные копии auth.json надёжно зашифрованы.", "Import keeps the source files. Backups are securely encrypted."),
            ["AboutTitle"] = ("О программе", "About"),
            ["AboutSubtitle"] = ("Менеджер профилей, квот и API-шлюзов для AI-агентов", "Profile, quota, and API gateway manager for AI agents"),
            ["AboutFeature1"] = ("Поддержка OpenAI Codex, Anthropic Claude, Google Antigravity IDE и кастомных API-шлюзов", "Support for OpenAI Codex, Anthropic Claude, Google Antigravity IDE, and custom API gateways"),
            ["AboutFeature2"] = ("Фоновый мониторинг лимитов, динамика расхода токенов и история замеров", "Background quota monitoring, token consumption dynamics, and historical analytics"),
            ["AboutFeature3"] = ("Умное авто-переключение (Auto-Failover) при исчерпании квоты или ошибке 429", "Smart Auto-Failover when quotas run out or 429 Rate Limits are hit"),
            ["AboutFeature4"] = ("Оповещения и периодические отчёты о статусе в Telegram и Discord", "Instant notifications and periodic status reports in Telegram & Discord"),
            ["AboutFeature5"] = ("Безопасность: сессии надёжно зашифрованы, токены не хранятся в открытом виде", "Security: sessions are securely encrypted, zero plaintext tokens in logs"),
            ["AboutDpapi"] = ("Сессии и ключи надёжно зашифрованы", "Sessions and keys are securely encrypted"),
            ["AboutNoTokens"] = ("Токены не сохраняются в SQLite и журналах", "Tokens are never stored in SQLite or logs"),
            ["AboutRollback"] = ("Переключение защищено backup и rollback", "Switching is protected by backup and rollback"),
            ["CheckForUpdates"] = ("Проверить обновления", "Check for updates"),
            ["UpdateToVersion"] = ("Обновить до {0}", "Update to {0}"),
            ["UpdateNotice"] = ("Доступна версия {0}. Нажмите «Обновить» внизу боковой панели Agent Switcher.", "Version {0} is available. Choose Update at the bottom of the Agent Switcher sidebar."),
            ["Close"] = ("Закрыть", "Close"),
            ["WizardTitle"] = ("Добавление аккаунта", "Add account"),
            ["WizardSave"] = ("Сохранение", "Save current"),
            ["WizardSignIn"] = ("Вход в Codex", "Codex sign-in"),
            ["WizardAuthorize"] = ("Авторизация", "Authorize"),
            ["WizardName"] = ("Название", "Name"),
            ["WizardPrepare"] = ("Подготовьте новый вход", "Prepare a new sign-in"),
            ["WizardPrepareHelp"] = ("Текущая известная сессия будет сохранена и зашифрована. Затем откроется стандартный вход Codex.", "The current known session will be encrypted and saved, then the standard Codex sign-in will open."),
            ["AccountName"] = ("Название аккаунта", "Account name"),
            ["NewAccountName"] = ("Название нового аккаунта", "New account name"),
            ["Email"] = ("Email / почта", "Email"),
            ["SignInRequired"] = ("Требуется вход в аккаунт", "Sign-in required"),
            ["SignInRequiredHelp"] = ("Войдите в аккаунт для получения актуальных лимитов", "Sign in to retrieve current limits"),
            ["Note"] = ("Заметка", "Note"),
            ["Cancel"] = ("Отмена", "Cancel"),
            ["OpenCodexSignIn"] = ("Открыть вход Codex", "Open Codex sign-in"),
            ["ManualTitle"] = ("Ручной лимит", "Manual usage"),
            ["ManualHelp"] = ("Добавьте фактическое окно, если автоматическое обновление недоступно. Отсутствующие окна приложение не придумывает.", "Add an actual usage window when automatic refresh is unavailable. The app does not invent missing limits."),
            ["WindowHours"] = ("Длительность окна, часов", "Window duration, hours"),
            ["RemainingPercent"] = ("Осталось, %", "Remaining, %"),
            ["ResetDate"] = ("Сброс (дата и время)", "Reset date and time"),
            ["DurationHint"] = ("Подпись определяется по длительности", "The label is inferred from the duration"),
            ["Save"] = ("Сохранить", "Save"),
            ["UnsavedTitle"] = ("Текущая сессия не сохранена", "Current session is not saved"),
            ["UnsavedHelp"] = ("Мы обнаружили активный вход Codex, которого ещё нет в списке. Сохраните его, чтобы не потерять доступ.", "We found an active Codex sign-in that is not saved yet. Save it to avoid losing access."),
            ["DpapiHelp"] = ("Сессия будет надёжно зашифрована. Токены не отображаются и не записываются в базу.", "The session will be securely encrypted. Tokens are never shown or written to the database."),
            ["SaveContinue"] = ("Сохранить и продолжить", "Save and continue"),
            ["SignInClaude"] = ("Войти", "Sign in"),
            ["RepairSession"] = ("Войти заново", "Sign in again"),
            ["RepairSessionFromPc"] = ("Синхронизировать с сессией ПК", "Sync from local PC session"),
            ["Analytics"] = ("Графика и аналитика", "Analytics & Charts"),
            ["AnalyticsTitle"] = ("Аналитика использования лимитов", "Quota usage analytics"),
            ["AnalyticsSubtitle"] = ("Динамика изменения лимитов по времени на основе фонового мониторинга", "Time-series quota dynamics from background monitoring"),
            ["TimeRange"] = ("Интервал", "Time range"),
            ["FilterProvider"] = ("Провайдер", "Provider"),
            ["FilterAccount"] = ("Аккаунт", "Account"),
            ["FilterWindow"] = ("Окно", "Window"),
            ["AllItems"] = ("Все", "All"),
            ["KpiAvgRemaining"] = ("Средний остаток", "Average remaining"),
            ["KpiMinRemaining"] = ("Минимальный остаток", "Minimum remaining"),
            ["KpiConsumptionRate"] = ("Расход за период", "Period consumption"),
            ["KpiSnapshots"] = ("Всего замеров", "Total snapshots"),
            ["NoChartData"] = ("Нет данных за выбранный период. Запустите мониторинг или обновите данные.", "No data for the selected period. Run monitoring or refresh usage."),
            ["Range24h"] = ("24 часа", "24 hours"),
            ["Range7d"] = ("7 дней", "7 days"),
            ["Range30d"] = ("30 дней", "30 days"),
            ["RangeAll"] = ("Вся история", "All time"),
            ["SafeSwitchingTitle"] = ("Безопасное переключение", "Safe switching"),
            ["SafeSwitchingHelp"] = ("Перед заменой приложение создаст защищённую резервную копию текущей сессии. При ошибке исходный файл будет восстановлен.", "A protected backup of the current session is created before replacement. The original file is restored if anything fails."),
            ["Continue"] = ("Продолжить", "Continue"),
            ["AlreadyRunningTitle"] = ("Agent Switcher уже запущен", "Agent Switcher is already running"),
            ["AlreadyRunningHelp"] = ("Открываю существующее окно приложения. Второй экземпляр запущен не будет.", "The existing application window has been opened. A second instance will not be started."),
            ["GotIt"] = ("Понятно", "Got it")
            ,["AddGateway"] = ("＋  Добавить шлюз", "＋  Add gateway")
            ,["ApplyApi"] = ("Применить", "Apply")
            ,["ApplyToButton"] = ("Применить к...", "Apply to...")
            ,["ApplySelectedConfig"] = ("Применить к выбранным", "Apply selected configuration")
            ,["ApplyApiTitle"] = ("Применение API-шлюза", "Apply API Gateway")
            ,["SelectTargetTools"] = ("Выберите целевые клиенты:", "Select target tools:")
            ,["AppliedToPrefix"] = ("Активно:", "Active:")
            ,["CustomBalanceUrlLabel"] = ("Endpoint проверки баланса и расхода (опционально)", "Balance & usage endpoint (optional)")
            ,["CustomBalanceUrlHelp"] = ("Оставьте пустым для автоопределения или укажите кастомный HTTPS-адрес проверки баланса.", "Leave blank for auto-discovery or provide a custom HTTPS balance endpoint.")
            ,["ApiKeysProtected"] = ("ключи надёжно зашифрованы", "keys securely encrypted")
            ,["RefreshApiBalance"] = ("Обновить баланс и токены", "Refresh balance and tokens")
            ,["ApiName"] = ("Название", "Name")
            ,["ApiNameOptional"] = ("Название (необязательно)", "Name (optional)")
            ,["ApiEssentials"] = ("Подключение", "Connection")
            ,["ApiAdvancedSettings"] = ("Дополнительные настройки", "Advanced settings")
            ,["ApiUrlHelp"] = ("Полный HTTPS-адрес API. Для Codex нужен endpoint Responses API.", "Full HTTPS API URL. Codex requires a Responses API endpoint.")
            ,["ApiKey"] = ("API-ключ", "API key")
            ,["ApiKeyVisible"] = ("API-ключ, открытый текст", "API key, visible text")
            ,["DpapiKeyHelp"] = ("Ключ виден в форме, но хранится зашифрованным · при редактировании оставьте пустым, чтобы сохранить текущий", "The key is visible here but stored encrypted · when editing, leave it blank to keep the current key")
            ,["UsageKey"] = ("Ключ статистики (необязательно)", "Usage key (optional)")
            ,["UsageKeyAutomation"] = ("Admin API-ключ для статистики", "Admin API key for usage")
            ,["UsageKeyHelp"] = ("Для официальных API: OpenAI Admin key или Anthropic Admin key. Хранится в зашифрованном виде; оставьте пустым, чтобы использовать текущий ключ.", "For official APIs: an OpenAI Admin key or Anthropic Admin key. Stored securely encrypted; leave blank to use the inference key.")
            ,["TokenLimit"] = ("Месячный лимит токенов", "Monthly token limit")
            ,["Token50Help"] = ("Ориентир: 10 000 000 смешанных токенов; фактическая цена зависит от модели", "Estimate: 10,000,000 mixed tokens; actual cost depends on the model")
            ,["Unlimited"] = ("Без ограничения", "Unlimited")
            ,["TokenLimitHelp"] = ("Базовый пресет $50 = 10 000 000 токенов. Это ориентир: цены input/output и моделей различаются. ∞ отключает блокировку.", "The $50 preset is 10,000,000 tokens. This is an estimate because input/output and model prices differ. ∞ disables blocking.")
            ,["AuthScheme"] = ("Схема авторизации", "Authentication scheme"),
            ["ConnectTo"] = ("Подключить к", "Connect to"),
            ["ConnectCodex"] = ("Подключить к Codex", "Connect to Codex"),
            ["ConnectClaude"] = ("Подключить к Claude", "Connect to Claude"),
            ["ConnectAntigravity"] = ("Подключить к Antigravity IDE", "Connect to Antigravity IDE"),
            ["TrayAntigravity"] = ("Показывать Antigravity IDE", "Show Antigravity IDE"),
            ["SignInAntigravity"] = ("Войти в Antigravity IDE", "Sign in to Antigravity IDE"),
            ["ResetExample"] = ("Например: 20.08.2026 09:00", "For example: 08/20/2026 09:00"),
            ["SortAccounts"] = ("Сортировка аккаунтов", "Account sorting"),
            ["AppLanguageAutomation"] = ("Язык интерфейса", "Interface language"),
            ["DarkThemeAutomation"] = ("Тёмная тема", "Dark theme"),
            ["LightThemeAutomation"] = ("Светлая тема", "Light theme"),
            ["WindowHoursAutomation"] = ("Длительность окна в часах", "Usage window duration in hours"),
            ["RemainingPercentAutomation"] = ("Остаток лимита в процентах", "Remaining usage percentage"),
            ["AutoRefreshTitle"] = ("Автоматическое фоновое обновление", "Automatic Background Refresh"),
            ["AutoRefreshHelp"] = ("Фоновый опрос серверов для актуализации оставшихся лимитов, квот и отправки оповещений.", "Background polling to keep quota limits, remaining tokens, and notifications up to date."),
            ["EnableAutoRefresh"] = ("Включить автообновление лимитов", "Enable automatic usage refresh"),
            ["AutoRefreshInterval"] = ("Интервал обновления", "Refresh interval"),
            ["Interval1m"] = ("1 минута", "1 minute"),
            ["Interval2m"] = ("2 минуты", "2 minutes"),
            ["Interval5m"] = ("5 минут (по умолчанию)", "5 minutes (default)"),
            ["Interval10m"] = ("10 минут", "10 minutes"),
            ["Interval15m"] = ("15 минут", "15 minutes"),
            ["Interval30m"] = ("30 минут", "30 minutes"),
            ["Interval60m"] = ("1 час (60 минут)", "1 hour (60 minutes)"),
            ["AutoFailoverTitle"] = ("Автоматическое переключение (Auto-Failover)", "Automatic Failover (Auto-Failover)"),
            ["AutoFailoverHelp"] = ("Когда активный аккаунт исчерпывает 5-часовую блокирующую квоту (0%) или получает ошибку 429, приложение автоматически переключает сессию на следующий доступный аккаунт после 10-секундного таймера отмены.", "When the active account reaches 0% 5-hour blocking quota or receives a 429 Rate Limit, the app automatically switches to the next available account after a 10-second grace countdown."),
            ["SwitchNow"] = ("Переключить сейчас", "Switch now"),
            ["AutoFailoverPolicy"] = ("Политика выбора", "Selection Policy"),
            ["PolicyHighestQuota"] = ("Наибольший остаток квоты (Smart)", "Highest Remaining Quota (Smart)"),
            ["PolicyRoundRobin"] = ("По кругу (Round-Robin)", "Round-Robin"),
            ["PolicyPriorityOrder"] = ("По списку приоритета", "Priority Order"),
            ["AutoFailoverThreshold"] = ("Порог предупреждения о низком лимите", "Low quota warning threshold"),
            ["AutoFailoverCodex"] = ("OpenAI Codex", "OpenAI Codex"),
            ["AutoFailoverClaude"] = ("Anthropic Claude", "Anthropic Claude"),
            ["AutoFailoverAntigravity"] = ("Google Antigravity IDE", "Google Antigravity IDE"),
            ["AutoFailoverAgents"] = ("Включить для агентов:", "Enable for agents:"),
            ["PolicySmartTitle"] = ("⚡ Наибольший остаток квоты (Smart)", "⚡ Highest Remaining Quota (Smart)"),
            ["PolicySmartDesc"] = ("Автоматически выбирает аккаунт с максимальным процентом оставшейся квоты.", "Automatically picks the account with the highest percentage of remaining quota."),
            ["PolicyRoundRobinTitle"] = ("🔄 По очереди (Round-Robin)", "🔄 Round-Robin (Balanced)"),
            ["PolicyRoundRobinDesc"] = ("Поочередно переключает между доступными аккаунтами для равномерного распределения нагрузки.", "Sequentially switches between available accounts to distribute workload evenly."),
            ["PolicyPriorityTitle"] = ("📋 По списку приоритета (Priority)", "📋 Priority Order (List Order)"),
            ["PolicyPriorityDesc"] = ("Берет первый доступный аккаунт сверху вниз по списку сохранённых аккаунтов.", "Selects the first available account from top to bottom of your profile list."),
            ["Threshold0"] = ("0% (только при 429)", "0% (only on 429 Rate Limit)"),
            ["Threshold5"] = ("5% (предупреждение)", "5% (warning)"),
            ["Threshold10"] = ("10% (предупреждение)", "10% (warning)"),
            ["Threshold15"] = ("15% (предупреждение)", "15% (warning)"),
            ["Threshold20"] = ("20% (предупреждение)", "20% (warning)"),
            ["Threshold30"] = ("30% (предупреждение)", "30% (warning)"),
            ["ContinueConversationTitle"] = ("Возобновление диалогов (Continuation)", "Conversation Continuation"),
            ["ExperimentalBadgeText"] = ("Экспериментально", "Experimental"),
            ["ContinueConversationHelp"] = ("После автоматического переключения аккаунта возобновляет активный диалог с текущим контекстом и промптом.", "After automatic account failover, continues the active conversation with previous context and continuation prompt."),
            ["EnableContinueConversationText"] = ("Включить возобновление диалогов после Auto-Failover", "Enable conversation continuation after Auto-Failover"),
            ["ContinueConversationProvidersText"] = ("Включить для инструментов:", "Enable for tools:"),
            ["StatusInterval"] = ("Периодический статус", "Status report interval"),
            ["ExportPackage"] = ("Экспорт аккаунтов", "Export accounts"),
            ["ImportPackage"] = ("Импорт из файла", "Import from file"),
            ["DataAndBackup"] = ("Данные и синхронизация", "Data & Synchronization"),
            ["DataAndBackupHelp"] = ("Зашифрованный перенос профилей, ключей и сессий между компьютерами (AES-256-GCM).", "Encrypted transfer of profiles, keys, and sessions between computers (AES-256-GCM)."),
            ["TechnicalDetails"] = ("Технические подробности", "Technical details"),
            ["Ok"] = ("ОК", "OK"),
            ["Yes"] = ("Да", "Yes"),
            ["No"] = ("Нет", "No"),
            ["Error"] = ("Ошибка", "Error"),
            ["Warning"] = ("Предупреждение", "Warning"),
            ["Information"] = ("Информация", "Information"),
            ["Confirmation"] = ("Подтверждение", "Confirmation"),
            ["KpiLowestQuotaNow"] = ("Мин. остаток сейчас", "Lowest quota now"),
            ["KpiNextReset"] = ("След. сброс", "Next reset"),
            ["KpiActiveBurn"] = ("Расход при работе", "Active burn rate"),
            ["KpiActiveWorkRemaining"] = ("Осталось работы", "Active work remaining"),
            ["RecentPace"] = ("Текущий темп", "Recent pace"),
            ["TypicalBurn"] = ("Типичный расход", "Typical burn"),
            ["ForecastConfidence"] = ("Достоверность", "Confidence"),
            ["NotEnoughActivityData"] = ("Недостаточно данных об активности", "Not enough activity data"),
            ["QuietHoursTitle"] = ("Тихие часы", "Quiet Hours"),
            ["QuietHoursHelp"] = ("Подавление некритичных оповещений в ночное время. Время указывается в локальном часовом поясе.", "Suppress non-critical notifications during night hours. Uses local user time."),
            ["EnableQuietHours"] = ("Включить тихие часы", "Enable quiet hours"),
            ["QuietHoursStart"] = ("Начало тихих часов", "Quiet hours start"),
            ["QuietHoursEnd"] = ("Окончание тихих часов", "Quiet hours end"),
            ["QuietHoursAllowCritical"] = ("Разрешать критические уведомления в тихие часы", "Allow critical notifications during quiet hours"),
            ["QuietHoursAllowCriticalHelp"] = ("Критические события (требуется вход, квота 0%) будут доставлены даже в тихие часы.", "Critical conditions (sign-in required, 0% quota) will be delivered even during quiet hours."),
            ["QuietHoursCrossMidnightHint"] = ("Поддерживаются интервалы через полночь (например, 23:00 → 08:00).", "Supports intervals crossing midnight (e.g. 23:00 → 08:00)."),
            ["CategoryUsage"] = ("Использование и лимиты", "Usage"),
            ["CategoryAuth"] = ("Авторизация", "Authentication"),
            ["CategoryAccounts"] = ("Аккаунты и переключения", "Accounts"),
            ["CategorySystem"] = ("Система", "System"),
            ["ChannelHealthReady"] = ("Готово к отправке", "Ready"),
            ["ChannelHealthNotConfigured"] = ("Не настроено", "Not configured"),
            ["ChannelHealthVerificationFailed"] = ("Ошибка проверки", "Verification failed"),
            ["ChannelHealthLastFailed"] = ("Ошибка последней отправки", "Last delivery failed"),
            ["ExportAccount"] = ("Экспорт аккаунта...", "Export account..."),
            ["ExportScopeAll"] = ("Все аккаунты", "All accounts"),
            ["ExportScopeSelected"] = ("Выбранные аккаунты", "Selected accounts"),
            ["IncludeApiConnections"] = ("Включить API-шлюзы", "Include API connections"),
            ["IncludeApiConnectionsHelp"] = ("Включить настройки и защищенные ключи API-шлюзов в пакет", "Include API gateway settings and encrypted credentials in the package"),
            ["ImportPreviewTitle"] = ("Предпросмотр импорта пакета", "Package Import Preview"),
            ["ImportPreviewHelp"] = ("Проверьте найденные в пакете профили и выберите нужные для добавления в приложение.", "Inspect the profiles found in the package and select which ones to import."),
            ["PackageFormat"] = ("Формат пакета", "Package format"),
            ["ExportedDate"] = ("Дата экспорта", "Exported date"),
            ["NewAccountBadge"] = ("Новый аккаунт", "New account"),
            ["ExistingAccountBadge"] = ("Существующий (обновится)", "Existing (will update)"),
            ["ConflictAccountBadge"] = ("Конфликт / Неоднозначность", "Conflict / Ambiguous"),
            ["SelectAll"] = ("Выбрать все", "Select all"),
            ["DeselectAll"] = ("Снять выбор", "Deselect all"),
            ["ImportSelected"] = ("Импортировать выбранное", "Import selected"),
            ["AutoFailoverTrayIndicator"] = ("⚡ Автопереключение: Вкл", "⚡ Auto-Failover: On"),
            ["SwitchingTo"] = ("⏳ Переключение на {0}...", "⏳ Switching to {0}..."),
            ["AddAccountCodex"] = ("Codex", "Codex"),
            ["AddAccountClaude"] = ("Claude", "Claude"),
            ["AddAccountAntigravity"] = ("Antigravity IDE", "Antigravity IDE"),

            // Sidebar Navigation Labels
            ["NavCodex"] = ("Codex", "Codex"),
            ["NavClaude"] = ("Claude", "Claude"),
            ["NavAntigravity"] = ("Antigravity IDE", "Antigravity IDE"),

            // Settings Group Headers
            ["SettingsGeneral"] = ("Общие", "General"),
            ["SettingsAutomation"] = ("Автоматизация", "Automation"),
            ["SettingsNotifications"] = ("Уведомления", "Notifications"),
            ["SettingsData"] = ("Данные и восстановление", "Data & Recovery"),
            ["SettingsHistory"] = ("История", "History"),
            ["SettingsAdvanced"] = ("Дополнительно", "Advanced"),

            // Analytics
            ["FullLimit"] = ("Полный лимит", "Full limit"),
            ["FullLimitUsed"] = ("Полный лимит", "Full limit used"),
            ["Quota5hUsed"] = ("5ч лимит", "5h used"),
            ["FullLimitActiveWork"] = ("Активная работа (полный)", "Full-limit active work"),
            ["Quota5hActiveWork"] = ("Активная работа (5ч)", "5h active work"),
            ["ChartModeFull"] = ("Полный лимит", "Full limit"),
            ["ChartMode5h"] = ("5ч лимит", "5h limit"),
            ["ChartModeAll"] = ("Все окна", "All windows"),

            // Statistics Page
            ["Statistics"] = ("Статистика", "Statistics"),
            ["StatisticsTitle"] = ("Статистика использования", "Account & usage statistics"),
            ["StatisticsSubtitle"] = ("Сводка активности, время работы, переключения и эффективность расхода квот", "Activity summary, active work time, switches, and quota efficiency"),
            ["ActiveWorkTime"] = ("Активное время работы", "Active work time"),
            ["ActiveWorkTimeTooltip"] = ("Оценивается по интервалам, где зафиксирован фактический расход квот.", "Estimated from intervals where quota consumption indicates active use."),
            ["ShareOfActiveWork"] = ("Доля активной работы", "Share of active work"),
            ["ManualSwitches"] = ("Ручные смены", "Manual switches"),
            ["AutoFailoverSwitches"] = ("Смены Auto-Failover", "Auto-Failover switches"),
            ["UsageEfficiency"] = ("Эффективность расхода", "Quota efficiency"),
            ["MostUsedAccount"] = ("Наиболее используемый", "Most-used account"),
            ["TotalActiveWork"] = ("Общее время работы", "Total active work"),
            ["AccountsUsed"] = ("Использовано аккаунтов", "Accounts used"),
            ["FullLimitConsumed"] = ("Расход полного лимита", "Full limit consumed"),
            ["Quota5hConsumed"] = ("Расход 5ч лимита", "5h limit consumed"),
            ["LastUsedHeader"] = ("Последнее использование", "Last used"),
            ["NoStatisticsTitle"] = ("Статистика пока пуста", "No statistics available yet"),
            ["NoStatisticsSubtitle"] = ("Используйте аккаунты для накопления статистики активной работы и переключений.", "Use your accounts to accumulate active working time and switch statistics.")
        };

    public static string T(string ru, string en) => IsEnglish ? en : ru;

    public static string FriendlyError(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return T("Произошла неизвестная ошибка.", "An unknown error occurred.");
        if (raw.Contains("The data is invalid", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("CryptographicException", StringComparison.OrdinalIgnoreCase))
        {
            return T(
                "Данные сессии повреждены или были сохранены в другой учетной записи Windows. Нажмите «Починить сессию» или войдите заново.",
                "Session data is invalid or was encrypted under a different Windows user context. Click 'Repair session' or sign in again.");
        }
        if (raw.Contains("The system cannot find the file specified", StringComparison.OrdinalIgnoreCase))
        {
            return T("Указанный исполняемый файл или путь не найден.", "The specified executable file or path was not found.");
        }
        if (raw.Contains("Access is denied", StringComparison.OrdinalIgnoreCase))
        {
            return T("Отказано в доступе к файлу или процессу.", "Access is denied to the file or process.");
        }
        return SwitchMessage(raw);
    }

    public static string Get(string key)
    {
        if (Strings.TryGetValue(key, out var tuple))
            return IsEnglish ? tuple.En : tuple.Ru;
        return key;
    }

    public static string Format(string key, params object[] args)
    {
        var template = Get(key);
        return string.Format(template, args);
    }

    public static string ApiMessage(string message)
    {
        if (!IsEnglish || string.IsNullOrWhiteSpace(message)) return message;
        return message
            .Replace("Провайдер не отдаёт баланс/токены по inference-ключу.", "Provider does not expose balance/token usage to the inference key.")
            .Replace("Провайдер не отдаёт баланс/токены по стандартным endpoint-адресам.", "Provider does not expose balance or token usage through standard endpoints.")
            .Replace("Пользовательский endpoint баланса недоступен", "The custom balance endpoint is unavailable")
            .Replace("Пользовательский endpoint: остаток и расход обновлены.", "Custom endpoint: balance and usage updated.")
            .Replace("Пользовательский endpoint вернул неподдерживаемый формат данных.", "The custom endpoint returned an unsupported data format.")
            .Replace("Codex: Неверный API-ключ", "Codex: Invalid API key")
            .Replace("Codex: Ошибка проверки", "Codex: Validation failed")
            .Replace("Codex: Шлюз недоступен", "Codex: Gateway unreachable")
            .Replace("Claude: Ошибка шлюза", "Claude: Gateway error")
            .Replace("Claude: Шлюз недоступен", "Claude: Gateway unreachable")
            .Replace("Баланс:", "Balance:")
            .Replace("Конфигурация Codex успешно обновлена.", "Codex configuration was updated successfully.")
            .Replace("Конфигурация Claude успешно обновлена.", "Claude configuration was updated successfully.")
            .Replace("Ошибка применения Codex:", "Could not apply the Codex configuration:")
            .Replace("Ошибка применения Claude:", "Could not apply the Claude configuration:")
            .Replace("Endpoint проверки ключа вернул HTTP", "The key-check endpoint returned HTTP")
            .Replace("Шлюз: доступный остаток и usage обновлены.", "Gateway balance and usage updated.")
            .Replace("OpenAI: usage за текущий месяц обновлён.", "OpenAI usage for the current month updated.")
            .Replace("Anthropic: usage за текущий месяц обновлён.", "Anthropic usage for the current month updated.")
            .Replace("Добавьте отдельный OpenAI Admin key в поле статистики.", "Add a separate OpenAI Admin key in the usage field.")
            .Replace("Добавьте отдельный Anthropic Admin key в поле статистики.", "Add a separate Anthropic Admin key in the usage field.")
            .Replace("Admin API не вернул статистику.", "The Admin API did not return usage data.")
            .Replace("usage недоступен", "usage is unavailable")
            .Replace("Claude: endpoint доступен; ключ будет проверен первым запросом Claude.", "Claude: endpoint is reachable; the key will be verified by Claude's first request.")
            .Replace("подключение и ключ проверены.", "connection and key verified.")
            .Replace("Введите API-ключ.", "Enter an API key.")
            .Replace("API-подключение не найдено.", "API connection was not found.")
            .Replace("Введите название подключения.", "Enter a connection name.")
            .Replace("Base URL должен быть абсолютным HTTPS-адресом.", "Base URL must be an absolute HTTPS URL.")
            .Replace("Выберите Codex и/или Claude.", "Select Codex and/or Claude.")
            .Replace("Не выбрано приложение для подключения.", "No target app was selected.")
            .Replace("Сначала переключите активное API-подключение.", "Switch away from the active API connection first.")
            .Replace("Месячный лимит", "Monthly limit")
            .Replace("токенов исчерпан. Увеличьте лимит или выберите ∞.", "tokens has been reached. Increase the limit or select ∞.");
    }

    // Usage status messages come from the provider services in one language (Codex/Antigravity in
    // Russian, Claude in English) and are stored with the snapshot. Translate them for display in
    // either direction; the last element marks a prefix followed by variable text.
    private static readonly (string Ru, string En, bool Prefix)[] UsageMessages =
    [
        ("Требуется повторный вход.", "Sign-in required.", false),
        ("Сервис лимитов временно отклонил запрос (HTTP 403).", "The usage service temporarily rejected the request (HTTP 403).", false),
        ("Сервис лимитов вернул HTTP ", "The usage service returned HTTP ", true),
        ("Формат ответа лимитов не распознан.", "The usage response format was not recognised.", false),
        ("Лимиты обновлены.", "Usage updated.", false),
        ("Обновление лимитов превысило время ожидания.", "The usage request timed out.", false),
        ("Не удалось обновить лимиты Antigravity: ", "Could not refresh Antigravity IDE usage: ", true),
        ("Не удалось обновить лимиты: ", "Could not refresh usage: ", true),
        ("Токен не добавлен.", "No token saved.", false),
        ("Токен доступа устарел — Codex обновит его при переключении на этот аккаунт. Показаны сохранённые данные.",
            "The access token has expired — Codex renews it when you switch to this account. Showing saved data.", false),
        ("Откройте Antigravity IDE, чтобы обновить лимиты.", "Open Antigravity IDE to refresh usage.", false),
        ("В Antigravity IDE открыт другой аккаунт. Переключитесь на этот аккаунт и откройте IDE, чтобы обновить его лимиты.",
            "Another account is open in Antigravity IDE. Switch to this account and open the IDE to refresh its usage.", false),
        ("Лимиты моделей Antigravity обновлены.", "Antigravity IDE model usage updated.", false),
        ("Обновление лимитов Antigravity превысило время ожидания.", "The Antigravity IDE usage request timed out.", false),
        ("Данные получены из Antigravity IDE", "Data received from Antigravity IDE", false),
        ("Требуется повторный вход в Claude.", "Claude login required.", false),
        ("Учётные данные Claude Code не найдены.", "Claude Code credentials are not present.", false),
        ("OAuth-токен Claude не найден.", "Claude OAuth token is not present.", false),
        ("Лимиты Claude недоступны: нет активной подписки или OAuth отключён организацией (HTTP 403).",
            "Claude usage unavailable: no active subscription or OAuth disabled by the organization (HTTP 403).", false),
        ("Слишком много запросов к лимитам Claude (HTTP 429).", "Claude usage request was rate limited (HTTP 429).", false),
        ("Лимиты Claude недоступны (HTTP ", "Claude usage unavailable (HTTP ", true),
        ("Ответ Claude не содержит поддерживаемых лимитов.", "Claude usage response contains no supported windows.", false),
        ("Лимиты Claude обновлены.", "Claude usage updated.", false),
        ("Запрос лимитов Claude превысил время ожидания.", "Claude usage request timed out.", false),
        ("Лимиты Claude временно недоступны.", "Claude usage is temporarily unavailable.", false),
    ];

    // Account-switching services report in English; shown as-is in English, translated for Russian.
    private static readonly (string En, string Ru, bool Prefix)[] SwitchMessages =
    [
        ("Save the current unknown session before switching.", "Сначала сохраните текущую несохранённую сессию, затем переключайтесь.", false),
        ("Codex is running. Close it or allow the app to close it.", "Codex запущен. Закройте его или разрешите приложению закрыть его.", false),
        ("Current session is not saved yet.", "Текущая сессия ещё не сохранена.", false),
        ("Current Claude session is not saved yet.", "Текущая сессия Claude ещё не сохранена.", false),
        ("Current Antigravity session is not saved yet.", "Текущая сессия Antigravity IDE ещё не сохранена.", false),
        ("Another switch operation is already in progress.", "Уже выполняется другое переключение.", false),
        ("Another Claude switch is already in progress.", "Уже выполняется переключение Claude.", false),
        ("Another Antigravity switch is already in progress.", "Уже выполняется переключение Antigravity IDE.", false),
        ("Claude session switched.", "Сессия Claude переключена.", false),
        ("Antigravity session switched.", "Сессия Antigravity IDE переключена.", false),
        ("Activated account ", "Активирован аккаунт ", true),
        ("Failed to switch account: ", "Не удалось переключить аккаунт: ", true),
        ("Failed to switch Claude. Original session restored: ", "Не удалось переключить Claude. Исходная сессия восстановлена: ", true),
        ("Failed to switch Antigravity. Original session restored: ", "Не удалось переключить Antigravity IDE. Исходная сессия восстановлена: ", true),
        ("Encrypted session data is corrupted or from another user context. Click 'Repair session' or sign in again.",
            "Зашифрованные данные сессии повреждены или сохранены другой учётной записью Windows. Нажмите «Починить сессию» или войдите заново.", false),
        ("Saved session does not belong to account ", "Сохранённая сессия не принадлежит аккаунту ", true),
        ("Claude processes did not terminate completely. Switch cancelled before modifying files.",
            "Процессы Claude не завершились полностью. Переключение отменено, файлы не изменены.", false),
        ("Current auth.json was not found. Please sign in to Codex first.", "Файл auth.json не найден. Сначала войдите в Codex.", false),
        ("Profile not found.", "Профиль не найден.", false),
        ("Latest backup was restored.", "Последняя резервная копия восстановлена.", false),
        ("No backups available.", "Резервных копий нет.", false),
    ];

    public static string SwitchMessage(string? message)
    {
        if (IsEnglish || string.IsNullOrWhiteSpace(message)) return message ?? "";
        foreach (var (en, ru, prefix) in SwitchMessages)
        {
            if (prefix ? message.StartsWith(en, StringComparison.Ordinal) : message == en)
                return ru + message[en.Length..]
                    .Replace(". Click 'Repair session' or sign in again.", ". Нажмите «Починить сессию» или войдите заново.");
        }
        return message;
    }

    public static string UsageMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return message ?? "";
        foreach (var (ru, en, prefix) in UsageMessages)
        {
            var (from, to) = IsEnglish ? (ru, en) : (en, ru);
            if (prefix ? message.StartsWith(from, StringComparison.Ordinal) : message == from)
                return to + message[from.Length..];
        }
        return message;
    }

    public static void Apply(string language)
    {
        IsEnglish = language.Equals("English", StringComparison.OrdinalIgnoreCase) || language.Equals("en-US", StringComparison.OrdinalIgnoreCase);
        if (Application.Current is null) return;
        foreach (var (key, value) in Strings)
            Application.Current.Resources[key] = IsEnglish ? value.En : value.Ru;
    }
}
