using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Core.Services;
using WinDuo.Windows.Native;

namespace WinDuo.Windows;

/// <summary>
/// Manages local <c>winduo-*</c> Windows accounts via NetAPI (<c>NetUserGetInfo</c>, <c>NetUserAdd</c>,
/// <c>NetUserSetInfo</c>, <c>NetLocalGroupAddMembers</c>). Strictly enforces
/// <see cref="AccountOwnershipGuard"/> so WinDuo never modifies an account it did not create.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsAccountManager : IWindowsAccountManager
{
    public Task EnsureManagedAccountAsync(
        InstanceName instance,
        SensitiveString password,
        CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        ArgumentNullException.ThrowIfNull(password);

        bool exists = TryQueryExistingAccountComment(instance.Value, out string? comment);
        var decision = AccountOwnershipGuard.Evaluate(instance.Value, exists, comment);

        switch (decision.Action)
        {
            case AccountOwnershipAction.RefuseForeignAccount:
                throw new InvalidOperationException(decision.Reason);

            case AccountOwnershipAction.CreateManagedAccount:
                {
                    var userInfo = new WindowsNativeMethods.UserInfo1
                    {
                        Name = instance.Value,
                        Password = password.Reveal(),
                        Priv = WindowsNativeMethods.UserPrivUser,
                        Comment = AccountOwnershipGuard.ManagedAccountComment,
                        Flags = WindowsNativeMethods.UfScript | WindowsNativeMethods.UfNormalAccount | WindowsNativeMethods.UfDontExpirePasswd
                    };

                    uint addStatus = WindowsNativeMethods.NetUserAdd(null, 1, ref userInfo, out _);
                    if (addStatus != WindowsNativeMethods.NerrSuccess)
                    {
                        throw new Win32Exception(unchecked((int)addStatus), $"NetUserAdd failed for '{instance.Value}'.");
                    }

                    AddToRemoteDesktopUsers(instance.Value);
                    break;
                }

            case AccountOwnershipAction.SyncManagedAccount:
                {
                    var pwInfo = new WindowsNativeMethods.UserInfo1003 { Password = password.Reveal() };
                    uint setStatus = WindowsNativeMethods.NetUserSetInfo(null, instance.Value, 1003, ref pwInfo, out _);
                    if (setStatus != WindowsNativeMethods.NerrSuccess)
                    {
                        throw new Win32Exception(unchecked((int)setStatus), $"NetUserSetInfo failed for '{instance.Value}'.");
                    }

                    AddToRemoteDesktopUsers(instance.Value);
                    break;
                }
        }

        return Task.CompletedTask;
    }

    private static bool TryQueryExistingAccountComment(string accountName, out string? comment)
    {
        comment = null;
        uint status = WindowsNativeMethods.NetUserGetInfo(null, accountName, 1, out IntPtr bufPtr);
        if (status == WindowsNativeMethods.NerrUserNotFound)
        {
            return false;
        }

        if (status != WindowsNativeMethods.NerrSuccess)
        {
            throw new Win32Exception(unchecked((int)status), $"NetUserGetInfo failed for '{accountName}'.");
        }

        try
        {
            var info = Marshal.PtrToStructure<WindowsNativeMethods.UserInfo1>(bufPtr);
            comment = info.Comment;
            return true;
        }
        finally
        {
            _ = WindowsNativeMethods.NetApiBufferFree(bufPtr);
        }
    }

    private static void AddToRemoteDesktopUsers(string accountName)
    {
        string groupName = ResolveGroupNameBySid(AccountOwnershipGuard.RemoteDesktopUsersSid);
        var member = new WindowsNativeMethods.LocalGroupMembersInfo3 { DomainAndName = accountName };
        uint status = WindowsNativeMethods.NetLocalGroupAddMembers(null, groupName, 3, ref member, 1);
        if (status != WindowsNativeMethods.NerrSuccess && status != WindowsNativeMethods.ErrorMemberInAlias)
        {
            throw new Win32Exception(unchecked((int)status), $"NetLocalGroupAddMembers failed adding '{accountName}' to '{groupName}'.");
        }
    }

    private static string ResolveGroupNameBySid(string sidString)
    {
        if (!WindowsNativeMethods.ConvertStringSidToSidW(sidString, out IntPtr sid))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"ConvertStringSidToSidW failed for '{sidString}'.");
        }

        try
        {
            uint nameLen = 256;
            uint domainLen = 256;
            char[] name = new char[nameLen];
            char[] domain = new char[domainLen];

            if (!WindowsNativeMethods.LookupAccountSidW(null, sid, name, ref nameLen, domain, ref domainLen, out _))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"LookupAccountSidW failed for '{sidString}'.");
            }

            return new string(name, 0, checked((int)nameLen));
        }
        finally
        {
            WindowsNativeMethods.LocalFree(sid);
        }
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WindowsAccountManager requires Windows 11.");
        }
    }
}
