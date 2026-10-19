using AgentSwitcher.App;
using AgentSwitcher.Core;

namespace AgentSwitcher.Tests;

public sealed class AccountRowViewModelTests
{
    [Theory]
    [InlineData(AccountProvider.Codex)]
    [InlineData(AccountProvider.Claude)]
    [InlineData(AccountProvider.Antigravity)]
    public void CanRepair_IsTrueForAnyAccountThatRequiresLogin(AccountProvider provider)
    {
        var current = CreateProfile(provider, AccountStatus.ReauthRequired, isActive: true);
        var inactive = CreateProfile(provider, AccountStatus.ReauthRequired, isActive: false);
        var healthy = CreateProfile(provider, AccountStatus.Active, isActive: true);

        Assert.True(new AccountRowViewModel(current, usage: null).CanRepair);
        Assert.True(new AccountRowViewModel(inactive, usage: null).CanRepair);
        Assert.Equal("Fix", new AccountRowViewModel(inactive, usage: null, english: true).RepairButtonText);
        Assert.False(new AccountRowViewModel(inactive, usage: null).CanSwitch);
        Assert.False(new AccountRowViewModel(healthy, usage: null).CanRepair);
    }

    [Fact]
    public void QuotaRow_ShowsRolledOverStateOnceResetTimePasses()
    {
        var past = new QuotaWindow("five_hour", 18000, 0, DateTimeOffset.UtcNow.AddMinutes(-1), QuotaSource.Automatic);
        var future = new QuotaWindow("five_hour", 18000, 40, DateTimeOffset.UtcNow.AddMinutes(30), QuotaSource.Automatic);

        var rolledOver = new QuotaRowViewModel(past, english: true);
        var counting = new QuotaRowViewModel(future, english: true);

        Assert.True(rolledOver.HasReset);
        Assert.Equal("limit reset", rolledOver.ResetText);

        Assert.False(counting.HasReset);
        Assert.StartsWith("reset ", counting.ResetText);
        Assert.DoesNotContain("limit reset", counting.ResetText);
    }

    [Fact]
    public void CanRepair_IsFalseWhenApiConnectionOwnsTheCurrentProvider()
    {
        var current = CreateProfile(AccountProvider.Codex, AccountStatus.ReauthRequired, isActive: true);

        Assert.False(new AccountRowViewModel(current, usage: null, apiActive: true).CanRepair);
    }

    private static AccountProfile CreateProfile(AccountProvider provider, AccountStatus status, bool isActive)
    {
        var now = DateTimeOffset.UtcNow;
        return new AccountProfile(
            Guid.NewGuid(), "Account", "", "", "#000000", "fingerprint",
            status, isActive, now, null, now, provider);
    }
}
