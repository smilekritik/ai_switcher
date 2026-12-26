namespace AgentSwitcher.Core;

// The single rule for "which saved Codex profile does this auth.json belong to".
//
// A Codex fingerprint is a hash of the ChatGPT account_id, which is the *workspace* id: every
// member of a Team/Business workspace shares it, while one person with a personal plan and a
// company seat has two different ones under the same e-mail. So neither the fingerprint alone
// nor the e-mail alone identifies a person, and treating either as proof overwrote one saved
// account with another's tokens.
//
// Rules:
//  - a profile created for a second member of a shared workspace stores the per-user
//    fingerprint (account_id + user id) and matches only that;
//  - a profile with the workspace fingerprint matches only when nothing says it is a different
//    person: the user stamp recorded on the profile, or (before a stamp exists) the e-mail;
//  - an e-mail match alone is never enough.
public static class CodexSessionMatcher
{
    public const string UserMetadataKey = "codex_user";

    public static bool Matches(AccountProfile profile, SessionDescriptor session)
    {
        if (profile.Provider != AccountProvider.Codex) return false;
        if (!string.IsNullOrEmpty(session.UserFingerprint) &&
            string.Equals(profile.Fingerprint, session.UserFingerprint, StringComparison.Ordinal))
            return true;
        if (!string.Equals(profile.Fingerprint, session.Fingerprint, StringComparison.Ordinal)) return false;
        return !IsDifferentPerson(profile, session);
    }

    public static AccountProfile? Find(IEnumerable<AccountProfile> profiles, SessionDescriptor session)
    {
        var codex = profiles.Where(x => x.Provider == AccountProvider.Codex).ToList();
        // The per-user fingerprint is the more specific identity; prefer it.
        if (!string.IsNullOrEmpty(session.UserFingerprint) &&
            codex.FirstOrDefault(x => string.Equals(x.Fingerprint, session.UserFingerprint, StringComparison.Ordinal)) is { } exact)
            return exact;
        return codex.FirstOrDefault(x => Matches(x, session));
    }

    // Fingerprint for a profile created from this session. The workspace fingerprint is kept
    // whenever it is free so existing data and packages stay compatible; a second member of the
    // same workspace gets the per-user one (the profiles table requires unique fingerprints).
    public static string FingerprintForNewProfile(IEnumerable<AccountProfile> profiles, SessionDescriptor session)
    {
        var workspaceTaken = profiles.Any(x => string.Equals(x.Fingerprint, session.Fingerprint, StringComparison.Ordinal));
        if (!workspaceTaken) return session.Fingerprint;
        return !string.IsNullOrEmpty(session.UserFingerprint)
            ? session.UserFingerprint
            : throw new InvalidOperationException(
                "Another saved account uses the same Codex workspace and this session has no user id to tell them apart. Nothing was changed.");
    }

    // Older versions stored fingerprints that a profile's own saved session no longer produces.
    // Returns the fingerprint the profile should have according to its own vault copy, or null
    // when nothing needs to (or safely can) change: the copy names another e-mail, or its
    // fingerprint already belongs to a different profile.
    public static string? RepairedFingerprint(AccountProfile profile, SessionDescriptor saved, IEnumerable<AccountProfile> profiles)
    {
        if (profile.Provider != AccountProvider.Codex) return null;
        if (profile.Fingerprint == saved.Fingerprint ||
            (!string.IsNullOrEmpty(saved.UserFingerprint) && profile.Fingerprint == saved.UserFingerprint))
            return null;
        var sameEmail = string.IsNullOrWhiteSpace(profile.Email) || string.IsNullOrWhiteSpace(saved.SuggestedEmail) ||
            string.Equals(profile.Email.Trim(), saved.SuggestedEmail.Trim(), StringComparison.OrdinalIgnoreCase);
        if (!sameEmail) return null;
        var all = profiles.ToList();
        return new[] { saved.Fingerprint, saved.UserFingerprint }
            .FirstOrDefault(fp => !string.IsNullOrEmpty(fp) && all.All(x => x.Fingerprint != fp));
    }

    // Records who the session belongs to, so later checks no longer depend on the (editable) e-mail.
    public static AccountProfile Stamp(AccountProfile profile, SessionDescriptor session) =>
        string.IsNullOrEmpty(session.UserKey) || UserStamp(profile) == session.UserKey
            ? profile
            : profile with { Note = AccountProfileExtensions.MergeMetadata(profile.Note, (UserMetadataKey, session.UserKey)) };

    private static string UserStamp(AccountProfile profile) =>
        AccountProfileExtensions.ParseMetadata(profile.Note).GetValueOrDefault(UserMetadataKey, "");

    private static bool IsDifferentPerson(AccountProfile profile, SessionDescriptor session)
    {
        var stamped = UserStamp(profile);
        if (!string.IsNullOrEmpty(stamped) && !string.IsNullOrEmpty(session.UserKey))
            return !string.Equals(stamped, session.UserKey, StringComparison.Ordinal);
        return !string.IsNullOrWhiteSpace(profile.Email) && !string.IsNullOrWhiteSpace(session.SuggestedEmail) &&
            !string.Equals(profile.Email.Trim(), session.SuggestedEmail.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
