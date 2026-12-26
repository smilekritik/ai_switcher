using System.Globalization;
using System.Text.Json;
using System.Text;
using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

// Notification content is built once as a small structured model and then rendered per channel:
// Telegram HTML, Discord embeds, or plain text (tray pop-ups and fallbacks). Messages carry no
// timestamp line — both messengers already show when a message arrived.

public enum NotificationTone { Info, Success, Warning, Danger, Gift }

public sealed record NotificationField(string Label, string Value);

public sealed record NotificationCard(
    string Icon,
    string Title,
    string Provider,
    string Account,
    IReadOnlyList<NotificationField> Fields,
    string Note,
    NotificationTone Tone);

public sealed record StatusQuota(string Label, double? PercentLeft, string ResetIn);

public sealed record StatusAccount(string Name, string Plan, bool IsActive, string State, IReadOnlyList<StatusQuota> Quotas,
    Guid ProfileId = default);

public sealed record StatusSection(AccountProvider Provider, string Title, IReadOnlyList<StatusAccount> Accounts, string LiveWarning);

public sealed record StatusReport(string Title, IReadOnlyList<StatusSection> Sections, bool English, bool Filtered = false)
{
    public bool IsEmpty => Sections.Count == 0;
    public string EmptyText => Filtered
        ? (English ? "There are no visible accounts in your selection." : "В вашей подборке нет видимых аккаунтов.")
        : (English ? "No tracked accounts yet." : "Отслеживаемых аккаунтов пока нет.");

    public StatusReport ForAccounts(Guid[]? accounts) => accounts is null ? this : this with
    {
        Filtered = true,
        Sections = Sections.Select(section => section with
        {
            Accounts = section.Accounts.Where(x => accounts.Contains(x.ProfileId)).ToArray(),
            LiveWarning = ""
        }).Where(x => x.Accounts.Count > 0).ToArray()
    };
}

