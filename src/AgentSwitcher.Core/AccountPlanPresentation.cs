using System;
using System.Collections.Generic;

namespace AgentSwitcher.Core;

public enum TierClass
{
    Unknown,
    Free,
    Paid
}

public sealed record AccountPlanPresentation(
    string RawPlan,
    string NormalizedKey,
    string DisplayNameEn,
    string DisplayNameRu,
    string BadgeText,
    string BadgeColorHex,
    string BadgeBgHex,
    string BadgeBorderHex,
    bool IsPaid,
    TierClass TierClass = TierClass.Unknown)
{
    public bool IsFreeTier => TierClass == TierClass.Free;
    public string GetDisplayName(bool english = false) => english ? DisplayNameEn : DisplayNameRu;
    public string GetSubscriptionText(bool english = false) =>
        IsPaid
            ? (english ? $"Subscription: {DisplayNameEn}" : $"Подписка: {DisplayNameRu}")
            : (IsFreeTier
                ? (english ? "Plan: Free" : "Тариф: Бесплатный")
                : (english ? (string.IsNullOrWhiteSpace(DisplayNameEn) ? "Plan: Unknown" : $"Plan: {DisplayNameEn}") : (string.IsNullOrWhiteSpace(DisplayNameRu) ? "Тариф: Неизвестен" : $"Тариф: {DisplayNameRu}")));
}

public static class AccountPlanMapper
{
    public static string ExtractPlan(AccountProfile profile, UsageSnapshot? usage)
    {
        var fromNote = Metadata(profile.Note, "plan");
        if (!string.IsNullOrWhiteSpace(fromNote))
            return fromNote;
        if (!string.IsNullOrWhiteSpace(usage?.PlanType))
            return usage.PlanType;
        return "";
    }

    public static string Metadata(string? note, string key)
    {
        if (string.IsNullOrWhiteSpace(note)) return "";
        return note.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Split('=', 2))
            .FirstOrDefault(x => x.Length == 2 && x[0].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
            ?.ElementAtOrDefault(1)?.Trim() ?? "";
    }

    public static AccountPlanPresentation GetPresentation(string? rawPlan, AccountProvider provider)
    {
        var raw = (rawPlan ?? "").Trim();
        var key = raw.ToLowerInvariant().Replace('-', '_').Replace(' ', '_');

        return provider switch
        {
            AccountProvider.Antigravity => MapAntigravity(raw, key),
            AccountProvider.Claude => MapClaude(raw, key),
            AccountProvider.Codex => MapCodex(raw, key),
            _ => MapGeneric(raw, key)
        };
    }

    private static bool IsKnownFreeKey(string key) =>
        key is "free" or "free_tier" or "basic";

