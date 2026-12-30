using WinDuo.Core.Platform;
using WinDuo.Core.Services;
using Xunit;

namespace WinDuo.Core.Tests;

public sealed class SecurityAndCommandLineTests
{
    [Theory]
    [InlineData("simple", "simple")]
    [InlineData("", "\"\"")]
    [InlineData("C:\\Program Files\\Sunshine\\sunshine.exe", "\"C:\\Program Files\\Sunshine\\sunshine.exe\"")]
    [InlineData("a\"b", "\"a\\\"b\"")]
    [InlineData("C:\\path with spaces\\", "\"C:\\path with spaces\\\\\"")]
    [InlineData("trailing\\\\\"quote", "\"trailing\\\\\\\\\\\"quote\"")]
    public void QuoteArgument_FollowsWindowsCommandLineToArgvWRules(string raw, string expected)
    {
        Assert.Equal(expected, WindowsCommandLineBuilder.QuoteArgument(raw));
    }

    [Fact]
    public void Build_EscapesExecutableAndArguments()
    {
        string cmd = WindowsCommandLineBuilder.Build(
            @"C:\Program Files\Sunshine\sunshine.exe",
            [@"C:\ProgramData\WinDuo\data\sunshine\winduo-seat1\sunshine.conf", "arg with \"quotes\" and trail\\"]);

        Assert.Equal(
            "\"C:\\Program Files\\Sunshine\\sunshine.exe\" C:\\ProgramData\\WinDuo\\data\\sunshine\\winduo-seat1\\sunshine.conf \"arg with \\\"quotes\\\" and trail\\\\\"",
            cmd);
    }

    [Fact]
    public void AccountOwnershipGuard_RefusesNonWinDuoAccountNames()
    {
        var decision = AccountOwnershipGuard.Evaluate("Administrator", accountExists: true, existingComment: AccountOwnershipGuard.ManagedAccountComment);
        Assert.Equal(AccountOwnershipAction.RefuseForeignAccount, decision.Action);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Manually created user")]
    public void AccountOwnershipGuard_RefusesExistingAccountWithoutManagedMarker(string? comment)
    {
        var decision = AccountOwnershipGuard.Evaluate("winduo-seat1", accountExists: true, existingComment: comment);
        Assert.Equal(AccountOwnershipAction.RefuseForeignAccount, decision.Action);
        Assert.Contains("refuses to modify", decision.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AccountOwnershipGuard_AllowsCreatingAbsentAccountAndSyncingManagedAccount()
    {
        var create = AccountOwnershipGuard.Evaluate("winduo-seat1", accountExists: false, existingComment: null);
        Assert.Equal(AccountOwnershipAction.CreateManagedAccount, create.Action);

        var sync = AccountOwnershipGuard.Evaluate("winduo-seat1", accountExists: true, existingComment: AccountOwnershipGuard.ManagedAccountComment);
        Assert.Equal(AccountOwnershipAction.SyncManagedAccount, sync.Action);
    }

    [Fact]
    public void DeriveCredentialEntropy_IsDeterministicAndPerAccount()
    {
        byte[] a1 = AccountOwnershipGuard.DeriveCredentialEntropy("winduo-seat1");
        byte[] a2 = AccountOwnershipGuard.DeriveCredentialEntropy("WINDUO-SEAT1");
        byte[] b = AccountOwnershipGuard.DeriveCredentialEntropy("winduo-seat2");

        Assert.Equal(32, a1.Length);
        Assert.Equal(a1, a2);
        Assert.NotEqual(a1, b);
        Assert.Contains("D:P", AccountOwnershipGuard.CredentialDirectorySddl, StringComparison.Ordinal);
        Assert.Contains(";;;SY)", AccountOwnershipGuard.CredentialDirectorySddl, StringComparison.Ordinal);
        Assert.Contains(";;;BA)", AccountOwnershipGuard.CredentialDirectorySddl, StringComparison.Ordinal);
    }
}