public static class NotificationMessageFormatter
{
    public static NotificationCard Build(NotificationEvent value, bool english)
    {
        if (NotificationResetMerger.TryReadParts(value, out var parts)) return BuildCombinedReset(value, parts, english);
        string T(string ru, string en) => english ? en : ru;
        var window = WindowLabel(value.WindowKind, english);
        var fields = new List<NotificationField>();
        var note = "";

        void AddChange()
        {
            if (value.PreviousPercent is null && value.CurrentPercent is null) return;
            var label = window.Length > 0 ? window : T("Лимит", "Quota");
            var before = Percent(value.PreviousPercent);
            var after = Percent(value.CurrentPercent);
            fields.Add(new(label, value.PreviousPercent is null ? after : $"{before} → {after}"));
        }

        void AddResetIn()
        {
            if (value.ResetAt is null) return;
            fields.Add(new(T("Сброс", "Resets"), T("через ", "in ") + NotificationStatusFormatter.FormatRelative(value.ResetAt, english)));
        }

        string icon, title;
        NotificationTone tone;
        switch (value.Type)
        {
            case NotificationEventType.QuotaLow:
                (icon, title, tone) = ("⚠️", T("Лимит заканчивается", "Quota running low"), NotificationTone.Warning);
                AddChange(); AddResetIn();
                break;
            case NotificationEventType.QuotaExhausted:
                (icon, title, tone) = ("⛔", T("Лимит исчерпан", "Quota exhausted"), NotificationTone.Danger);
                AddChange(); AddResetIn();
                break;
            case NotificationEventType.QuotaRecovered:
                (icon, title, tone) = ("✅", T("Лимит восстановлен", "Quota restored"), NotificationTone.Success);
                AddChange();
                break;
            case NotificationEventType.ReauthenticationRequired:
                (icon, title, tone) = ("🔐", T("Требуется повторный вход", "Sign-in required"), NotificationTone.Danger);
                note = T("Откройте Agent Switcher и нажмите «Войти» у этого аккаунта.", "Open Agent Switcher and click Sign in on this account.");
                break;
            case NotificationEventType.AuthenticationRecovered:
                (icon, title, tone) = ("✅", T("Вход восстановлен", "Sign-in restored"), NotificationTone.Success);
                break;
            case NotificationEventType.AccountSwitched:
                (icon, title, tone) = ("🔁", T("Аккаунт переключён", "Account switched"), NotificationTone.Info);
                break;
            case NotificationEventType.AutoFailover:
                (icon, title, tone) = ("⚡", T("Автопереключение аккаунта", "Auto-Failover"), NotificationTone.Warning);
                if (ParseFailoverSource(value.Detail) is { } from)
                    fields.Add(new(T("Было", "From"), from));
                fields.Add(new(T("Стало", "To"), value.ProfileName));
                if (value.CurrentPercent is double left)
                    fields.Add(new(T("Остаток", "Remaining"), Percent(left)));
                note = T("Причина: исчерпан 5-часовой лимит.", "Reason: the 5-hour quota ran out.");
                break;
            case NotificationEventType.RefreshFailures when value.Detail == "refresh-restored":
                (icon, title, tone) = ("✅", T("Обновление лимитов снова работает", "Usage refresh restored"), NotificationTone.Success);
                break;
            case NotificationEventType.RefreshFailures:
                (icon, title, tone) = ("⚠️", T("Не удаётся обновить лимиты", "Usage refresh is failing"), NotificationTone.Warning);
                note = T("Три попытки подряд завершились ошибкой. Показаны последние сохранённые данные.", "Three attempts in a row failed. The last saved data is shown.");
                break;
            case NotificationEventType.ApiBudgetExhausted:
                (icon, title, tone) = ("⛔", T("API-бюджет исчерпан", "API budget exhausted"), NotificationTone.Danger);
                break;
            case NotificationEventType.ApiBudgetRecovered:
                (icon, title, tone) = ("✅", T("API-бюджет восстановлен", "API budget restored"), NotificationTone.Success);
                break;
            case NotificationEventType.ScheduledReset:
            case NotificationEventType.ScheduledResetWeekly:
                (icon, title, tone) = ("🔄", value.Type == NotificationEventType.ScheduledReset
                    ? T("Плановый ресет 5ч", "Scheduled 5h reset")
                    : T("Плановый недельный ресет", "Scheduled weekly reset"), NotificationTone.Info);
                AddResetWindows();
                break;
            case NotificationEventType.UnscheduledReset:
            case NotificationEventType.UnscheduledResetWeekly:
                var creditUsed = value.Detail.Contains("credit-used", StringComparison.Ordinal);
                var weekly = value.Type == NotificationEventType.UnscheduledResetWeekly;
                (icon, title, tone) = ("🎁", creditUsed
                    ? T("Использован сохранённый ресет", "Saved reset redeemed")
                    : weekly
                        ? T("Внеплановый недельный ресет (бесплатно)", "Unscheduled weekly reset (free)")
                        : T("Внеплановый ресет 5ч (бесплатно)", "Unscheduled 5h reset (free)"), NotificationTone.Gift);
                AddResetWindows();
                if (value.ResetAt is { } announced)
                    fields.Add(new(T("Раньше срока на", "Ahead of schedule by"), FormatSpan(announced - value.OccurredAt, english)));
                break;
            case NotificationEventType.ResetCreditAvailable:
                (icon, title, tone) = ("🎟️", T("Доступен бесплатный ресет", "Free reset available"), NotificationTone.Gift);
                fields.Add(new(T("Сохранённых ресетов", "Saved resets"), value.Detail));
                note = T("Активируйте кнопкой «Использовать ресет» в карточке аккаунта или командой /usage в Codex.",
                    "Redeem it with “Redeem reset” on the account card or /usage in Codex.");
                break;
            default:
                (icon, title, tone) = ("🔔", T("Уведомление Agent Switcher", "Agent Switcher notification"), NotificationTone.Info);
                AddChange();
                break;
        }

        return new NotificationCard(icon, title,
            value.Provider == "API" ? "API" : ProviderDisplay.Name(value.Provider),
            Clean(value.ProfileName), fields, note, tone);

        void AddResetWindows()
        {
            var kinds = value.Detail.Split(';')[0].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var labels = kinds.Select(x => WindowLabel(x, english)).Where(x => x.Length > 0).Distinct().ToList();
            if (labels.Count > 0) fields.Add(new(T("Окна", "Windows"), string.Join(", ", labels)));
            if (value.PreviousPercent is not null || value.CurrentPercent is not null)
                fields.Add(new(T("Остаток", "Remaining"), $"{Percent(value.PreviousPercent)} → {Percent(value.CurrentPercent)}"));
        }
    }

