namespace AgentSwitcher.Core;

public static class IdentityMasker
{
    /// <summary>
    /// Masks an email address for privacy-friendly display.
    /// Examples:
    ///   "konstantin@example.com" => "ko***@example.com"
    ///   "ab@example.com" => "a***@example.com"
    ///   "a@example.com" => "a***@example.com"
    /// Malformed/non-email strings degrade safely.
    /// </summary>
    public static string MaskEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
            return "";

        var trimmed = email.Trim();
        var atIndex = trimmed.IndexOf('@');

        if (atIndex < 0)
        {
            // Non-email / malformed string: degrade safely without throwing
            if (trimmed.Length <= 2)
                return trimmed[..1] + "***";
            return trimmed[..2] + "***";
        }

        var local = trimmed[..atIndex];
        var domain = trimmed[atIndex..]; // includes '@'

        if (local.Length == 0)
            return "***" + domain;

        if (local.Length <= 2)
            return local[..1] + "***" + domain;

        return local[..2] + "***" + domain;
    }

    /// <summary>
    /// Formats an email string based on the privacy display setting.
    /// </summary>
    public static string FormatEmail(string? email, bool showFullEmail)
    {
        if (string.IsNullOrWhiteSpace(email))
            return "";

        return showFullEmail ? email.Trim() : MaskEmail(email);
    }

    /// <summary>
    /// Safe helper/API for diagnostics or log exports to format profile identity,
    /// masked by default unless full email is explicitly requested.
    /// </summary>
    public static string FormatProfileIdentity(AccountProfile profile, bool showFull = false)
    {
        if (string.IsNullOrWhiteSpace(profile.Email))
            return profile.DisplayName;

        var email = FormatEmail(profile.Email, showFull);
        return $"{profile.DisplayName} <{email}>";
    }
}
