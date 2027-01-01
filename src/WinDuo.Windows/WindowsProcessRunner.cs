using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Platform;
using WinDuo.Windows.Native;

namespace WinDuo.Windows;

/// <summary>
/// Windows implementation of <see cref="IProcessRunner"/>.
/// Launches session-0 helpers (SlimFreeRDP) with hidden window and stdin piping, and launches
/// interactive session processes (Sunshine) via <c>WTSQueryUserToken</c> + <c>CreateEnvironmentBlock</c>
/// + <c>CreateProcessAsUserW</c>. Fails loudly for unsupported cross-session options rather than
/// silently ignoring them.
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

        DateTimeOffset startedAt = TryReadStartTimeUtc(process) ?? DateTimeOffset.UtcNow;
        int? trackedSessionId = spec.TargetWindowsSessionId;
        if (WindowsNativeMethods.ProcessIdToSessionId(unchecked((uint)process.Id), out uint actualSid))
        {
            trackedSessionId = checked((int)actualSid);
        }

        return new ManagedProcessHandle(process.Id, spec.ExecutablePath, startedAt, trackedSessionId);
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

    public async Task<ProcessStopOutcome> StopVerifiedAsync(
        ManagedProcessHandle expectedProcess,
        TimeSpan gracefulTimeout,
        CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        ArgumentNullException.ThrowIfNull(expectedProcess);

        if (expectedProcess.ProcessId <= 0)
        {
            return ProcessStopOutcome.RefusedOwnershipMismatch;
        }

        try
        {
            using var process = Process.GetProcessById(expectedProcess.ProcessId);
            if (process.HasExited)
            {
                return ProcessStopOutcome.AlreadyExited;
            }

            if (expectedProcess.WindowsSessionId is int expectedSid)
            {
                if (!WindowsNativeMethods.ProcessIdToSessionId(unchecked((uint)expectedProcess.ProcessId), out uint actualSid) ||
                    actualSid != (uint)expectedSid)
                {
                    return ProcessStopOutcome.RefusedOwnershipMismatch;
                }
            }

            string expectedName = Path.GetFileNameWithoutExtension(expectedProcess.ExecutablePath);
            if (!string.IsNullOrWhiteSpace(expectedName) &&
                !string.Equals(process.ProcessName, expectedName, StringComparison.OrdinalIgnoreCase))
            {
                return ProcessStopOutcome.RefusedOwnershipMismatch;
            }

            DateTimeOffset? actualStart = TryReadStartTimeUtc(process);
            if (actualStart is DateTimeOffset start &&
                expectedProcess.StartedAtUtc != DateTimeOffset.UnixEpoch &&
                Math.Abs((start - expectedProcess.StartedAtUtc).TotalSeconds) > 2.0)
            {
                return ProcessStopOutcome.RefusedOwnershipMismatch;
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

            return ProcessStopOutcome.Stopped;
        }
        catch (ArgumentException)
        {
            return ProcessStopOutcome.AlreadyExited;
        }
    }

    private static DateTimeOffset? TryReadStartTimeUtc(Process process)
    {
        try
        {
            return new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    private static ManagedProcessHandle StartInWindowsSession(ManagedProcessSpec spec, int sessionId)
    {
        if (spec.StandardInput is not null)
        {
            throw new NotSupportedException(
                "StandardInput redirection is not supported when launching a process in another Windows session via CreateProcessAsUserW.");
        }

        if (spec.EnvironmentVariables is { Count: > 0 })
        {
            WindowsEnvironmentBlockBuilder.ValidateOverrides(spec.EnvironmentVariables);
        }

        if (!WindowsNativeMethods.WTSQueryUserToken(sessionId, out IntPtr userToken))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"WTSQueryUserToken failed for session {sessionId}. Service must run as SYSTEM.");
        }

        IntPtr primaryToken = IntPtr.Zero;
        IntPtr environmentBlock = IntPtr.Zero;
        GCHandle mergedEnvironmentPin = default;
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

            if (!WindowsNativeMethods.CreateEnvironmentBlock(out environmentBlock, primaryToken, inherit: false))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateEnvironmentBlock failed for session {sessionId}.");
            }

            IntPtr effectiveEnvironment = environmentBlock;
            if (spec.EnvironmentVariables is { Count: > 0 })
            {
                char[] rawUserBlock = ReadUnicodeEnvironmentBlock(environmentBlock);
                var baseEnvironment = WindowsEnvironmentBlockBuilder.ParseBlock(rawUserBlock);
                char[] mergedChars = WindowsEnvironmentBlockBuilder.BuildUnicodeBlockChars(
                    baseEnvironment,
                    spec.EnvironmentVariables);
                mergedEnvironmentPin = GCHandle.Alloc(mergedChars, GCHandleType.Pinned);
                effectiveEnvironment = mergedEnvironmentPin.AddrOfPinnedObject();
            }

            var startupInfo = new WindowsNativeMethods.StartupInfo
            {
                Cb = Marshal.SizeOf<WindowsNativeMethods.StartupInfo>(),
                Desktop = @"winsta0\default"
            };

            string commandLine = WindowsCommandLineBuilder.Build(spec.ExecutablePath, spec.Arguments);
            uint flags = WindowsNativeMethods.CreateUnicodeEnvironment | (spec.RunHidden ? WindowsNativeMethods.CreateNoWindow : 0);

            if (!WindowsNativeMethods.CreateProcessAsUserW(
                    primaryToken,
                    spec.ExecutablePath,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    inheritHandles: false,
                    flags,
                    effectiveEnvironment,
                    spec.WorkingDirectory,
                    ref startupInfo,
                    out var procInfo))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateProcessAsUserW failed for '{spec.ExecutablePath}' in session {sessionId}.");
            }

            try
            {
                DateTimeOffset startedAt = DateTimeOffset.UtcNow;
                using (var p = Process.GetProcessById(procInfo.ProcessId))
                {
                    startedAt = TryReadStartTimeUtc(p) ?? startedAt;
                    if (spec.ProcessorAffinityMask is long mask && mask > 0)
                    {
                        p.ProcessorAffinity = checked((IntPtr)mask);
                    }
                }

                return new ManagedProcessHandle(procInfo.ProcessId, spec.ExecutablePath, startedAt, sessionId);
            }
            finally
            {
                WindowsNativeMethods.CloseHandle(procInfo.ThreadHandle);
                WindowsNativeMethods.CloseHandle(procInfo.ProcessHandle);
            }
        }
        finally
        {
            if (mergedEnvironmentPin.IsAllocated)
            {
                mergedEnvironmentPin.Free();
            }

            if (environmentBlock != IntPtr.Zero)
            {
                WindowsNativeMethods.DestroyEnvironmentBlock(environmentBlock);
            }

            if (primaryToken != IntPtr.Zero)
            {
                WindowsNativeMethods.CloseHandle(primaryToken);
            }

            WindowsNativeMethods.CloseHandle(userToken);
        }
    }

    private static char[] ReadUnicodeEnvironmentBlock(IntPtr environmentBlock)
    {
        const int maxChars = 512 * 1024;
        var chars = new List<char>(1024);

        for (int i = 0; i < maxChars; i++)
        {
            char c = unchecked((char)Marshal.ReadInt16(environmentBlock, i * sizeof(char)));
            chars.Add(c);
            if (c == '\0' && (i == 0 || chars[i - 1] == '\0'))
            {
                if (i == 0)
                {
                    chars.Add('\0');
                }

                break;
            }
        }

        return [.. chars];
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WindowsProcessRunner requires Windows 11.");
        }
    }
}