    // Several windows of one account reset in the same refresh: one card, a line per window.
    private static NotificationCard BuildCombinedReset(NotificationEvent value, IReadOnlyList<ResetPart> parts, bool english)
    {
        string T(string ru, string en) => english ? en : ru;
        var free = parts.Where(x => x.Type.IsUnscheduledReset()).ToList();
        var creditUsed = free.Any(x => x.CreditUsed);
        var title = free.Count == parts.Count
            ? (creditUsed ? T("Использован сохранённый ресет", "Saved reset redeemed") : T("Внеплановый ресет (бесплатно)", "Unscheduled reset (free)"))
            : free.Count > 0
                ? T("Ресет лимитов — есть бесплатный", "Limits reset — including a free one")
                : T("Плановый ресет лимитов", "Scheduled reset");
        var fields = parts
            .OrderBy(x => x.Type is NotificationEventType.UnscheduledReset or NotificationEventType.ScheduledReset ? 0 : 1)
            .Select(part =>
            {
                var label = WindowLabel(part.Kind, english);
                var change = $"{Percent(part.Before)} → {Percent(part.After)}";
                var how = part.Type.IsUnscheduledReset()
                    ? (part.AnnouncedReset is { } announced
                        ? T($"бесплатно, на {FormatSpan(announced - value.OccurredAt, english)} раньше", $"free, {FormatSpan(announced - value.OccurredAt, english)} early")
                        : T("бесплатно", "free"))
                    : T("по расписанию", "on schedule");
                return new NotificationField(label.Length > 0 ? label : T("Лимит", "Quota"), $"{change} · {how}");
            })
            .ToList();
        return new NotificationCard(free.Count > 0 ? "🎁" : "🔄", title, ProviderDisplay.Name(value.Provider), Clean(value.ProfileName), fields, "",
            free.Count > 0 ? NotificationTone.Gift : NotificationTone.Info);
    }

    // Plain-text form for tray pop-ups and channels without rich formatting.
    public static string Format(NotificationEvent value, bool english, int maxLength) => ToPlainText(Build(value, english), maxLength);

    public static string ToPlainText(NotificationCard card, int maxLength = 4096)
    {
        var lines = new List<string> { $"{card.Icon} {card.Title}", Context(card) };
        lines.AddRange(card.Fields.Select(x => $"{x.Label}: {x.Value}"));
        if (card.Note.Length > 0) lines.Add(card.Note);
        var text = string.Join(Environment.NewLine, lines.Where(x => x.Length > 0));
        return text[..Math.Min(text.Length, maxLength)];
    }

    internal static string Context(NotificationCard card) =>
        card.Account.Length == 0 ? card.Provider : $"{card.Provider} · {card.Account}";

    internal static string Percent(double? value) => value is null ? "—" : value.Value.ToString("0.#", CultureInfo.InvariantCulture) + "%";

    // Provider-aware names for quota windows ("5h", "Week", "Gemini 5h"…).
    public static string WindowLabel(string kind, bool english)
    {
        if (string.IsNullOrWhiteSpace(kind)) return "";
        var k = kind.Trim().ToLowerInvariant();
        var family = k.StartsWith("gemini") ? "Gemini " : k.StartsWith("claude_gpt") || k.StartsWith("claude/gpt") ? "Claude/GPT " : k.StartsWith("claude_") ? "Claude " : "";
        var span = k.Contains("5h") || k.Contains("5_hour") || k.Contains("five") || k == "hourly" || k.Contains("(5")
            ? (english ? "5h" : "5ч")
            : k.Contains("week") || k.Contains("7d") || k.Contains("seven") || k.Contains("недел")
                ? (english ? "week" : "неделя")
                : k.Contains("month") || k.Contains("30d")
                    ? (english ? "month" : "месяц")
                    : "";
        if (span.Length == 0) return Clean(kind);
        return family.Length == 0 ? char.ToUpperInvariant(span[0]) + span[1..] : family + span;
    }

