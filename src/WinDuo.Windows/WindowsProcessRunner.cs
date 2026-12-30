using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using WinDuo.Core.Abstractions;
using WinDuo.Windows.Native;

namespace WinDuo.Windows;

/// <summary>
/// Windows implementation of <see cref="IProcessRunner"/>.
/// Launches session-0 helpers (SlimFreeRDP) with hidden window and stdin piping, and launches
/// interactive session processes (Sunshine) via <c>WTSQueryUserToken</c> + <c>CreateProcessAsUserW</c>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsProcessRunner : IProcessRunner
{
    public async Task<ManagedProcessHandle> StartAsync(ManagedProcessSpec spec, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        if (spec.TargetWindowsSessionId is int sessionId && sessionId > 0)
        {
            return StartInWindowsSession(spec, sessionId);
        }

        var psi = new ProcessStartInfo
        {
            FileName = spec.ExecutablePath,
            WorkingDirectory = spec.WorkingDirectory ?? string.Empty,
            UseShellExecute = false,
            CreateNoWindow = spec.RunHidden,
            RedirectStandardInput = spec.StandardInput is not null,
            RedirectStandardOutput = false,
            RedirectStandardError = false
        };

        foreach (string arg in spec.Arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        if (spec.EnvironmentVariables is not null)
        {
            foreach (var (k, v) in spec.EnvironmentVariables)
            {
                psi.Environment[k] = v;
            }
        }

        var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start '{spec.ExecutablePath}'.");

        if (spec.ProcessorAffinityMask is long mask && mask > 0)
        {
            process.ProcessorAffinity = checked((IntPtr)mask);
        }

        if (spec.StandardInput is not null)
        {
            await process.StandardInput.WriteAsync(spec.StandardInput.Reveal().AsMemory(), cancellationToken);
            await process.StandardInput.FlushAsync(cancellationToken);
            process.StandardInput.Close();
        }

        return new ManagedProcessHandle(process.Id, spec.ExecutablePath, DateTimeOffset.UtcNow);
    }

    public Task<bool> IsRunningAsync(int processId, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        try
        {
            using var p = Process.GetProcessById(processId);
            return Task.FromResult(!p.HasExited);
        }
        catch (ArgumentException)
        {
            return Task.FromResult(false);
        }
    }

    public async Task StopAsync(int processId, TimeSpan gracefulTimeout, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited)
            {
                return;
            }

            try
            {
                process.CloseMainWindow();
            }
            catch (InvalidOperationException)
            {
                // Headless process without a message loop.
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(gracefulTimeout);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (ArgumentException)
        {
            // Already exited.
        }
    }

    private static ManagedProcessHandle StartInWindowsSession(ManagedProcessSpec spec, int sessionId)
    {
        if (!WindowsNativeMethods.WTSQueryUserToken(sessionId, out IntPtr userToken))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"WTSQueryUserToken failed for session {sessionId}. Service must run as SYSTEM.");
        }

        IntPtr primaryToken = IntPtr.Zero;
        try
        {
            if (!WindowsNativeMethods.DuplicateTokenEx(
                    userToken,
                    WindowsNativeMethods.MaximumAllowed,
                    IntPtr.Zero,
                    WindowsNativeMethods.SecurityImpersonation,
                    WindowsNativeMethods.TokenPrimary,
                    out primaryToken))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "DuplicateTokenEx failed.");
            }

            var startupInfo = new WindowsNativeMethods.StartupInfo
            {
                Cb = Marshal.SizeOf<WindowsNativeMethods.StartupInfo>(),
                Desktop = @"winsta0\default"
            };

            string commandLine = BuildCommandLine(spec.ExecutablePath, spec.Arguments);
            uint flags = WindowsNativeMethods.CreateUnicodeEnvironment | (spec.RunHidden ? WindowsNativeMethods.CreateNoWindow : 0);

            if (!WindowsNativeMethods.CreateProcessAsUserW(
                    primaryToken,
                    spec.ExecutablePath,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    inheritHandles: false,
                    flags,
                    IntPtr.Zero,
                    spec.WorkingDirectory,
                    ref startupInfo,
                    out var procInfo))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateProcessAsUserW failed for '{spec.ExecutablePath}' in session {sessionId}.");
            }

            try
            {
                if (spec.ProcessorAffinityMask is long mask && mask > 0)
                {
                    using var p = Process.GetProcessById(procInfo.ProcessId);
                    p.ProcessorAffinity = checked((IntPtr)mask);
                }

                return new ManagedProcessHandle(procInfo.ProcessId, spec.ExecutablePath, DateTimeOffset.UtcNow);
            }
            finally
            {
                WindowsNativeMethods.CloseHandle(procInfo.ThreadHandle);
                WindowsNativeMethods.CloseHandle(procInfo.ProcessHandle);
            }
        }
        finally
        {
            if (primaryToken != IntPtr.Zero)
            {
                WindowsNativeMethods.CloseHandle(primaryToken);
            }

            WindowsNativeMethods.CloseHandle(userToken);
        }
    }

    private static string BuildCommandLine(string executablePath, IReadOnlyList<string> arguments)
    {
        var sb = new StringBuilder();
        sb.Append('"').Append(executablePath).Append('"');
        foreach (string arg in arguments)
        {
            sb.Append(' ');
            if (arg.Contains(' ', StringComparison.Ordinal))
            {
                sb.Append('"').Append(arg).Append('"');
            }
            else
            {
                sb.Append(arg);
            }
        }

        return sb.ToString();
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WindowsProcessRunner requires Windows 11.");
        }
    }
}
