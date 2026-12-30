using System;
using System.Collections.Generic;
using System.Linq;
using AgentSwitcher.Core;

namespace AgentSwitcher.App;

public sealed record TraySubItemData(
    string Text,
    string ColorHex,
    bool IsBold = false,
    string? Tooltip = null,
    bool IsRepair = false,
    bool IsOpenIde = false,
    string? QuotaPercentText = null,
    string? QuotaDetailText = null,
    string? ForecastText = null)
{
    public bool IsQuota => QuotaPercentText is not null && QuotaDetailText is not null;
}

public sealed record TrayAccountItemData(
    Guid ProfileId,
    AccountProvider Provider,
    string DisplayName,
    string MaskedEmail,
    bool IsCurrentlyUsed,
    AccountStatus Status,
    string? PlanDisplayName,
    string MenuItemTitle,
    IReadOnlyList<TraySubItemData> SubItems,
    AccountRowViewModel Row);

public sealed record TraySectionData(
    AccountProvider Provider,
    string Title,
    IReadOnlyList<TrayAccountItemData> Accounts);

public sealed record TrayMenuData(
    bool IsRefreshing,
    string? SwitchingTargetName,
    bool AutoFailoverEnabled,
    string AutoFailoverText,
    IReadOnlyList<TraySectionData> Sections);

public static class TrayMenuDataBuilder
{
    public static TrayMenuData Build(
        IReadOnlyList<AccountRowViewModel> rows,
        bool showCodex,
        bool showClaude,
        bool showAntigravity,
        bool antigravityShowGemini,
        bool antigravityShowClaude,
        bool showFullEmail,
        bool autoFailoverEnabled,
        bool isRefreshing,
        string? switchingTargetName,
        bool isEnglish,
        string sortMode = AccountSortModes.FiveHour,
        bool showSkydiveLimits = false)
    {
        var sections = new List<TraySectionData>();
        var providers = new[] { AccountProvider.Codex, AccountProvider.Claude, AccountProvider.Antigravity };

        foreach (var provider in providers)
        {
            if (provider == AccountProvider.Codex && !showCodex) continue;
            if (provider == AccountProvider.Claude && !showClaude) continue;
            if (provider == AccountProvider.Antigravity && !showAntigravity) continue;

            var providerRows = AccountOrdering.Sort(
                rows.Where(x => x.Profile.Provider == provider && x.Profile.IsVisibleInTrayAndTelegram()), sortMode);
            var accountItems = new List<TrayAccountItemData>();

            foreach (var row in providerRows)
            {
                var maskedEmail = IdentityMasker.FormatEmail(row.Profile.Email, showFullEmail);
                var plan = row.HasPlanType ? $" · {row.PlanDisplayName}" : "";
                var prefix = row.IsCurrentlyUsed ? "✓  " : "     ";

                string menuItemTitle;
                var presentation = row.StatusPresentation;
                var effectiveStatus = presentation.Status ?? row.Profile.Status;

                if (effectiveStatus is AccountStatus.Available or AccountStatus.Active or AccountStatus.RateLimited)
                {
                    menuItemTitle = $"{prefix}{row.Profile.DisplayName}{plan}";
                }
                else
                {
                    menuItemTitle = $"{prefix}{row.Profile.DisplayName} · {presentation.GetText(isEnglish).ToLowerInvariant()}";
                }

                var subItems = new List<TraySubItemData>();

                if (isRefreshing)
                {
                    subItems.Add(new TraySubItemData(
                        "       ⏳ " + (isEnglish ? "loading..." : "загрузка..."),
                        "#9AA4AA"));
                }
                else if (effectiveStatus == AccountStatus.ReauthRequired && row.CanRepair)
                {
                    var repairSuffix = isEnglish ? " — sign in" : " — войти";
                    subItems.Add(new TraySubItemData(
                        $"       {presentation.Glyph} {presentation.GetText(isEnglish)}{repairSuffix}",
                        presentation.ColorHex,
                        IsBold: true,
                        IsRepair: true));
                }
                else if (effectiveStatus is AccountStatus.MissingCredentials or AccountStatus.ReauthRequired or AccountStatus.Stale
                    || (effectiveStatus == AccountStatus.RateLimited && row.AllQuotas.Count == 0))
                {
                    subItems.Add(new TraySubItemData(
                        $"       {presentation.Glyph} {presentation.GetText(isEnglish)}",
                        presentation.ColorHex,
                        IsBold: presentation.IsErrorOrCritical));
                }
                else if (row.ShowAntigravityOpenIdeButton)
                {
                    subItems.Add(new TraySubItemData(
                        "       " + (isEnglish ? "Open Antigravity IDE" : "Открыть Antigravity IDE"),
                        "#FF8A8A",
                        IsOpenIde: true));
                }
                else if (row.AllQuotas.Count == 0)
                {
                    subItems.Add(new TraySubItemData(
                        "       " + (isEnglish ? "usage unavailable" : "лимиты недоступны"),
                        "#9AA4AA"));
                }
                else
                {
                    foreach (var quota in row.AllQuotas)
                    {
                        var quotaGroup = row.Profile.GetTrayQuotaGroup(quota.Kind);
                        if (row.Profile.IsTrayQuotaGroupHidden(quotaGroup, antigravityShowGemini, antigravityShowClaude)) continue;

                        var colorHex = quota.IsCritical
                            ? "#FF8A8A"
                            : quota.IsWarning
                                ? "#F7C95C"
                                : "#B8C0C5";

                        subItems.Add(new TraySubItemData(
                            "       " + quota.TrayText,
                            colorHex,
                            IsBold: quota.IsCritical,
                            Tooltip: quota.TooltipText,
                            QuotaPercentText: quota.TrayPercentText,
                            QuotaDetailText: quota.TrayDetailText,
                            ForecastText: quota.TrayForecastText));
                    }
                    if (showSkydiveLimits && row.Skydive is { IsCurrent: true } trial)
                        subItems.Add(new TraySubItemData("       " + trial.Text, "#B8C0C5", Tooltip: trial.Detail));
                }

                accountItems.Add(new TrayAccountItemData(
                    row.Profile.Id,
                    row.Profile.Provider,
                    row.Profile.DisplayName,
                    maskedEmail,
                    row.IsCurrentlyUsed,
                    effectiveStatus,
                    row.PlanDisplayName,
                    menuItemTitle,
                    subItems,
                    row));
            }

            if (accountItems.Count > 0)
            {
                sections.Add(new TraySectionData(provider, ProviderDisplay.Name(provider), accountItems));
            }
        }

        var autoFailoverText = isEnglish ? "⚡ Auto-Failover: On" : "⚡ Автопереключение: Вкл";

        return new TrayMenuData(
            IsRefreshing: isRefreshing,
            SwitchingTargetName: switchingTargetName,
            AutoFailoverEnabled: autoFailoverEnabled,
            AutoFailoverText: autoFailoverText,
            Sections: sections);
    }
}
