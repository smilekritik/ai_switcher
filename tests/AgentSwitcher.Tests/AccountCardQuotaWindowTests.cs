using AgentSwitcher.App;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Xunit;

namespace AgentSwitcher.Tests;

public sealed class AccountCardQuotaWindowTests
{
    [Fact]
    public void Test1_Antigravity_Gemini5hAnd7d_AccountCardEstimateUsesGemini7d()
    {
        var pId = Guid.NewGuid();
        var t0 = DateTimeOffset.UtcNow.AddHours(-2);
        var t1 = t0.AddHours(1);

        // Gemini 5h: 50% left -> 40% left over 1h (10%/h burn rate -> 40 / 10 = 4h active work)
        // Gemini 7d (gemini_weekly): 80% left -> 78% left over 1h (2%/h burn rate -> 78 / 2 = 39h active work)
        var points = new List<QuotaHistoryPoint>
        {
            new(pId, "AntiAcc", AccountProvider.Antigravity, "#4285F4", "gemini_5h", 18000, 50.0, t0.AddHours(5), t0),
            new(pId, "AntiAcc", AccountProvider.Antigravity, "#4285F4", "gemini_5h", 18000, 40.0, t0.AddHours(5), t1),
            new(pId, "AntiAcc", AccountProvider.Antigravity, "#4285F4", "gemini_weekly", 604800, 80.0, t0.AddDays(7), t0),
            new(pId, "AntiAcc", AccountProvider.Antigravity, "#4285F4", "gemini_weekly", 604800, 78.0, t0.AddDays(7), t1)
        };

        var distinctKinds = points.Select(p => p.Kind).Distinct().ToList();
        var fullKind = AnalyticsDataCalculator.GetCanonicalFullLimitWindow(distinctKinds, AccountProvider.Antigravity);
        Assert.Equal("gemini_weekly", fullKind);

        var fullPoints = points.Where(p => p.Kind == fullKind).ToList();
        var fullAnalysis = AnalyticsDataCalculator.AnalyzeWindow(pId, "AntiAcc", AccountProvider.Antigravity, fullKind, fullPoints, english: true);

        Assert.NotNull(fullAnalysis.ActiveWorkRemaining);
        Assert.Equal(39.0, fullAnalysis.ActiveWorkRemaining.Value.TotalHours, 1);

        var cardText = AnalyticsDataCalculator.FormatCardActiveWorkRemaining(fullAnalysis.ActiveWorkRemaining, english: true);
        Assert.Equal("~39h full-limit work", cardText);
        Assert.DoesNotContain("4h", cardText); // Does not use 5h forecast
    }

    [Fact]
    public void Test2_Gemini5h_DifferentBurnRateFromGemini7d_FullEstimateUsesOnlyGemini7dData()
    {
        var pId = Guid.NewGuid();
        var t0 = DateTimeOffset.UtcNow.AddHours(-2);
        var t1 = t0.AddHours(1);

        // 5h burns very rapidly at 50%/h
        // 7d burns slowly at 1%/h (90% -> 89% in 1h => 89h remaining)
        var points = new List<QuotaHistoryPoint>
        {
            new(pId, "FastShortAcc", AccountProvider.Antigravity, "#4285F4", "gemini_5h", 18000, 100.0, t0.AddHours(5), t0),
            new(pId, "FastShortAcc", AccountProvider.Antigravity, "#4285F4", "gemini_5h", 18000, 50.0, t0.AddHours(5), t1),
            new(pId, "FastShortAcc", AccountProvider.Antigravity, "#4285F4", "gemini_weekly", 604800, 90.0, t0.AddDays(7), t0),
            new(pId, "FastShortAcc", AccountProvider.Antigravity, "#4285F4", "gemini_weekly", 604800, 89.0, t0.AddDays(7), t1)
        };

        var fullKind = AnalyticsDataCalculator.GetCanonicalFullLimitWindow(points.Select(p => p.Kind).Distinct(), AccountProvider.Antigravity);
        var fullPoints = points.Where(p => p.Kind == fullKind).ToList();
        var analysis = AnalyticsDataCalculator.AnalyzeWindow(pId, "FastShortAcc", AccountProvider.Antigravity, fullKind, fullPoints, english: true);

        Assert.NotNull(analysis.TypicalBurnRatePerHour);
        Assert.Equal(1.0, analysis.TypicalBurnRatePerHour.Value, 2); // 1%/h, NOT 50%/h and NOT averaged (25.5%/h)
        Assert.NotNull(analysis.ActiveWorkRemaining);
        Assert.Equal(89.0, analysis.ActiveWorkRemaining.Value.TotalHours, 1);

        var cardText = AnalyticsDataCalculator.FormatCardActiveWorkRemaining(analysis.ActiveWorkRemaining, english: true);
        Assert.Equal("~3d 17h full-limit work", cardText);
    }

