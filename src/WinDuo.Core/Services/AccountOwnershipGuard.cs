using System.Security.Cryptography;
using System.Text;
using WinDuo.Core.Domain;

namespace WinDuo.Core.Services;

public enum AccountOwnershipAction
{
    CreateManagedAccount = 0,
    SyncManagedAccount = 1,
    RefuseForeignAccount = 2
}

public sealed record AccountOwnershipDecision(
    AccountOwnershipAction Action,
    string Reason);

/// <summary>
/// Enforces that WinDuo only creates or updates local Windows accounts that it owns:
/// valid <c>winduo-*</c> names marked with <see cref="ManagedAccountMarker"/> in the Windows
/// account comment. Existing accounts without this marker are never touched.
/// </summary>
public static class AccountOwnershipGuard
{
    public const string ManagedAccountMarker = "[WinDuo-Managed]";
    public const string ManagedAccountComment = "[WinDuo-Managed] Isolated WinDuo gaming session account";
    public const string RemoteDesktopUsersSid = "S-1-5-32-555";
    public const string CredentialDirectorySddl = "D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";

    public static AccountOwnershipDecision Evaluate(string accountName, bool accountExists, string? existingComment)
    {
        if (!InstanceName.TryParse(accountName, out _, out string error))
        {
            return new AccountOwnershipDecision(
                AccountOwnershipAction.RefuseForeignAccount,
                $"Refusing account '{accountName}': {error}");
        }

        if (!accountExists)
        {
            return new AccountOwnershipDecision(
                AccountOwnershipAction.CreateManagedAccount,
                $"Account '{accountName}' does not exist and will be created with marker '{ManagedAccountMarker}'.");
        }

        if (!string.IsNullOrWhiteSpace(existingComment) &&
            existingComment.Contains(ManagedAccountMarker, StringComparison.Ordinal))
        {
            return new AccountOwnershipDecision(
                AccountOwnershipAction.SyncManagedAccount,
                $"Account '{accountName}' carries '{ManagedAccountMarker}' ownership marker.");
        }

        return new AccountOwnershipDecision(
            AccountOwnershipAction.RefuseForeignAccount,
            $"Account '{accountName}' already exists without '{ManagedAccountMarker}' in its comment; WinDuo refuses to modify an account it did not create.");
    }

    /// <summary>Derives deterministic per-account DPAPI optional entropy.</summary>
    public static byte[] DeriveCredentialEntropy(string accountName)
    {
        var normalized = InstanceName.Parse(accountName);
        return SHA256.HashData(Encoding.UTF8.GetBytes($"WinDuo.CredentialStore.v1:{normalized.Value}"));
    }
}