    private static string? ParseFailoverSource(string detail)
    {
        // "Auto-Failover: From → To · reason"
        const string prefix = "Auto-Failover:";
        if (!detail.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var body = detail[prefix.Length..];
        var arrow = body.IndexOf('→');
        return arrow > 0 ? Clean(body[..arrow]) : null;
    }

    internal static string FormatSpan(TimeSpan span, bool english)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        if (span.TotalDays >= 1) return english ? $"{(int)span.TotalDays}d {span.Hours}h" : $"{(int)span.TotalDays}д {span.Hours}ч";
        if (span.TotalHours >= 1) return english ? $"{(int)span.TotalHours}h {span.Minutes}m" : $"{(int)span.TotalHours}ч {span.Minutes}м";
        return english ? $"{Math.Max(1, span.Minutes)}m" : $"{Math.Max(1, span.Minutes)}м";
    }

    internal static string Clean(string value) => value.Replace("@everyone", "everyone", StringComparison.OrdinalIgnoreCase)
        .Replace("@here", "here", StringComparison.OrdinalIgnoreCase).Replace('\r', ' ').Replace('\n', ' ').Trim();
}

public static class StatusReportText
{
    public static string ToPlainText(StatusReport report)
    {
        var lines = new List<string> { report.Title };
        foreach (var section in report.Sections)
        {
            lines.Add("");
            lines.Add(section.Title);
            foreach (var account in section.Accounts)
            {
                lines.Add($"{(account.IsActive ? "✓ " : "")}{account.Name}{(account.Plan.Length == 0 ? "" : " · " + account.Plan)}");
                if (account.State.Length > 0) lines.Add("  " + account.State);
                foreach (var quota in account.Quotas)
                    lines.Add($"  {NotificationMessageFormatter.Percent(quota.PercentLeft)} — {quota.Label} · {(report.English ? "reset" : "сброс")} {quota.ResetIn}");
            }
            if (section.LiveWarning.Length > 0) lines.Add("  ⚠ " + section.LiveWarning);
        }
        return string.Join("\n", lines);
    }

    // ▰▰▰▱▱ style gauge; monospace in both messengers.
    internal static string Bar(double? percent, int width = 10)
    {
        if (percent is null) return new string('▱', width);
        var filled = (int)Math.Round(Math.Clamp(percent.Value, 0, 100) / 100 * width);
        return new string('▰', filled) + new string('▱', width - filled);
    }

    internal static string QuotaIcon(double? percent) => percent switch
    {
        null => "⚪",
        <= 0 => "🔴",
        <= 30 => "🟡",
        _ => "🟢"
    };
}

public static class TelegramHtml
{
    public static string Render(NotificationCard card)
    {
        var sb = new StringBuilder();
        sb.Append(card.Icon).Append(" <b>").Append(E(card.Title)).Append("</b>\n");
        sb.Append(E(card.Provider));
        if (card.Account.Length > 0) sb.Append(" · <b>").Append(E(card.Account)).Append("</b>");
        sb.Append('\n');
        if (card.Fields.Count > 0) sb.Append('\n');
        foreach (var field in card.Fields)
            sb.Append(E(field.Label)).Append(": <b>").Append(E(field.Value)).Append("</b>\n");
        if (card.Note.Length > 0) sb.Append('\n').Append("<i>").Append(E(card.Note)).Append("</i>\n");
        return Trim(sb.ToString().TrimEnd('\n'));
    }