    [Fact]
    public void Test3_ClaudeWindowsPresentOnSameAccount_DoNotContaminateGeminiFullLimitCalculation()
    {
        var pId = Guid.NewGuid();
        var t0 = DateTimeOffset.UtcNow.AddHours(-3);
        var t1 = t0.AddHours(1);

        // Account with all 4 Antigravity windows
        var points = new List<QuotaHistoryPoint>
        {
            new(pId, "MultiModelAcc", AccountProvider.Antigravity, "#4285F4", "gemini_5h", 18000, 90.0, t0.AddHours(5), t0),
            new(pId, "MultiModelAcc", AccountProvider.Antigravity, "#4285F4", "gemini_5h", 18000, 80.0, t0.AddHours(5), t1),
            new(pId, "MultiModelAcc", AccountProvider.Antigravity, "#4285F4", "gemini_weekly", 604800, 50.0, t0.AddDays(7), t0),
            new(pId, "MultiModelAcc", AccountProvider.Antigravity, "#4285F4", "gemini_weekly", 604800, 48.0, t0.AddDays(7), t1),
            new(pId, "MultiModelAcc", AccountProvider.Antigravity, "#4285F4", "claude_gpt_5h", 18000, 100.0, t0.AddHours(5), t0),
            new(pId, "MultiModelAcc", AccountProvider.Antigravity, "#4285F4", "claude_gpt_5h", 18000, 100.0, t0.AddHours(5), t1),
            new(pId, "MultiModelAcc", AccountProvider.Antigravity, "#4285F4", "claude_gpt_weekly", 604800, 100.0, t0.AddDays(7), t0),
            new(pId, "MultiModelAcc", AccountProvider.Antigravity, "#4285F4", "claude_gpt_weekly", 604800, 100.0, t0.AddDays(7), t1)
        };

        var fullKind = AnalyticsDataCalculator.GetCanonicalFullLimitWindow(points.Select(p => p.Kind).Distinct(), AccountProvider.Antigravity);
        Assert.Equal("gemini_weekly", fullKind);

        var fullPoints = points.Where(p => p.Kind == fullKind).ToList();
        var fullAnalysis = AnalyticsDataCalculator.AnalyzeWindow(pId, "MultiModelAcc", AccountProvider.Antigravity, fullKind, fullPoints, english: true);

        // Segments must strictly be 1 for gemini_weekly
        Assert.Single(fullAnalysis.Segments);
        Assert.Equal(2.0, fullAnalysis.TotalConsumedPercent, 2);
        Assert.Equal(3600.0, fullAnalysis.TotalActiveDurationSeconds, 1);
        Assert.Equal(2.0, fullAnalysis.TypicalBurnRatePerHour!.Value, 2);
        Assert.Equal(24.0, fullAnalysis.ActiveWorkRemaining!.Value.TotalHours, 1);
    }

    [Fact]
    public void Test4_IfGemini7dLacksSufficientEvidence_DoesNotFallBackToGemini5h()
    {
        var pId = Guid.NewGuid();
        var t0 = DateTimeOffset.UtcNow.AddHours(-3);
        var t1 = t0.AddHours(1);

        // 5h has high evidence, 7d is unchanged / flat
        var points = new List<QuotaHistoryPoint>
        {
            new(pId, "AccWithFlat7d", AccountProvider.Antigravity, "#4285F4", "gemini_5h", 18000, 100.0, t0.AddHours(5), t0),
            new(pId, "AccWithFlat7d", AccountProvider.Antigravity, "#4285F4", "gemini_5h", 18000, 50.0, t0.AddHours(5), t1),
            new(pId, "AccWithFlat7d", AccountProvider.Antigravity, "#4285F4", "gemini_weekly", 604800, 100.0, t0.AddDays(7), t0),
            new(pId, "AccWithFlat7d", AccountProvider.Antigravity, "#4285F4", "gemini_weekly", 604800, 100.0, t0.AddDays(7), t1)
        };

        var fullKind = AnalyticsDataCalculator.GetCanonicalFullLimitWindow(points.Select(p => p.Kind).Distinct(), AccountProvider.Antigravity);
        var fullPoints = points.Where(p => p.Kind == fullKind).ToList();
        var fullAnalysis = AnalyticsDataCalculator.AnalyzeWindow(pId, "AccWithFlat7d", AccountProvider.Antigravity, fullKind, fullPoints, english: true);

        Assert.Null(fullAnalysis.ActiveWorkRemaining);
        Assert.Equal(ForecastConfidence.None, fullAnalysis.Confidence);

        var cardText = AnalyticsDataCalculator.FormatCardActiveWorkRemaining(fullAnalysis.ActiveWorkRemaining, english: true);
        Assert.Equal("Full: Not enough data", cardText);
        Assert.DoesNotContain("active work", cardText);
    }

