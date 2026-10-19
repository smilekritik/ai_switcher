using AgentSwitcher.App;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Xunit;

namespace AgentSwitcher.Tests;

public sealed class IdentityMaskerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "as-masker-tests-" + Guid.NewGuid().ToString("N"));

    private AppPaths Paths() => new(
        _root,
        Path.Combine(_root, "app.db"),
        Path.Combine(_root, "vault"),
        Path.Combine(_root, "backups"),
        Path.Combine(_root, ".codex"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    [Theory]
    [InlineData("konstantin@example.com", "ko***@example.com")]
    [InlineData("ab@example.com", "a***@example.com")]
    [InlineData("a@example.com", "a***@example.com")]
    [InlineData("abc@example.com", "ab***@example.com")]
    [InlineData("developer.test+tag@domain.co.uk", "de***@domain.co.uk")]
    [InlineData("   padded@example.com   ", "pa***@example.com")]
    [InlineData("@domain.com", "***@domain.com")]
    [InlineData("nonemailstring", "no***")]
    [InlineData("ab", "a***")]
    [InlineData("a", "a***")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData(null, "")]
    public void MaskEmail_HandlesVariousFormatsAndEdgeCases(string? input, string expected)
    {
        var result = IdentityMasker.MaskEmail(input);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void FormatEmail_RespectsShowFullFlag()
    {
        const string email = "konstantin@example.com";
        Assert.Equal("ko***@example.com", IdentityMasker.FormatEmail(email, showFullEmail: false));
        Assert.Equal("konstantin@example.com", IdentityMasker.FormatEmail(email, showFullEmail: true));
    }

    [Fact]
    public void FormatProfileIdentity_DefaultsToMasked()
    {
        var now = DateTimeOffset.UtcNow;
        var p = new AccountProfile(Guid.NewGuid(), "Konstantin K", "konstantin@example.com", "", "#2F80ED", "fp1", AccountStatus.Active, true, now, now, now, AccountProvider.Codex);

        Assert.Equal("Konstantin K <ko***@example.com>", IdentityMasker.FormatProfileIdentity(p, showFull: false));
        Assert.Equal("Konstantin K <konstantin@example.com>", IdentityMasker.FormatProfileIdentity(p, showFull: true));

        var noEmail = p with { Email = "" };
        Assert.Equal("Konstantin K", IdentityMasker.FormatProfileIdentity(noEmail, showFull: false));
        Assert.Equal("Konstantin K", IdentityMasker.FormatProfileIdentity(noEmail, showFull: true));
    }

    [Fact]
    public async Task DefaultSettings_ShowFullEmailAddressesIsFalse_AndPersistsWhenSaved()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();

        var initial = await repo.GetSettingsAsync();
        Assert.False(initial.ShowFullEmailAddresses);

        // Save true
        await repo.SaveSettingsAsync(initial with { ShowFullEmailAddresses = true });
        var savedTrue = await repo.GetSettingsAsync();
        Assert.True(savedTrue.ShowFullEmailAddresses);

        // Save false
        await repo.SaveSettingsAsync(savedTrue with { ShowFullEmailAddresses = false });
        var savedFalse = await repo.GetSettingsAsync();
        Assert.False(savedFalse.ShowFullEmailAddresses);
    }

    [Fact]
    public void AccountRowViewModel_MasksEmailByDefault_AndTogglesToFull_WithoutChangingProfileEmail()
    {
        var now = DateTimeOffset.UtcNow;
        const string rawEmail = "konstantin@example.com";
        var profile = new AccountProfile(Guid.NewGuid(), "Konstantin", rawEmail, "", "#2F80ED", "fp1", AccountStatus.Active, true, now, now, now, AccountProvider.Codex);

        // Default construction: masked email
        var row = new AccountRowViewModel(profile, null, english: true);
        Assert.Equal("ko***@example.com", row.EmailText);
        Assert.Equal(rawEmail, row.Profile.Email);

        // Toggle to full email
        row.ShowFullEmail = true;
        Assert.Equal(rawEmail, row.EmailText);
        Assert.Equal(rawEmail, row.Profile.Email);

        // Toggle back to masked email
        row.ShowFullEmail = false;
        Assert.Equal("ko***@example.com", row.EmailText);
        Assert.Equal(rawEmail, row.Profile.Email);
    }

    [Fact]
    public void DetectedLiveSessionViewModel_MasksEmailByDefault_AndTogglesToFull()
    {
        const string rawEmail = "konstantin@example.com";
        var session = new DetectedLiveSession(
            AccountProvider.Codex,
            rawEmail,
            "Konstantin",
            "fp1",
            "Pro",
            Usage: null,
            IsMismatch: true,
            MatchedProfile: null);

        var vm = new DetectedLiveSessionViewModel(session, english: true, showFullEmail: false);
        Assert.Equal("ko***@example.com", vm.Email);
        Assert.Contains("ko***@example.com", vm.MismatchDescription);
        Assert.DoesNotContain(rawEmail, vm.MismatchDescription);

        // Toggle to full email
        vm.ShowFullEmail = true;
        Assert.Equal(rawEmail, vm.Email);
        Assert.Contains(rawEmail, vm.MismatchDescription);
    }
}
