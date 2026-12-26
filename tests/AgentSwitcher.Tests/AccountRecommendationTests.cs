using AgentSwitcher.App;
using AgentSwitcher.Core;
using Xunit;

namespace AgentSwitcher.Tests;

public sealed class AccountRecommendationTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 8, 27, 12, 0, 0, TimeSpan.Zero);

    private static AccountProfile CreateProfile(
        string name,
        AccountStatus status = AccountStatus.Available,
        bool isActive = false,
        AccountProvider provider = AccountProvider.Codex,
        string note = "")
    {
        return new AccountProfile(
            Guid.NewGuid(),
            name,
            $"{name.ToLowerInvariant()}@example.com",
            note,
            "#000000",
            $"fp_{name}",
            status,
            isActive,
            FixedNow,
            null,
            FixedNow,
            provider);
    }

    [Fact]
    public void CandidateEligibility_PausedAccount_IsExcluded()
    {
        var active = CreateProfile("Active", AccountStatus.Active, isActive: true);
        var paused = CreateProfile("PausedAcc", AccountStatus.Paused);

        var profiles = new[] { active, paused };
        var usages = new Dictionary<Guid, UsageSnapshot?>
        {
            [paused.Id] = new(paused.Id, [new QuotaWindow("weekly", 604800, 90, FixedNow.AddDays(3), QuotaSource.Automatic)], FixedNow, true, "ok")
        };

        var result = AccountRecommendationEngine.Evaluate(AccountProvider.Codex, profiles, usages, now: FixedNow);

        Assert.False(result.HasRecommendation);
        var eval = Assert.Single(result.AllCandidates.Where(c => c.Profile.Id == paused.Id));
        Assert.False(eval.IsEligible);
        Assert.Equal(RecommendationRejectionReason.Paused, eval.RejectionReason);
    }

    [Fact]
    public void CandidateEligibility_UserExcludedAccount_IsExcluded()
    {
        var active = CreateProfile("Active", AccountStatus.Active, isActive: true);
        var excluded = CreateProfile("ExcludedAcc", AccountStatus.Available, note: "exclude_failover=true;plan=pro");

        Assert.True(excluded.IsExcludedFromAutoFailover());

        var profiles = new[] { active, excluded };
        var usages = new Dictionary<Guid, UsageSnapshot?>
        {
            [excluded.Id] = new(excluded.Id, [new QuotaWindow("weekly", 604800, 95, FixedNow.AddDays(3), QuotaSource.Automatic)], FixedNow, true, "ok")
        };

        var result = AccountRecommendationEngine.Evaluate(AccountProvider.Codex, profiles, usages, now: FixedNow);

        Assert.False(result.HasRecommendation);
        var eval = Assert.Single(result.AllCandidates.Where(c => c.Profile.Id == excluded.Id));
        Assert.False(eval.IsEligible);
        Assert.Equal(RecommendationRejectionReason.ExcludedBySetting, eval.RejectionReason);
    }

    [Fact]
    public void CandidateEligibility_WrongProvider_IsIgnored()
    {
        var active = CreateProfile("ActiveCodex", AccountStatus.Active, isActive: true, provider: AccountProvider.Codex);
        var claudeCandidate = CreateProfile("ClaudeCand", AccountStatus.Available, provider: AccountProvider.Claude);

        var profiles = new[] { active, claudeCandidate };
        var usages = new Dictionary<Guid, UsageSnapshot?>
        {
            [claudeCandidate.Id] = new(claudeCandidate.Id, [new QuotaWindow("weekly", 604800, 90, FixedNow.AddDays(3), QuotaSource.Automatic)], FixedNow, true, "ok")
        };

        var result = AccountRecommendationEngine.Evaluate(AccountProvider.Codex, profiles, usages, now: FixedNow);

        Assert.False(result.HasRecommendation);
        Assert.DoesNotContain(result.AllCandidates, c => c.Profile.Id == claudeCandidate.Id);
    }

    [Fact]
    public void CandidateEligibility_MissingCredentialsOrVault_IsExcluded()
    {
        var active = CreateProfile("Active", AccountStatus.Active, isActive: true);
        var missingStatus = CreateProfile("MissingStatus", AccountStatus.MissingCredentials);
        var notInVault = CreateProfile("NotInVault", AccountStatus.Available);

        var profiles = new[] { active, missingStatus, notInVault };
        var usages = new Dictionary<Guid, UsageSnapshot?>
        {
            [missingStatus.Id] = new(missingStatus.Id, [new QuotaWindow("weekly", 604800, 90, FixedNow.AddDays(3), QuotaSource.Automatic)], FixedNow, true, "ok"),
            [notInVault.Id] = new(notInVault.Id, [new QuotaWindow("weekly", 604800, 90, FixedNow.AddDays(3), QuotaSource.Automatic)], FixedNow, true, "ok")
        };
        var vaultIds = new HashSet<Guid> { active.Id, missingStatus.Id }; // notInVault is missing from vault

        var result = AccountRecommendationEngine.Evaluate(AccountProvider.Codex, profiles, usages, vaultIds, now: FixedNow);

        Assert.False(result.HasRecommendation);
        var evalMissing = Assert.Single(result.AllCandidates.Where(c => c.Profile.Id == missingStatus.Id));
        Assert.Equal(RecommendationRejectionReason.MissingCredentials, evalMissing.RejectionReason);

        var evalVault = Assert.Single(result.AllCandidates.Where(c => c.Profile.Id == notInVault.Id));
        Assert.Equal(RecommendationRejectionReason.MissingVaultCredentials, evalVault.RejectionReason);
    }

    [Fact]
    public void CandidateEligibility_ZeroPercent5hWindow_IsExcluded()
    {
        var active = CreateProfile("Active", AccountStatus.Active, isActive: true);
        var candidate = CreateProfile("Depleted5h", AccountStatus.Available);

        var profiles = new[] { active, candidate };
        var usages = new Dictionary<Guid, UsageSnapshot?>
        {
            [candidate.Id] = new(candidate.Id, [
                new QuotaWindow("five_hour", 18000, 0, FixedNow.AddHours(2), QuotaSource.Automatic),
                new QuotaWindow("weekly", 604800, 90, FixedNow.AddDays(4), QuotaSource.Automatic)
            ], FixedNow, true, "ok")
        };

        var result = AccountRecommendationEngine.Evaluate(AccountProvider.Codex, profiles, usages, now: FixedNow);

        Assert.False(result.HasRecommendation);
        var eval = Assert.Single(result.AllCandidates.Where(c => c.Profile.Id == candidate.Id));
        Assert.False(eval.IsEligible);
        Assert.Equal(RecommendationRejectionReason.ShortWindowDepleted, eval.RejectionReason);
    }

    [Fact]
    public void CandidateEligibility_ZeroPercentWeeklyWindow_IsExcludedAsRateLimited()
    {
        var active = CreateProfile("Active", AccountStatus.Active, isActive: true, note: "plan=plus");
        var candidate = CreateProfile("DepletedWeekly", AccountStatus.Available, note: "plan=plus");

        var profiles = new[] { active, candidate };
        var usages = new Dictionary<Guid, UsageSnapshot?>
        {
            [candidate.Id] = new(candidate.Id, [
                new QuotaWindow("five_hour", 18000, 100, FixedNow.AddHours(5), QuotaSource.Automatic),
                new QuotaWindow("weekly", 604800, 0, FixedNow.AddDays(2), QuotaSource.Automatic)
            ], FixedNow, true, "ok", "plus")
        };

        var result = AccountRecommendationEngine.Evaluate(AccountProvider.Codex, profiles, usages, now: FixedNow);

        Assert.False(result.HasRecommendation);
        var eval = Assert.Single(result.AllCandidates.Where(c => c.Profile.Id == candidate.Id));
        Assert.False(eval.IsEligible);
        Assert.Equal(RecommendationRejectionReason.RateLimited, eval.RejectionReason);
    }

    [Fact]
    public void ScoringModel_HigherExpiringQuotaOpportunity_WinsOverHigherAbsoluteRemainingPercent()
    {
        var active = CreateProfile("Active", AccountStatus.Active, isActive: true);

        // Account A (mulder2): 80% remaining, resets in 24h (1 day) => opportunity = 80 / 24 = 3.33 %/h
        var mulder2 = CreateProfile("mulder2", AccountStatus.Available);

        // Account B (dev_pro): 95% remaining, resets in 144h (6 days) => opportunity = 95 / 144 = 0.66 %/h
        var devPro = CreateProfile("dev_pro", AccountStatus.Available);

        var profiles = new[] { active, mulder2, devPro };
        var usages = new Dictionary<Guid, UsageSnapshot?>
        {
            [mulder2.Id] = new(mulder2.Id, [
                new QuotaWindow("5h", 18000, 90, FixedNow.AddHours(3), QuotaSource.Automatic),
                new QuotaWindow("weekly", 604800, 80, FixedNow.AddHours(24), QuotaSource.Automatic)
            ], FixedNow, true, "ok"),
            [devPro.Id] = new(devPro.Id, [
                new QuotaWindow("5h", 18000, 100, FixedNow.AddHours(4), QuotaSource.Automatic),
                new QuotaWindow("weekly", 604800, 95, FixedNow.AddHours(144), QuotaSource.Automatic)
            ], FixedNow, true, "ok")
        };

        var result = AccountRecommendationEngine.Evaluate(AccountProvider.Codex, profiles, usages, now: FixedNow);

        Assert.True(result.HasRecommendation);
        Assert.NotNull(result.RecommendedCandidate);
        Assert.Equal(mulder2.Id, result.RecommendedCandidate.Profile.Id);

        // Check explanations
        Assert.StartsWith("Recommended mulder2: 80% weekly quota remains and resets in 24h.", result.ExplanationEn);
        Assert.StartsWith("Рекомендован mulder2: осталось 80% (weekly), сброс через 24ч.", result.ExplanationRu);
    }

    [Fact]
    public void ScoringModel_MissingResetAt_HandledSafely()
    {
        var active = CreateProfile("Active", AccountStatus.Active, isActive: true);
        var candidate = CreateProfile("NoResetTime", AccountStatus.Available);

        var profiles = new[] { active, candidate };
        var usages = new Dictionary<Guid, UsageSnapshot?>
        {
            [candidate.Id] = new(candidate.Id, [
                new QuotaWindow("weekly", 604800, 80, null, QuotaSource.Cached)
            ], FixedNow, true, "ok")
        };

        var result = AccountRecommendationEngine.Evaluate(AccountProvider.Codex, profiles, usages, now: FixedNow);

        Assert.True(result.HasRecommendation);
        Assert.NotNull(result.RecommendedCandidate);
        Assert.Equal(candidate.Id, result.RecommendedCandidate.Profile.Id);
        Assert.Equal(80.0 / (604800.0 / 3600.0), result.RecommendedCandidate.ExpiringQuotaOpportunity, precision: 3);
        Assert.Contains("80% weekly quota available", result.ExplanationEn);
    }

    [Fact]
    public void ScoringModel_AlreadyPastResetAt_HandledSafely()
    {
        var active = CreateProfile("Active", AccountStatus.Active, isActive: true);
        var candidate = CreateProfile("PastReset", AccountStatus.Available);

        var profiles = new[] { active, candidate };
        var usages = new Dictionary<Guid, UsageSnapshot?>
        {
            [candidate.Id] = new(candidate.Id, [
                new QuotaWindow("weekly", 604800, 80, FixedNow.AddMinutes(-10), QuotaSource.Automatic)
            ], FixedNow, true, "ok")
        };

        var result = AccountRecommendationEngine.Evaluate(AccountProvider.Codex, profiles, usages, now: FixedNow);

        Assert.True(result.HasRecommendation);
        Assert.NotNull(result.RecommendedCandidate);
        Assert.Equal(candidate.Id, result.RecommendedCandidate.Profile.Id);
        // Past reset clamped to minimum 0.5h
        Assert.Equal(80.0 / 0.5, result.RecommendedCandidate.ExpiringQuotaOpportunity, precision: 1);
    }

    [Fact]
    public void ScoringModel_OnlyOneCandidate_RecommendedDirectly()
    {
        var active = CreateProfile("Active", AccountStatus.Active, isActive: true);
        var solo = CreateProfile("SoloCandidate", AccountStatus.Available);

        var profiles = new[] { active, solo };
        var usages = new Dictionary<Guid, UsageSnapshot?>
        {
            [solo.Id] = new(solo.Id, [
                new QuotaWindow("weekly", 604800, 70, FixedNow.AddDays(2), QuotaSource.Automatic)
            ], FixedNow, true, "ok")
        };

        var result = AccountRecommendationEngine.Evaluate(AccountProvider.Codex, profiles, usages, now: FixedNow);

        Assert.True(result.HasRecommendation);
        Assert.Equal(solo.Id, result.RecommendedCandidate?.Profile.Id);
    }

    [Fact]
    public void ScoringModel_NoCandidates_ProducesCleanExplanation()
    {
        var active = CreateProfile("Active", AccountStatus.Active, isActive: true);

        var profiles = new[] { active };
        var usages = new Dictionary<Guid, UsageSnapshot?>();

        var result = AccountRecommendationEngine.Evaluate(AccountProvider.Codex, profiles, usages, now: FixedNow);

        Assert.False(result.HasRecommendation);
        Assert.Null(result.RecommendedCandidate);
        Assert.Equal("No eligible Codex accounts available for recommendation.", result.ExplanationEn);
        Assert.Equal("Нет доступных аккаунтов Codex для рекомендации.", result.ExplanationRu);
    }

    [Fact]
    public void ScoringModel_NoCandidates_AllPaused_ExplainsPaused()
    {
        var active = CreateProfile("Active", AccountStatus.Active, isActive: true);
        var paused1 = CreateProfile("Paused1", AccountStatus.Paused);
        var paused2 = CreateProfile("Paused2", AccountStatus.Paused);

        var profiles = new[] { active, paused1, paused2 };
        var usages = new Dictionary<Guid, UsageSnapshot?>();

        var result = AccountRecommendationEngine.Evaluate(AccountProvider.Codex, profiles, usages, now: FixedNow);

        Assert.False(result.HasRecommendation);
        Assert.Null(result.RecommendedCandidate);
        Assert.Equal("No eligible fallback account: all other Codex accounts are paused.", result.ExplanationEn);
        Assert.Equal("Нет подходящего резерва: все остальные аккаунты Codex приостановлены.", result.ExplanationRu);
    }

    [Fact]
    public void ScoringModel_NoCandidates_AllExcluded_ExplainsExcluded()
    {
        var active = CreateProfile("Active", AccountStatus.Active, isActive: true);
        var excl1 = CreateProfile("Excl1", AccountStatus.Available, note: "exclude_failover=true");
        var excl2 = CreateProfile("Excl2", AccountStatus.Available, note: "exclude_failover=true");

        var profiles = new[] { active, excl1, excl2 };
        var usages = new Dictionary<Guid, UsageSnapshot?>();

        var result = AccountRecommendationEngine.Evaluate(AccountProvider.Codex, profiles, usages, now: FixedNow);

        Assert.False(result.HasRecommendation);
        Assert.Null(result.RecommendedCandidate);
        Assert.Equal("No eligible fallback account: all other Codex accounts are excluded from Auto-Failover.", result.ExplanationEn);
        Assert.Equal("Нет подходящего резерва: все остальные аккаунты Codex исключены из авто-переключения.", result.ExplanationRu);
    }

    [Fact]
    public void ScoringModel_NoCandidates_AllDepleted_ExplainsDepleted()
    {
        var active = CreateProfile("Active", AccountStatus.Active, isActive: true);
        var dep1 = CreateProfile("Dep1", AccountStatus.Available);
        var dep2 = CreateProfile("Dep2", AccountStatus.Available);

        var profiles = new[] { active, dep1, dep2 };
        var usages = new Dictionary<Guid, UsageSnapshot?>
        {
            [dep1.Id] = new(dep1.Id, [new QuotaWindow("5h", 18000, 0, FixedNow.AddHours(2), QuotaSource.Automatic)], FixedNow, true, "ok"),
            [dep2.Id] = new(dep2.Id, [new QuotaWindow("5h", 18000, 0, FixedNow.AddHours(3), QuotaSource.Automatic)], FixedNow, true, "ok")
        };

        var result = AccountRecommendationEngine.Evaluate(AccountProvider.Codex, profiles, usages, now: FixedNow);

        Assert.False(result.HasRecommendation);
        Assert.Null(result.RecommendedCandidate);
        Assert.Equal("No eligible fallback account: all Codex accounts have exhausted their quota.", result.ExplanationEn);
        Assert.Equal("Нет подходящего резерва: у всех аккаунтов Codex исчерпан лимит.", result.ExplanationRu);
    }

    [Fact]
    public void CandidateInfo_FormatExplanation_ProducesStructuredExplanation()
    {
        var candidate = CreateProfile("work_pro", AccountStatus.Available);
        var candidateInfo = new RecommendationCandidate(
            candidate,
            null,
            IsEligible: true,
            RejectionReason: RecommendationRejectionReason.None,
            ShortWindowPercent: 95,
            LongWindowPercent: 80,
            HoursUntilReset: 2.0,
            ExpiringQuotaOpportunity: 80.0 / 2.0,
            WindowName: "weekly",
            ResetAt: FixedNow.AddHours(2));

        var explanationEn = candidateInfo.FormatExplanation(true);
        var explanationRu = candidateInfo.FormatExplanation(false);

        Assert.Equal("80% weekly quota remains and resets in 2h", explanationEn);
        Assert.Equal("Осталось 80% (weekly), сброс через 2ч", explanationRu);
    }

    [Fact]
    public void AccountProfileExtensions_ToggleExcludeFromAutoFailover_PreservesOtherMetadata()
    {
        var initial = CreateProfile("TestMeta", note: "plan=pro;ide=True;note=my user note");
        Assert.False(initial.IsExcludedFromAutoFailover());

        var excluded = initial.WithExcludeFromAutoFailover(true);
        Assert.True(excluded.IsExcludedFromAutoFailover());
        Assert.Contains("plan=pro", excluded.Note);
        Assert.Contains("ide=True", excluded.Note);
        Assert.Contains("exclude_failover=true", excluded.Note);

        var reIncluded = excluded.WithExcludeFromAutoFailover(false);
        Assert.False(reIncluded.IsExcludedFromAutoFailover());
        Assert.Contains("plan=pro", reIncluded.Note);
        Assert.Contains("ide=True", reIncluded.Note);
        Assert.DoesNotContain("exclude_failover", reIncluded.Note);
    }

    [Fact]
    public void AccountProfileExtensions_MergeMetadata_PreservesQuotaVisibilityPreferences()
    {
        const string initial = "plan=pro;ide=True;app_hidden_quota_groups=claude;tray_hidden_quota_groups=gemini;note=my note";

        var updated = AccountProfileExtensions.MergeMetadata(
            initial,
            ("plan", "ultra"),
            ("ide", "False"),
            ("desktop", "True"));

        var metadata = AccountProfileExtensions.ParseMetadata(updated);
        Assert.Equal("claude", metadata["app_hidden_quota_groups"]);
        Assert.Equal("gemini", metadata["tray_hidden_quota_groups"]);
        Assert.Equal("my note", metadata["note"]);
        Assert.Equal("ultra", metadata["plan"]);
        Assert.Equal("False", metadata["ide"]);
        Assert.Equal("True", metadata["desktop"]);
    }

    [Fact]
    public void FreeAccount_With100PercentQuota_IsNotRecommended()
    {
        var active = CreateProfile("ActivePaid", AccountStatus.Active, isActive: true, note: "plan=pro");
        var freeCandidate = CreateProfile("FreeCand", AccountStatus.Available, note: "plan=free");

        var profiles = new[] { active, freeCandidate };
        var usages = new Dictionary<Guid, UsageSnapshot?>
        {
            [active.Id] = new(active.Id, [new QuotaWindow("5h", 18000, 0, FixedNow.AddHours(1), QuotaSource.Automatic)], FixedNow, true, "ok", "pro"),
            [freeCandidate.Id] = new(freeCandidate.Id, [
                new QuotaWindow("5h", 18000, 100, FixedNow.AddHours(4), QuotaSource.Automatic),
                new QuotaWindow("weekly", 604800, 100, FixedNow.AddDays(7), QuotaSource.Automatic)
            ], FixedNow, true, "ok", "free")
        };

        var result = AccountRecommendationEngine.Evaluate(AccountProvider.Codex, profiles, usages, now: FixedNow);

        Assert.False(result.HasRecommendation);
        Assert.Null(result.RecommendedCandidate);
        var eval = Assert.Single(result.AllCandidates.Where(c => c.Profile.Id == freeCandidate.Id));
        Assert.False(eval.IsEligible);
        Assert.Equal(RecommendationRejectionReason.FreeTier, eval.RejectionReason);
        Assert.Contains("Free accounts are not used for automatic recommendations.", eval.FormatExplanation(true));
        Assert.Contains("Бесплатные аккаунты не используются для автоматических рекомендаций.", eval.FormatExplanation(false));
    }

    [Fact]
    public void PaidAccount_WithLowerQuota_BeatsFreeAccount_ForRecommendation()
    {
        var active = CreateProfile("ActivePaid", AccountStatus.Active, isActive: true, note: "plan=pro");
        var freeCandidate = CreateProfile("FreeCand", AccountStatus.Available, note: "plan=free");
        var paidCandidate = CreateProfile("PaidCand", AccountStatus.Available, note: "plan=plus");

        var profiles = new[] { active, freeCandidate, paidCandidate };
        var usages = new Dictionary<Guid, UsageSnapshot?>
        {
            [active.Id] = new(active.Id, [new QuotaWindow("5h", 18000, 0, FixedNow.AddHours(1), QuotaSource.Automatic)], FixedNow, true, "ok"),
            [freeCandidate.Id] = new(freeCandidate.Id, [
                new QuotaWindow("5h", 18000, 100, FixedNow.AddHours(4), QuotaSource.Automatic),
                new QuotaWindow("weekly", 604800, 100, FixedNow.AddDays(7), QuotaSource.Automatic)
            ], FixedNow, true, "ok", "free"),
            [paidCandidate.Id] = new(paidCandidate.Id, [
                new QuotaWindow("5h", 18000, 20, FixedNow.AddHours(4), QuotaSource.Automatic),
                new QuotaWindow("weekly", 604800, 20, FixedNow.AddDays(7), QuotaSource.Automatic)
            ], FixedNow, true, "ok", "plus")
        };

        var result = AccountRecommendationEngine.Evaluate(AccountProvider.Codex, profiles, usages, now: FixedNow);

        Assert.True(result.HasRecommendation);
        Assert.NotNull(result.RecommendedCandidate);
        Assert.Equal(paidCandidate.Id, result.RecommendedCandidate.Profile.Id);
    }

    [Fact]
    public void OnlyFreeCandidatesAvailable_ProducesNoRecommendation()
    {
        var active = CreateProfile("ActivePaid", AccountStatus.Active, isActive: true, note: "plan=pro");
        var free1 = CreateProfile("Free1", AccountStatus.Available, note: "plan=free");
        var free2 = CreateProfile("Free2", AccountStatus.Available, note: "plan=free_tier");

        var profiles = new[] { active, free1, free2 };
        var usages = new Dictionary<Guid, UsageSnapshot?>
        {
            [free1.Id] = new(free1.Id, [new QuotaWindow("weekly", 604800, 100, FixedNow.AddDays(7), QuotaSource.Automatic)], FixedNow, true, "ok", "free"),
            [free2.Id] = new(free2.Id, [new QuotaWindow("weekly", 604800, 90, FixedNow.AddDays(5), QuotaSource.Automatic)], FixedNow, true, "ok", "free_tier")
        };

        var result = AccountRecommendationEngine.Evaluate(AccountProvider.Codex, profiles, usages, now: FixedNow);

        Assert.False(result.HasRecommendation);
        Assert.Null(result.RecommendedCandidate);
        Assert.Contains("No eligible fallback account", result.ExplanationEn);
        Assert.Contains("Нет подходящего резерва", result.ExplanationRu);
    }

    [Fact]
    public void FreeAccount_NeverReceivesRecommendedBadge_InRowViewModel()
    {
        var pFree = CreateProfile("FreeAcc", AccountStatus.Available, note: "plan=free");
        var usage = new UsageSnapshot(pFree.Id, [new QuotaWindow("weekly", 604800, 100, FixedNow.AddDays(7), QuotaSource.Automatic)], FixedNow, true, "ok", "free");

        var candidateInfo = new RecommendationCandidate(
            pFree, usage, IsEligible: false, RejectionReason: RecommendationRejectionReason.FreeTier,
            ShortWindowPercent: 100, LongWindowPercent: 100, HoursUntilReset: 24, ExpiringQuotaOpportunity: 0,
            WindowName: "weekly", ResetAt: FixedNow.AddDays(7));

        var row = new AccountRowViewModel(pFree, usage, english: true, candidateInfo: candidateInfo, isRecommended: false);

        Assert.False(row.IsRecommended);
        Assert.Equal("Free", row.PlanBadgeText);
        Assert.False(row.IsPaidPlan);
        Assert.Equal("Plan: Free", row.SubscriptionText);
        Assert.Contains("Free accounts are not used for automatic recommendations.", row.RecommendationExplanation);
    }

    [Fact]
    public void FreeAccount_RemainsManuallySwitchable()
    {
        var pFree = CreateProfile("FreeAcc", AccountStatus.Available, isActive: false, note: "plan=free");
        var usage = new UsageSnapshot(pFree.Id, [new QuotaWindow("weekly", 604800, 100, FixedNow.AddDays(7), QuotaSource.Automatic)], FixedNow, true, "ok", "free");

        var row = new AccountRowViewModel(pFree, usage, english: true);

        Assert.True(row.CanSwitch);
        Assert.Equal("Switch", row.SwitchButtonText);
        Assert.Equal("Rec.", row.RecommendedBadgeText);

        var rowRu = new AccountRowViewModel(pFree, usage, english: false);
        Assert.True(rowRu.CanSwitch);
        Assert.Equal("Переключить", rowRu.SwitchButtonText);
        Assert.Equal("Рек.", rowRu.RecommendedBadgeText);
    }

    [Fact]
    public void Paused_Excluded_Reauth_Rules_CombineCorrectlyWithFreeFiltering()
    {
        var active = CreateProfile("Active", AccountStatus.Active, isActive: true, note: "plan=pro");
        var freePaused = CreateProfile("FreePaused", AccountStatus.Paused, note: "plan=free");
        var freeExcl = CreateProfile("FreeExcl", AccountStatus.Available, note: "plan=free;exclude_failover=true");
        var paidReauth = CreateProfile("PaidReauth", AccountStatus.ReauthRequired, note: "plan=pro");
        var paidAvailable = CreateProfile("PaidAvail", AccountStatus.Available, note: "plan=plus");

        var profiles = new[] { active, freePaused, freeExcl, paidReauth, paidAvailable };
        var usages = new Dictionary<Guid, UsageSnapshot?>
        {
            [paidAvailable.Id] = new(paidAvailable.Id, [new QuotaWindow("weekly", 604800, 80, FixedNow.AddDays(3), QuotaSource.Automatic)], FixedNow, true, "ok", "plus")
        };

        var result = AccountRecommendationEngine.Evaluate(AccountProvider.Codex, profiles, usages, now: FixedNow);

        Assert.True(result.HasRecommendation);
        Assert.Equal(paidAvailable.Id, result.RecommendedCandidate?.Profile.Id);
    }

    [Fact]
    public void UnknownOrUnrecognizedPlan_IsNotAutomaticallyTreatedAsFree()
    {
        var active = CreateProfile("Active", AccountStatus.Active, isActive: true, note: "plan=pro");
        var customPlanAcc = CreateProfile("CustomCorp", AccountStatus.Available, note: "plan=custom_corp");
        var emptyPlanAcc = CreateProfile("EmptyPlan", AccountStatus.Available, note: "");

        var profiles = new[] { active, customPlanAcc, emptyPlanAcc };
        var usages = new Dictionary<Guid, UsageSnapshot?>
        {
            [customPlanAcc.Id] = new(customPlanAcc.Id, [new QuotaWindow("weekly", 604800, 90, FixedNow.AddDays(4), QuotaSource.Automatic)], FixedNow, true, "ok", "custom_corp"),
            [emptyPlanAcc.Id] = new(emptyPlanAcc.Id, [new QuotaWindow("weekly", 604800, 70, FixedNow.AddDays(2), QuotaSource.Automatic)], FixedNow, true, "ok")
        };

        var result = AccountRecommendationEngine.Evaluate(AccountProvider.Codex, profiles, usages, now: FixedNow);

        Assert.True(result.HasRecommendation);
        // CustomCorp and EmptyPlan are both eligible because unknown plans are NOT assumed Free
        Assert.All(result.AllCandidates.Where(c => !c.Profile.IsActive), c => Assert.True(c.IsEligible));
    }

    [Theory]
    [InlineData(AccountProvider.Codex, "free", true)]
    [InlineData(AccountProvider.Codex, "free_tier", true)]
    [InlineData(AccountProvider.Codex, "basic", true)]
    [InlineData(AccountProvider.Codex, "plus", false)]
    [InlineData(AccountProvider.Codex, "pro", false)]
    [InlineData(AccountProvider.Codex, "team", false)]
    [InlineData(AccountProvider.Codex, "enterprise", false)]
    [InlineData(AccountProvider.Codex, "go", false)]
    [InlineData(AccountProvider.Claude, "free", true)]
    [InlineData(AccountProvider.Claude, "free_tier", true)]
    [InlineData(AccountProvider.Claude, "basic", true)]
    [InlineData(AccountProvider.Claude, "pro", false)]
    [InlineData(AccountProvider.Claude, "team", false)]
    [InlineData(AccountProvider.Claude, "enterprise", false)]
    [InlineData(AccountProvider.Antigravity, "free", true)]
    [InlineData(AccountProvider.Antigravity, "free_tier", true)]
    [InlineData(AccountProvider.Antigravity, "basic", true)]
    [InlineData(AccountProvider.Antigravity, "pro", false)]
    [InlineData(AccountProvider.Antigravity, "google_ai_pro", false)]
    [InlineData(AccountProvider.Antigravity, "advanced", false)]
    [InlineData(AccountProvider.Antigravity, "ultra", false)]
    [InlineData(AccountProvider.Antigravity, "enterprise", false)]
    public void ProviderSpecificFreeMappings_WorkAcrossAllProviders(
        AccountProvider provider, string rawPlan, bool expectedFree)
    {
        var presentation = AccountPlanMapper.GetPresentation(rawPlan, provider);
        Assert.Equal(expectedFree, presentation.IsFreeTier);
        if (expectedFree)
        {
            Assert.Equal(TierClass.Free, presentation.TierClass);
            Assert.False(presentation.IsPaid);
        }
        else
        {
            Assert.Equal(TierClass.Paid, presentation.TierClass);
            Assert.True(presentation.IsPaid);
        }
    }
}
