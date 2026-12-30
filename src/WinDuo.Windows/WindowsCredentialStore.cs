using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using WinDuo.Core.Abstractions;
using WinDuo.Windows.Native;

namespace WinDuo.Windows;

/// <summary>
/// Generates and stores per-instance <c>winduo-*</c> passwords encrypted with Windows DPAPI
/// (<c>CRYPTPROTECT_LOCAL_MACHINE</c>). Plaintext passwords are never written to disk or logs.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsCredentialStore(string credentialsDirectory) : ICredentialStore
{
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%^&*-_";

    public async Task<SensitiveString> GetOrCreatePasswordAsync(string accountName, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        ArgumentException.ThrowIfNullOrWhiteSpace(accountName);
        Directory.CreateDirectory(credentialsDirectory);

        string blobPath = GetBlobPath(accountName);
        if (File.Exists(blobPath))
        {
            byte[] encrypted = await File.ReadAllBytesAsync(blobPath, cancellationToken);
            return new SensitiveString(Unprotect(encrypted));
        }

        string generated = GeneratePassword(24);
        byte[] protectedBytes = Protect(generated);
        await File.WriteAllBytesAsync(blobPath, protectedBytes, cancellationToken);
        return new SensitiveString(generated);
    }

    public Task DeleteAsync(string accountName, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        string blobPath = GetBlobPath(accountName);
        if (File.Exists(blobPath))
        {
            File.Delete(blobPath);
        }

        return Task.CompletedTask;
    }

    private string GetBlobPath(string accountName)
    {
        string safe = string.Concat(accountName.Where(c => char.IsLetterOrDigit(c) || c == '-'));
        return Path.Combine(credentialsDirectory, $"{safe}.dpapi");
    }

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

    private static byte[] Protect(string plaintext)
    {
        byte[] raw = Encoding.UTF8.GetBytes(plaintext);
        var input = new WindowsNativeMethods.DataBlob { Size = raw.Length, Data = Marshal.AllocHGlobal(raw.Length) };
        try
        {
            Marshal.Copy(raw, 0, input.Data, raw.Length);
            if (!WindowsNativeMethods.CryptProtectData(
                    ref input,
                    "WinDuo instance credential",
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    WindowsNativeMethods.CryptProtectLocalMachine,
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
        }
    }

    private static string Unprotect(byte[] encrypted)
    {
        var input = new WindowsNativeMethods.DataBlob { Size = encrypted.Length, Data = Marshal.AllocHGlobal(encrypted.Length) };
        try
        {
            Marshal.Copy(encrypted, 0, input.Data, encrypted.Length);
            if (!WindowsNativeMethods.CryptUnprotectData(
                    ref input,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    WindowsNativeMethods.CryptProtectLocalMachine,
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
