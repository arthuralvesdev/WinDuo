# WinDuo implementation status

Last updated: 2027-01-01. Development machine: CachyOS (Linux), .NET SDK 11.0.101.
No part of WinDuo has been run on Windows yet.

## Validation categories

Every item below sits in exactly one category:

| Code | Meaning |
|---|---|
| **[L] Tested on CachyOS** | Implemented, and automated tests ran and passed on Linux. Only covers logic that is OS-independent. |
| **[W] Not executable on Linux** | Implemented against Windows APIs/tools. Compiles on Linux (where it is C#), but has never been run. |
| **[S] Simulated / mocked** | Behaviour exercised only through test doubles or simulations. Says nothing about real Windows behaviour. |
| **[V] Awaiting Windows 11 validation** | Needs a real Windows 11 host to be confirmed. See [docs/windows/VALIDATION-CHECKLIST.md](windows/VALIDATION-CHECKLIST.md). |

An item can be [L] for its logic and still [V] for its real-world effect; both are listed.

## Milestones

| Milestone | State |
|---|---|
| W1 Project foundation | Done on Linux; Windows validation [V] pending |
| W2 Single-session PoC (orchestration side) | Orchestration, adapters, and Windows validation kit ready; real Windows PoC [V] pending |
| W3 Service and CLI | Complete on Linux (including real named-pipe IPC tests and connect-error differentiation); Windows service, pipe ACL, `WaitNamedPipeW` probe & platform APIs [W]/[V] pending |
| W4 WinDuo Doctor | Engine, cross-platform checks, `Unknown` handling, `HostProbeInterpreter`, `fSingleSessionPerUser` check, and native Windows DXGI/SetupAPI/DisplayConfig/CoreAudio/Event Log/registry probes (`#2`, `#15`) implemented; interpretation [L] tested, native Windows probes [W]/[V] pending |
| W5 GPU watchdog and recovery | Watchdog engine (release-and-rearm reconnection, per-instance serialization, verified PID ownership across all stop paths, keyed compensation replacement), health evaluator, ownership guard, recovery state machine, PDH/Sunshine telemetry parsers + assembler (`#3`), and simulated failure tests [L]/[S] complete; `WindowsGpuMonitor` (`WindowsPdhGpuProbe` + `SunshineLogFileClientProbe` + `ProcessIdToSessionId` guard) & `WindowsProcessRunner.StopVerifiedAsync` [W]/[V] pending |
| W6 Controller isolation and multi-Steam | Not started |
| W7 Manager and IDD study | Not started |

## Explicitly NOT implemented yet on Windows

To avoid any false success in production, the following return explicit `NotImplemented` / `Unknown` (`null`) states or throw `NotSupportedException` instead of pretending to succeed:

1. **Per-session CoreAudio / virtual audio sink routing** (`WindowsAudioSessionRouter.EstablishAsync`): returns `AudioRoutingStatus.NotImplemented` and logs a warning in `AudioSessionHook`. Audio currently relies on SlimFreeRDP `/audio-mode:redirect`.
2. **Cross-session custom `EnvironmentVariables` overrides and `StandardInput` redirection** in `WindowsProcessRunner`: throws `NotSupportedException` instead of silently ignoring them. Standard user environment is loaded via `CreateEnvironmentBlock`.
3. **Capture-stalled / black-frame live frame probe** (`GpuSessionTelemetry.CaptureStalledOrBlackFrame`): remains `null` in `SunshineLogFileClientProbe` / `WindowsGpuMonitor` because no reliable OS-level frame-stall source is wired yet (`#3`). Any PDH GPU or Sunshine log probe that fails to read also stays `null` (never invented zeros or booleans).
4. **In-session undocumented `DisplayConfigSetDeviceInfo` (`-4`) live DPI repaint** (`#4`): `WindowsSessionPlatform.NormalizeDpiAsync` normalizes per-user DPI strictly inside `HKU\<SID>` for `winduo-*` sessions with mandatory read-back verification (plus SlimFreeRDP `/scale-desktop:100`), avoiding undocumented APIs; live visual effect on Windows 11 is `[W]`/`[V]`.

## Components

| Component | Category | Notes |
|---|---|---|
| `InstanceName` (`winduo-*` validation, SAM 20-char limit) | [L] | `InstanceNameTests` |
| `PortAllocator` (127.0.0.2+, Sunshine port families) | [L] | `PortAllocatorTests`. Real binding of Sunshine to a loopback alias is [V]. |
| `JsonConfigurationStore` | [L] | Atomic write via temp file + move. |
| `DpiNormalizationPolicy` & `SessionDpiNormalizer` (#4, #154 guard) | [L] decision logic / [W]/[V] effect | Enforces `winduo-*`-only scope (refuses session 0 / primary user), writes `HKU\<SID>` DPI values, and requires read-back confirmation before returning `Applied`. |
| `MultiRdpPreflightPolicy` & TermWrap scripts (#15) | [L] policy / [W]/[V] scripts | Blocks `winduo start` when RDP/TermService/TermWrap/`fSingleSessionPerUser`/offset is missing or incompatible; `scripts/install-termwrap.ps1` & `scripts/rollback-termwrap.ps1` provide SHA-256 verification, backup, and rollback. |
| `UacAndLockPolicyGuard` (#101 guard) | [L] decision logic / [V] effect | Desktop-state detection beyond WTS connect state (lock/secure desktop) is [V]. |
| `AccountOwnershipGuard` & `WindowsCommandLineBuilder` | [L] | Refuses accounts without `[WinDuo-Managed]` marker; derives per-account SHA-256 DPAPI entropy; escapes Windows command lines per `CommandLineToArgvW`. |
| Session orchestrator and rollback | [L] / [S] | Linux unit tests exercise lifecycle, account provisioning hook, DPI unknown/unimplemented states, compensation, and failure paths using test doubles. |
| SlimFreeRDP & Sunshine adapters | [L] / [V] | Launch arguments and `sunshine.conf` generation tested on Linux; real executables and `/from-stdin:force` need [V]. |
| `WinDuo.Windows` (`WindowsSessionPlatform`, `WindowsProcessRunner`, `WindowsCredentialStore`, `WindowsAccountManager`, `WindowsPipeServerFactory`, `WindowsPipeEndpointProbe`, `WindowsHostProbe`, `WindowsHardwareProbes`, `WindowsPdhGpuProbe`, `WindowsAudioSessionRouter`, `WindowsProfileIsolationManager`, `WindowsGpuMonitor`) | [W] / [V] | Compiles cleanly with `[SupportedOSPlatform("windows")]` and 0 warnings; never executed on Windows 11. DPAPI uses current-user scope (`SYSTEM`), per-account entropy, and fail-closed `SYSTEM`/`Administrators`-only SDDL DACL; control pipe uses `CreateNamedPipeW` with SID SDDL + `PIPE_REJECT_REMOTE_CLIENTS` and `WaitNamedPipeW` probing; `WindowsHostProbe` probes DXGI/SetupAPI GPUs, DisplayConfig monitors, CoreAudio endpoints, Event Log TermWrap offset, `TermService` SCM, and `fSingleSessionPerUser` (returning `null`/Unknown on failure); `WindowsGpuMonitor` samples PDH GPU/VRAM/encoder + Sunshine log client state with `ProcessIdToSessionId` verification; `WindowsSessionPlatform.NormalizeDpiAsync` writes `HKU\<SID>` DPI strictly for `winduo-*` sessions with read-back verification. |
| Named-pipe IPC (`WinDuoIpcServer`, `WinDuoIpcClient`, `IpcFraming`, `CrossPlatformPipeEndpointProbe`) | [L] / [W] / [V] | Versioned length-prefixed JSON protocol (256 KiB cap, separated timeouts: connect 3s / I/O 10s / quick 15s / long 120s, zero passwords, continuous listener pre-allocation, log truncation to newest fitting events, Win32/IO backoff, exit code 3 on provably absent service, exit code 4 on unresponsive/post-connect failure, exit code 5 on access denied) tested over real named pipes on CachyOS. `config remove-profile` falls back to local editing ONLY when the service is provably absent (`NotRunning`). Windows SID ACL, `PIPE_REJECT_REMOTE_CLIENTS`, `FILE_FLAG_FIRST_PIPE_INSTANCE`, and `WaitNamedPipeW` are [W]/[V]. |
| `WinDuo.Service` & `WinDuo.Cli` | [L] / [S] / [W] | `start`/`stop`/`status`/`list`/`recover`/`logs` go exclusively over IPC (no local fallback); `config remove-profile` routes through service when running and edits locally only when service is provably absent (`NotRunning`, never on `AccessDenied` or `Unresponsive`); `config init/show/add-profile` and `doctor` stay local. `WinDuoWorker` runs `GpuWatchdogEngine` alongside the IPC server. |
| GPU Watchdog (`WatchdogOwnershipGuard`, `SessionHealthEvaluator`, `RecoveryStateMachine`, `GpuWatchdogEngine`, `PdhGpuCounterParser`, `SunshineLogTelemetryParser`, `GpuTelemetryAssembler`) | [L] / [S] / [V] | Pure OS-independent health evaluation, PDH/Sunshine telemetry parsing & assembly (`#3`), ownership guard + verified PID stop (`StopVerifiedAsync`, never terminates reused/foreign PIDs), keyed compensation replacement on streaming-host restart, per-instance serialization with `start`/`stop`/`recover`, bounded exponential-backoff recovery, `#101` lock/UAC hold, `#154` DPI drift check, and post-disconnect idle GPU release-and-rearm reconnection tested on CachyOS (`WinDuo.Watchdog.Tests`). Real Windows PDH/Sunshine telemetry and release-and-rearm effect are [W]/[V]. |
| `WinDuo.Diagnostics` (Doctor + `HostProbeInterpreter` + informational AntiCheatGuard) | [L] / [S] / [V] | Separates cross-platform, Windows-only (`Skipped` on Linux), and unprobed (`Unknown`) results; includes `#2` GPU/display/audio/TermWrap Event Log interpretation and `#15` `fSingleSessionPerUser` check. |
| Architecture boundary tests (`WinDuo.Architecture.Tests`) | [L] | Enforces layering, zero `WinDuo.TestDoubles` in `src/`, and `[SupportedOSPlatform("windows")]` on all `WinDuo.Windows` public types. |
| Windows validation kit (`docs/windows/*`, `scripts/*.ps1`) | [W] / [V] | Includes `install-termwrap.ps1` and `rollback-termwrap.ps1` (`#15`); `install-service.ps1` copies binaries to `C:\Program Files\WinDuo\Service` with restricted ACL before `New-Service`. Real execution on Windows 11 is [V]. |

## Latest Linux verification

- `dotnet build WinDuo.slnx --no-restore`: 0 warnings, 0 errors.
- `dotnet test WinDuo.slnx --no-build`: **182 tests passed** (91 Core, 11 Integrations, 28 Service/CLI/IPC, 25 Diagnostics, 23 Watchdog, 4 Architecture).
- `dotnet format WinDuo.slnx --verify-no-changes --no-restore`: 0 formatting issues.
- Orchestrator, service, CLI lifecycle, watchdog failure scenarios, and Windows-snapshot Doctor tests use explicit fakes in `tests/WinDuo.TestDoubles` and are [S].

## Regression requirements (OpenStreamMultiSeat issues)

| Issue | WinDuo safeguard | State |
|---|---|---|
| [#162](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/162) controller leaks to Steam on main user | planned W6 | Not addressed |
| [#154](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/154) black screen at 150/200% DPI | `DpiNormalizationPolicy` + `SessionDpiNormalizer` + `HKU\<SID>` DPI read/write/verify + `DOC-DPI-01` (`#4`) | Logic [L]; Windows implementation [W]; real fix [V] |
| [#101](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/101) elevated apps / lock screen | `UacAndLockPolicyGuard` + registry `DOC-UAC-01` | Logic [L]; real fix [V] |
| GPU kept allocated after Moonlight disconnect | `GpuWatchdogEngine` + `WindowsPdhGpuProbe` + `SunshineLogFileClientProbe` + `SessionHealthEvaluator` + `WatchdogOwnershipGuard` + `RecoveryStateMachine` (`#1`, `#3`) | Logic & parsers [L]/[S]; native Windows PDH/Sunshine telemetry [W]; real fix [V] |

None of these issues is "solved". They have design-level guards and diagnostic checks whose real effect needs Windows 11.