    public static string Render(StatusReport report)
    {
        var sb = new StringBuilder();
        sb.Append("📊 <b>").Append(E(report.Title)).Append("</b>\n");
        if (report.IsEmpty)
            sb.Append('\n').Append(E(report.EmptyText)).Append('\n');
        foreach (var section in report.Sections)
        {
            sb.Append("\n<b>").Append(E(section.Title)).Append("</b>\n");
            foreach (var account in section.Accounts)
            {
                sb.Append(account.IsActive ? "▶️ " : "▫️ ").Append("<b>").Append(ShortHtml(account.Name)).Append("</b>");
                if (account.Plan.Length > 0) sb.Append(" · ").Append(ShortHtml(account.Plan));
                sb.Append('\n');
                if (account.State.Length > 0) sb.Append("    <i>").Append(E(account.State)).Append("</i>\n");
                foreach (var quota in account.Quotas)
                {
                    sb.Append("    ").Append(StatusReportText.QuotaIcon(quota.PercentLeft)).Append(' ')
                        .Append(E(quota.Label)).Append(" <code>").Append(StatusReportText.Bar(quota.PercentLeft)).Append("</code> <b>")
                        .Append(NotificationMessageFormatter.Percent(quota.PercentLeft)).Append("</b>");
                    if (quota.ResetIn != "—")
                        sb.Append(" · ").Append(report.English ? "reset in " : "сброс через ").Append(E(quota.ResetIn));
                    sb.Append('\n');
                }
            }
            if (section.LiveWarning.Length > 0) sb.Append("⚠️ <i>").Append(ShortHtml(section.LiveWarning)).Append("</i>\n");
        }
        return sb.ToString().TrimEnd('\n');
    }

    public static IEnumerable<string> RenderPages(StatusReport report)
    {
        var page = new StringBuilder();
        foreach (var line in Render(report).Split('\n'))
        {
            if (page.Length + line.Length + 1 > 4000)
            {
                yield return page.ToString().TrimEnd();
                page.Clear().Append("📊 <b>").Append(E(report.Title)).Append("</b>\n\n");
            }
            page.AppendLine(line);
        }
        if (page.Length > 0) yield return page.ToString().TrimEnd();
    }

    private static string ShortHtml(string value) => E(string.Concat(value.EnumerateRunes().Take(240)) +
        (value.EnumerateRunes().Count() > 240 ? "…" : ""));

    // Telegram HTML needs only these escaped; WebUtility.HtmlEncode would also turn every emoji
    // into a numeric entity.
    public static string E(string value) => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    // Telegram rejects messages over 4096 characters; cut on a line boundary so no tag is split.
    private static string Trim(string html)
    {
        if (html.Length <= 4000) return html;
        var cut = html.LastIndexOf('\n', 3990);
        return html[..(cut > 0 ? cut : 3990)] + "\n…";
    }
}

public static class DiscordEmbeds
{
    private const int MaxDescription = 4000;

    public static int Color(NotificationTone tone) => tone switch
    {
        NotificationTone.Success => 0x2ECC71,
        NotificationTone.Warning => 0xF1C40F,
        NotificationTone.Danger => 0xE74C3C,
        NotificationTone.Gift => 0xA855F7,
        _ => 0x5865F2
    };

    public static int Color(AccountProvider provider) => provider switch
    {
        AccountProvider.Codex => 0x10A37F,
        AccountProvider.Claude => 0xD97757,
        AccountProvider.Antigravity => 0x4285F4,
        _ => 0x5865F2
    };

    public static object Render(NotificationCard card)
    {
        var description = new StringBuilder();
        description.Append("**").Append(E(card.Provider)).Append("**");
        if (card.Account.Length > 0) description.Append(" · ").Append(E(card.Account));
        if (card.Note.Length > 0) description.Append("\n\n*").Append(E(card.Note)).Append('*');
        return new
        {
            title = Limit($"{card.Icon} {card.Title}", 256),
            description = Limit(description.ToString(), MaxDescription),
            color = Color(card.Tone),
            fields = card.Fields.Take(25).Select(x => new { name = Limit(x.Label, 256), value = Limit(E(x.Value), 1024), inline = true }).ToArray(),
            footer = new { text = "Agent Switcher" }
        };
    }