    private static AccountPlanPresentation MapAntigravity(string raw, string key)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new AccountPlanPresentation(
                "", "", "", "", "",
                "#8B949E", "#161B22", "#30363D", false, TierClass.Unknown);
        }

        if (IsKnownFreeKey(key))
        {
            return new AccountPlanPresentation(
                raw, "free", "Free", "Free", "Free",
                "#8B949E", "#161B22", "#30363D", false, TierClass.Free);
        }

        if (key.Contains("ultra") || key.Contains("gemini_ultra") || key.Contains("ai_ultra"))
        {
            return new AccountPlanPresentation(
                raw, "ultra", "Ultra", "Ultra", "Ultra",
                "#F59E0B", "#2D2010", "#5C3E18", true, TierClass.Paid);
        }

        if (key.Contains("enterprise") || key.Contains("business") || key.Contains("workspace"))
        {
            return new AccountPlanPresentation(
                raw, "enterprise", "Enterprise", "Enterprise", "Enterprise",
                "#A855F7", "#241638", "#4C2B75", true, TierClass.Paid);
        }

        if (key.Contains("advanced") || key.Contains("gemini_advanced"))
        {
            return new AccountPlanPresentation(
                raw, "advanced", "Advanced", "Advanced", "Advanced",
                "#8E75FF", "#1D1A38", "#3D3475", true, TierClass.Paid);
        }

        if (key.Contains("google_ai_pro") || key.Contains("ai_pro"))
        {
            return new AccountPlanPresentation(
                raw, "pro", "Google AI Pro", "Google AI Pro", "Pro",
                "#4285F4", "#122038", "#1E3E6E", true, TierClass.Paid);
        }

        if (key.Contains("pro") || key.Contains("premium") || key.Contains("ai_premium"))
        {
            return new AccountPlanPresentation(
                raw, "pro", "Pro", "Pro", "Pro",
                "#4285F4", "#122038", "#1E3E6E", true, TierClass.Paid);
        }

        if (key.Contains("plus") || key.Contains("ai_plus"))
        {
            return new AccountPlanPresentation(
                raw, "plus", "Plus", "Plus", "Plus",
                "#4285F4", "#122038", "#1E3E6E", true, TierClass.Paid);
        }

        var clean = char.ToUpperInvariant(raw[0]) + raw[1..];
        return new AccountPlanPresentation(
            raw, key, clean, clean, clean,
            "#8AB4F8", "#122038", "#1E3E6E", true, TierClass.Paid);
    }

    private static AccountPlanPresentation MapClaude(string raw, string key)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new AccountPlanPresentation(
                "", "", "", "", "",
                "#8B949E", "#161B22", "#30363D", false, TierClass.Unknown);
        }

        if (IsKnownFreeKey(key))
        {
            return new AccountPlanPresentation(
                raw, "free", "Free", "Free", "Free",
                "#8B949E", "#161B22", "#30363D", false, TierClass.Free);
        }

        if (key.Contains("enterprise"))
        {
            return new AccountPlanPresentation(
                raw, "enterprise", "Enterprise", "Enterprise", "Enterprise",
                "#9B72F2", "#221738", "#462E73", true, TierClass.Paid);
        }

        if (key.Contains("team") || key.Contains("business"))
        {
            return new AccountPlanPresentation(
                raw, "team", "Team", "Team", "Team",
                "#E57B5A", "#2B1B17", "#57342B", true, TierClass.Paid);
        }

        if (key.Contains("claude_pro"))
        {
            return new AccountPlanPresentation(
                raw, "pro", "Claude Pro", "Claude Pro", "Pro",
                "#D97757", "#281A16", "#52332A", true, TierClass.Paid);
        }

        if (key.Contains("pro") || key.Contains("paid") || key.Contains("max"))
        {
            return new AccountPlanPresentation(
                raw, "pro", "Pro", "Pro", "Pro",
                "#D97757", "#281A16", "#52332A", true, TierClass.Paid);
        }

        var clean = char.ToUpperInvariant(raw[0]) + raw[1..];
        return new AccountPlanPresentation(
            raw, key, clean, clean, clean,
            "#D97757", "#281A16", "#52332A", true, TierClass.Paid);
    }

    private static AccountPlanPresentation MapCodex(string raw, string key)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new AccountPlanPresentation(
                "", "", "", "", "",
                "#8B949E", "#161B22", "#30363D", false, TierClass.Unknown);
        }

        if (IsKnownFreeKey(key))
        {
            return new AccountPlanPresentation(
                raw, "free", "Free", "Free", "Free",
                "#8B949E", "#161B22", "#30363D", false, TierClass.Free);
        }

        if (key.Contains("enterprise"))
        {
            return new AccountPlanPresentation(
                raw, "enterprise", "Enterprise", "Enterprise", "Enterprise",
                "#A855F7", "#241638", "#4C2B75", true, TierClass.Paid);
        }

        if (key.Contains("team") || key.Contains("business"))
        {
            return new AccountPlanPresentation(
                raw, "team", "Team", "Team", "Team",
                "#22B8CF", "#12262E", "#1E4C5C", true, TierClass.Paid);
        }

        if (key.Contains("chatgpt_pro"))
        {
            return new AccountPlanPresentation(
                raw, "pro", "ChatGPT Pro", "ChatGPT Pro", "Pro",
                "#388BFD", "#122038", "#1E3E6E", true, TierClass.Paid);
        }

        if (key.Contains("pro") || key.Contains("max"))
        {
            return new AccountPlanPresentation(
                raw, "pro", "Pro", "Pro", "Pro",
                "#388BFD", "#122038", "#1E3E6E", true, TierClass.Paid);
        }

        if (key.Contains("chatgpt_plus"))
        {
            return new AccountPlanPresentation(
                raw, "plus", "ChatGPT Plus", "ChatGPT Plus", "Plus",
                "#10A37F", "#102620", "#1E4D40", true, TierClass.Paid);
        }

        if (key.Contains("plus"))
        {
            return new AccountPlanPresentation(
                raw, "plus", "Plus", "Plus", "Plus",
                "#10A37F", "#102620", "#1E4D40", true, TierClass.Paid);
        }

        if (key.Contains("go"))
        {
            return new AccountPlanPresentation(
                raw, "go", "Go", "Go", "Go",
                "#10A37F", "#102620", "#1E4D40", true, TierClass.Paid);
        }

        var clean = char.ToUpperInvariant(raw[0]) + raw[1..];
        return new AccountPlanPresentation(
            raw, key, clean, clean, clean,
            "#10A37F", "#102620", "#1E4D40", true, TierClass.Paid);
    }

    private static AccountPlanPresentation MapGeneric(string raw, string key)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new AccountPlanPresentation(
                "", "", "", "", "",
                "#8B949E", "#161B22", "#30363D", false, TierClass.Unknown);
        }

        if (IsKnownFreeKey(key))
        {
            return new AccountPlanPresentation(
                raw, "free", "Free", "Free", "Free",
                "#8B949E", "#161B22", "#30363D", false, TierClass.Free);
        }

        var clean = char.ToUpperInvariant(raw[0]) + raw[1..];
        return new AccountPlanPresentation(
            raw, key, clean, clean, clean,
            "#6E9BF0", "#152033", "#2A3D5E", true, TierClass.Paid);
    }
}