    [Fact]
    public void Test5_AnalyticsFullLimit_And_AccountCardFullLimit_ChooseSameCanonicalQuotaWindow()
    {
        // 1. Antigravity with 4 windows -> gemini_weekly
        var antiKinds = new[] { "gemini_5h", "gemini_weekly", "claude_gpt_5h", "claude_gpt_weekly" };
        var antiCanonical = AnalyticsDataCalculator.GetCanonicalFullLimitWindow(antiKinds, AccountProvider.Antigravity);
        Assert.Equal("gemini_weekly", antiCanonical);

        // 2. Codex with 5h + 7d -> 7d
        var codexKinds = new[] { "5h", "7d" };
        var codexCanonical = AnalyticsDataCalculator.GetCanonicalFullLimitWindow(codexKinds, AccountProvider.Codex);
        Assert.Equal("7d", codexCanonical);

        // 3. Claude with 5h + 30d -> 30d
        var claudeKinds = new[] { "5h", "30d" };
        var claudeCanonical = AnalyticsDataCalculator.GetCanonicalFullLimitWindow(claudeKinds, AccountProvider.Claude);
        Assert.Equal("30d", claudeCanonical);
    }

    [Fact]
    public void Test6_TooltipIncludesActualSourceWindowName()
    {
        var pId = Guid.NewGuid();
        var t0 = DateTimeOffset.UtcNow.AddHours(-2);
        var t1 = t0.AddHours(1);

        var points = new List<QuotaHistoryPoint>
        {
            new(pId, "AntiAcc", AccountProvider.Antigravity, "#4285F4", "gemini_weekly", 604800, 100.0, t0.AddDays(7), t0),
            new(pId, "AntiAcc", AccountProvider.Antigravity, "#4285F4", "gemini_weekly", 604800, 95.0, t0.AddDays(7), t1)
        };

        var analysis = AnalyticsDataCalculator.AnalyzeWindow(pId, "AntiAcc", AccountProvider.Antigravity, "gemini_weekly", points, english: true);
        Assert.Contains("Gemini (7d)", analysis.Explanation);

        var tooltip = AnalyticsDataCalculator.FormatActiveWorkTooltip(
            analysis.ActiveWorkRemaining,
            ForecastConfidence.High,
            analysis.Explanation,
            english: true,
            shortWindowInfo: "Gemini (5h): ~2h 30m active work");

        Assert.StartsWith("Based on this account's recent Gemini (7d) usage: 1 consuming interval covering 60 minutes of active work.", tooltip);
        Assert.Contains("Gemini (5h): ~2h 30m active work", tooltip);
    }

    [Fact]
    public void Test7_NoMergedCrossWindowConsumingIntervalCount_ReportedForFullLimitEstimate()
    {
        var pId = Guid.NewGuid();
        var t0 = DateTimeOffset.UtcNow.AddHours(-10);

        // Create 20 alternating snapshots of gemini_5h (93%) and gemini_weekly (38%)
        // which previously caused 19 artificial drop segments
        var points = new List<QuotaHistoryPoint>();
        for (int i = 0; i < 20; i++)
        {
            var t = t0.AddMinutes(i * 10);
            points.Add(new(pId, "InterleavedAcc", AccountProvider.Antigravity, "#4285F4", "gemini_5h", 18000, 93.0, t.AddHours(5), t));
            points.Add(new(pId, "InterleavedAcc", AccountProvider.Antigravity, "#4285F4", "gemini_weekly", 604800, 38.0, t.AddDays(7), t));
            points.Add(new(pId, "InterleavedAcc", AccountProvider.Antigravity, "#4285F4", "claude_gpt_5h", 18000, 100.0, t.AddHours(5), t));
            points.Add(new(pId, "InterleavedAcc", AccountProvider.Antigravity, "#4285F4", "claude_gpt_weekly", 604800, 100.0, t.AddDays(7), t));
        }

        // Neither 5h nor 7d consumed anything within their own stream -> 0 active segments
        var segments = AnalyticsDataCalculator.ExtractActiveSegments(points);
        Assert.Empty(segments);

        var fullKind = AnalyticsDataCalculator.GetCanonicalFullLimitWindow(points.Select(p => p.Kind).Distinct(), AccountProvider.Antigravity);
        Assert.Equal("gemini_weekly", fullKind);

        var analysis = AnalyticsDataCalculator.AnalyzeWindow(pId, "InterleavedAcc", AccountProvider.Antigravity, fullKind, points, english: true);
        Assert.Empty(analysis.Segments);
        Assert.Null(analysis.ActiveWorkRemaining);
        Assert.Equal(ForecastConfidence.None, analysis.Confidence);
        Assert.Equal("Not enough activity data", analysis.Explanation);
    }
}