    // One embed per provider (Discord allows up to 10 per message).
    public static object[] Render(StatusReport report)
    {
        if (report.IsEmpty)
            return [new { title = "📊 " + report.Title, description = report.English ? "No tracked accounts yet." : "Отслеживаемых аккаунтов пока нет.", color = 0x5865F2 }];
        return report.Sections.Take(10).Select((section, index) =>
        {
            var sb = new StringBuilder();
            foreach (var account in section.Accounts)
            {
                sb.Append(account.IsActive ? "▶️ " : "▫️ ").Append("**").Append(E(account.Name)).Append("**");
                if (account.Plan.Length > 0) sb.Append(" · ").Append(E(account.Plan));
                sb.Append('\n');
                if (account.State.Length > 0) sb.Append("> *").Append(E(account.State)).Append("*\n");
                foreach (var quota in account.Quotas)
                {
                    sb.Append("> ").Append(StatusReportText.QuotaIcon(quota.PercentLeft)).Append(' ').Append(E(quota.Label))
                        .Append(" `").Append(StatusReportText.Bar(quota.PercentLeft)).Append("` **")
                        .Append(NotificationMessageFormatter.Percent(quota.PercentLeft)).Append("**");
                    if (quota.ResetIn != "—")
                        sb.Append(" · ").Append(report.English ? "reset in " : "сброс через ").Append(E(quota.ResetIn));
                    sb.Append('\n');
                }
            }
            if (section.LiveWarning.Length > 0) sb.Append("⚠️ *").Append(E(section.LiveWarning)).Append("*\n");
            return (object)new
            {
                title = index == 0 ? $"📊 {report.Title} — {section.Title}" : section.Title,
                description = Limit(sb.ToString().TrimEnd('\n'), MaxDescription),
                color = Color(section.Provider)
            };
        }).ToArray();
    }

    // Escape Discord markdown in user-controlled text (account names, e-mails).
    private static string E(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is '\\' or '*' or '_' or '`' or '~' or '|' or '>') sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string Limit(string value, int max) => value.Length <= max ? value : value[..(max - 1)] + "…";
}

public sealed record ResetPart(NotificationEventType Type, string Kind, double? Before, double? After, DateTimeOffset? AnnouncedReset, bool CreditUsed);

// Reset events are detected per window (so 5-hour and weekly can be enabled separately), but a
// provider resetting several windows at once should arrive as one message. After the per-channel
// filter, resets of the same account from the same refresh are merged into a single event whose
// Detail carries the parts.
public static class NotificationResetMerger
{
    private const string Prefix = "resets:";

    public static IReadOnlyList<NotificationEvent> Merge(IReadOnlyList<NotificationEvent> events)
    {
        var result = new List<NotificationEvent>();
        var handled = new HashSet<NotificationEvent>();
        foreach (var evt in events)
        {
            if (handled.Contains(evt)) continue;
            if (!IsReset(evt))
            {
                result.Add(evt);
                continue;
            }
            var group = events.Where(x => IsReset(x) && x.ProfileId == evt.ProfileId && x.OccurredAt == evt.OccurredAt).ToList();
            foreach (var item in group) handled.Add(item);
            if (group.Count == 1)
            {
                result.Add(evt);
                continue;
            }
            // The most notable part decides the type: free before scheduled, weekly before 5-hour.
            var primary = group.OrderBy(Rank).First();
            var parts = group.Select(x => new ResetPart(x.Type, x.Detail.Split(';')[0], x.PreviousPercent, x.CurrentPercent,
                x.Type.IsUnscheduledReset() ? x.ResetAt : null, x.Detail.Contains("credit-used", StringComparison.Ordinal))).ToList();
            result.Add(primary with
            {
                DedupeKey = string.Join("+", group.Select(x => x.DedupeKey).OrderBy(x => x, StringComparer.Ordinal)),
                Detail = Prefix + JsonSerializer.Serialize(parts)
            });
        }
        return result;
    }

    public static bool TryReadParts(NotificationEvent evt, out IReadOnlyList<ResetPart> parts)
    {
        parts = [];
        if (!evt.Detail.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        try
        {
            parts = JsonSerializer.Deserialize<List<ResetPart>>(evt.Detail[Prefix.Length..]) ?? [];
            return parts.Count > 0;
        }
        catch (JsonException) { return false; }
    }

    private static bool IsReset(NotificationEvent evt) => evt.Type.IsUnscheduledReset() || evt.Type.IsScheduledReset();

    private static int Rank(NotificationEvent evt) => evt.Type switch
    {
        NotificationEventType.UnscheduledResetWeekly => 0,
        NotificationEventType.UnscheduledReset => 1,
        NotificationEventType.ScheduledResetWeekly => 2,
        _ => 3
    };
}
