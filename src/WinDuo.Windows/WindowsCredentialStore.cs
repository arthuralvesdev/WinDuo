using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Core.Services;
using WinDuo.Windows.Native;

namespace WinDuo.Windows;

/// <summary>
/// Generates and stores per-instance <c>winduo-*</c> passwords encrypted with Windows DPAPI
/// using current-user scope (so when <c>WinDuoService</c> runs as <c>SYSTEM</c>, only <c>SYSTEM</c>
/// can decrypt), per-account optional entropy, and a fail-closed protected DACL restricting the
/// credentials directory to <c>SYSTEM</c> and <c>Administrators</c>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsCredentialStore(string credentialsDirectory) : ICredentialStore
{
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%^&*-_";

    public async Task<SensitiveString> GetOrCreatePasswordAsync(string accountName, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        var instance = InstanceName.Parse(accountName);
        EnsureRestrictedDirectory();

        byte[] entropy = AccountOwnershipGuard.DeriveCredentialEntropy(instance.Value);
        string blobPath = GetBlobPath(instance);
        if (File.Exists(blobPath))
        {
            byte[] encrypted = await File.ReadAllBytesAsync(blobPath, cancellationToken);
            return new SensitiveString(Unprotect(encrypted, entropy));
        }

        string generated = GeneratePassword(24);
        byte[] protectedBytes = Protect(generated, entropy);
        await File.WriteAllBytesAsync(blobPath, protectedBytes, cancellationToken);
        return new SensitiveString(generated);
    }

    public Task DeleteAsync(string accountName, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        var instance = InstanceName.Parse(accountName);
        string blobPath = GetBlobPath(instance);
        if (File.Exists(blobPath))
        {
            File.Delete(blobPath);
        }

        return Task.CompletedTask;
    }

    private void EnsureRestrictedDirectory()
    {
        Directory.CreateDirectory(credentialsDirectory);

        if (!WindowsNativeMethods.ConvertStringSecurityDescriptorToSecurityDescriptorW(
                AccountOwnershipGuard.CredentialDirectorySddl,
                WindowsNativeMethods.SddlRevision1,
                out IntPtr sd,
                out _))
        {
            throw new Win32Exception(
                Marshal.GetLastWin32Error(),
                "Failed to build protected DACL for credentials directory; refusing to write credentials.");
        }

        try
        {
            if (!WindowsNativeMethods.GetSecurityDescriptorDacl(sd, out bool present, out IntPtr dacl, out _) || !present)
            {
                throw new InvalidOperationException("Built security descriptor has no DACL; refusing to write credentials.");
            }

            uint result = WindowsNativeMethods.SetNamedSecurityInfoW(
                credentialsDirectory,
                WindowsNativeMethods.SeFileObject,
                WindowsNativeMethods.DaclSecurityInformation | WindowsNativeMethods.ProtectedDaclSecurityInformation,
                IntPtr.Zero,
                IntPtr.Zero,
                dacl,
                IntPtr.Zero);

            if (result != 0)
            {
                throw new Win32Exception(
                    unchecked((int)result),
                    $"Failed to apply SYSTEM/Administrators-only ACL to '{credentialsDirectory}'; refusing to write credentials.");
            }
        }
        finally
        {
            WindowsNativeMethods.LocalFree(sd);
        }
    }

    private string GetBlobPath(InstanceName instance) =>
        Path.Combine(credentialsDirectory, $"{instance.Value}.dpapi");

    private static string GeneratePassword(int length)
    {
        Span<byte> random = stackalloc byte[length];
        RandomNumberGenerator.Fill(random);
        var chars = new char[length];
        for (int i = 0; i < length; i++)
        {
            chars[i] = Alphabet[random[i] % Alphabet.Length];
        }

        return new string(chars);
    }

    private static byte[] Protect(string plaintext, byte[] entropy)
    {
        byte[] raw = Encoding.UTF8.GetBytes(plaintext);
        var input = new WindowsNativeMethods.DataBlob { Size = raw.Length, Data = Marshal.AllocHGlobal(raw.Length) };
        var entropyBlob = new WindowsNativeMethods.DataBlob { Size = entropy.Length, Data = Marshal.AllocHGlobal(entropy.Length) };
        try
        {
            Marshal.Copy(raw, 0, input.Data, raw.Length);
            Marshal.Copy(entropy, 0, entropyBlob.Data, entropy.Length);

            // flags = 0 -> current-user DPAPI scope (SYSTEM when running as WinDuoService).
            if (!WindowsNativeMethods.CryptProtectData(
                    ref input,
                    "WinDuo instance credential",
                    ref entropyBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    flags: 0,
                    out var output))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "DPAPI CryptProtectData failed.");
            }

            try
            {
                byte[] result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally
            {
                WindowsNativeMethods.LocalFree(output.Data);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
            Marshal.FreeHGlobal(input.Data);
            Marshal.FreeHGlobal(entropyBlob.Data);
        }
    }

    private static string Unprotect(byte[] encrypted, byte[] entropy)
    {
        var input = new WindowsNativeMethods.DataBlob { Size = encrypted.Length, Data = Marshal.AllocHGlobal(encrypted.Length) };
        var entropyBlob = new WindowsNativeMethods.DataBlob { Size = entropy.Length, Data = Marshal.AllocHGlobal(entropy.Length) };
        try
        {
            Marshal.Copy(encrypted, 0, input.Data, encrypted.Length);
            Marshal.Copy(entropy, 0, entropyBlob.Data, entropy.Length);

            if (!WindowsNativeMethods.CryptUnprotectData(
                    ref input,
                    IntPtr.Zero,
                    ref entropyBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    flags: 0,
                    out var output))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "DPAPI CryptUnprotectData failed.");
            }

            try
            {
                byte[] raw = new byte[output.Size];
                Marshal.Copy(output.Data, raw, 0, output.Size);
                try
                {
                    return Encoding.UTF8.GetString(raw);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(raw);
                }
            }
            finally
            {
                WindowsNativeMethods.LocalFree(output.Data);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(input.Data);
            Marshal.FreeHGlobal(entropyBlob.Data);
        }
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WindowsCredentialStore requires Windows DPAPI.");
        }
    }
}
