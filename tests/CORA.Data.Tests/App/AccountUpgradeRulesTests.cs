using CORA.App.Services.Security;
using Xunit;

namespace CORA.Data.Tests.App;

// Lite R2 stage 4 (A9/A10): the migration state a Lite device keeps (claude/plan-lite-r2-stage4.md).
public class AccountUpgradeRulesTests
{
    [Theory]
    [InlineData(null, "FULL_PREPARING", "FULL_PREPARING")]
    [InlineData("LITE_ACTIVE", "MIGRATION_LOCKED", "MIGRATION_LOCKED")]
    [InlineData("FULL_COMMITTED", "LITE_ACTIVE", "FULL_COMMITTED")]          // never lowered (appendix B.6)
    [InlineData("FULL_RENEWED", "FULL_PREPARING", "FULL_RENEWED")]
    [InlineData("FULL_PREPARING", "SOMETHING_NEW", "FULL_PREPARING")]        // unknown values are ignored
    [InlineData("garbage", null, "LITE_ACTIVE")]
    [InlineData("MIGRATION_LOCKED", null, "MIGRATION_LOCKED")]
    public void Higher_keeps_the_highest_known_state(string? known, string? reported, string expected) =>
        Assert.Equal(expected, AccountUpgradeRules.Higher(known, reported));

    [Theory]
    [InlineData("LITE_ACTIVE", false, false)]
    [InlineData("FULL_PREPARING", true, false)]
    [InlineData("MIGRATION_LOCKED", true, true)]
    [InlineData("FULL_COMMITTED", true, true)]
    [InlineData("FULL_RENEWED", true, true)]
    [InlineData("UNKNOWN", false, false)]
    [InlineData(null, false, false)]
    public void Thresholds(string? state, bool inProgress, bool writesStopped)
    {
        Assert.Equal(inProgress, AccountUpgradeRules.UpgradeInProgress(state));
        Assert.Equal(writesStopped, AccountUpgradeRules.SharedWritesStopped(state));
    }

    [Theory]
    [InlineData("ACCOUNT_UPGRADED", "FULL_COMMITTED")]
    [InlineData("LITE_OVER_FULL", "FULL_COMMITTED")]
    [InlineData("FULL_FORMAT_NOT_ACCEPTED", null)]
    [InlineData("UPDATE_REQUIRED", null)]
    [InlineData(null, null)]
    public void Refusals_that_prove_an_upgrade(string? code, string? expected) =>
        Assert.Equal(expected, AccountUpgradeRules.StateFromRefusal(code));
}
