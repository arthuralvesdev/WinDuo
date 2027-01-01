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
| W6 Controller isolation and multi-Steam | Controller ownership/routing (`ControllerOwnershipManager`, `ControllerSessionHook`, `Xbox360ControllerAdapter`, `WindowsControllerIsolationBackend` `[W]`, `#7`), `#162` leak audit, and isolated multi-session Steam planner/coordinator (`IsolatedSteamPlanner`, `IsolatedSteamCoordinator`, `#8`) complete on Linux (`[L]`/`[S]`); Windows 11 real-hardware validation `[W]`/`[V]` pending |
| W7 Manager and IDD study | `WinDuo.Manager` UI-agnostic tray/profile/CPU-affinity/GPU-selection ViewModels talking exclusively over named-pipe IPC (`#13`, `[L]`/`[S]`) and UMDF2 `IddCx` virtual display feasibility study ([docs/IDDCX-FEASIBILITY.md](IDDCX-FEASIBILITY.md), `#14`) complete; Windows 11 UI host & live validation `[V]` pending |

## Explicitly NOT implemented yet on Windows

To avoid any false success in production, the following return explicit `NotImplemented` / `Unknown` (`null`) states or throw `NotSupportedException` instead of pretending to succeed:

1. **Explicit per-session WASAPI / virtual audio sink routing** (`WindowsAudioSessionRouter.EstablishAsync` when `OutputDeviceId` is set without an `IWasapiAudioSinkProvider`): returns `AudioRoutingStatus.NotImplemented` and logs a warning in `AudioSessionHook`. Default per-session audio isolation uses native Windows RDP session redirect (`AudioRoutingStatus.RdpNativeRedirect` via SlimFreeRDP `/audio-mode:redirect`, `#6`), pending `[V]` on Windows 11.
2. **Cross-session `StandardInput` redirection** in `WindowsProcessRunner`: throws `NotSupportedException` instead of silently ignoring it. Custom `EnvironmentVariables` overrides are now merged case-insensitively with the session user's `CreateEnvironmentBlock` UTF-16 block via `WindowsEnvironmentBlockBuilder` (`#9`, `[L]` builder / `[W]`/`[V]` execution).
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
| `UacAndLockPolicyGuard` & `SecureDesktopStateInterpreter` (#5, #101 guard) | [L] decision & interpreter / [W]/[V] probe | `ISecureDesktopProbe` + `WindowsSecureDesktopProbe` (`WTSSessionInfoEx`, `consent.exe`, `OpenInputDesktop`/`GetUserObjectInformationW`) + watchdog capture pause/auto-resume without restart loops or UAC bypass. Real Windows 11 lock/UAC effect is `[W]`/`[V]`. |
| `AccountOwnershipGuard`, `WindowsCommandLineBuilder` & `WindowsEnvironmentBlockBuilder` (#9) | [L] / [W]/[V] | Refuses accounts without `[WinDuo-Managed]` marker; derives per-account SHA-256 DPAPI entropy; escapes Windows command lines per `CommandLineToArgvW`; merges case-insensitive custom UTF-16 environment blocks for cross-session `CreateProcessAsUserW` (`#9`). |
| `AudioRoutingPolicy` & `WindowsAudioSessionRouter` (#6) | [L] policy / [W]/[V] effect | Defaults to native per-session RDP audio isolation (`RdpNativeRedirect` via `/audio-mode:redirect`) with optional `IWasapiAudioSinkProvider` extension point (honest `NotImplemented` when explicit `OutputDeviceId` has no provider). |
| `ControllerOwnershipManager`, `Xbox360ControllerAdapter` & `WindowsControllerIsolationBackend` (#7, #162) | [L] / [S] / [W]/[V] | Enforces per-instance `SessionId` and physical controller ownership, conflict prevention, disconnect/reconnect without session restart, Xbox 360 (`x360`) profile, and `#162` leak audit (`WinDuo.Controllers.Tests`). Real Windows HID isolation is `[W]`/`[V]`. |
| `IsolatedSteamPlanner` & `IsolatedSteamCoordinator` (#8) | [L] / [S] / [V] | Plans and launches isolated multi-session Steam instances with per-user userdata/config/shader-cache/temp directories, dedicated or shared read-only library modes, independent process teardown, and strictly informational `AntiCheatGuard`. Real Windows 11 dual-Steam validation is `[V]`. |
| `WinDuo.Manager` (`TrayManagerViewModel`, `ProfileEditorViewModel`, `CpuAffinityHelper`, `GpuSelectionHelper`) (#13) | [L] / [S] / [V] | UI-agnostic tray status, start/stop/recover commands, client profile validation, CPU affinity partitioning, and GPU selection talking exclusively over the service named pipe (`WinDuo.Manager.Tests`). Architecture tests enforce `WinDuo.Manager` references only `WinDuo.Core`. |
| `docs/IDDCX-FEASIBILITY.md` (#14) | [L] study complete | Compares native RDP session display vs custom UMDF2 `IddCx` driver, EV/Attestation/WHQL signing, maintenance, cost/effort, explicitly rejecting kernel modifications and BYOVD; recommends deferring custom `IddCx` until after W1–W6 Windows validation. |
| Session orchestrator and rollback | [L] / [S] | Linux unit tests exercise lifecycle, account provisioning hook, DPI unknown/unimplemented states, compensation, and failure paths using test doubles. |
| SlimFreeRDP & Sunshine adapters | [L] / [V] | Launch arguments and `sunshine.conf` generation tested on Linux; real executables and `/from-stdin:force` need [V]. |
| `WinDuo.Windows` (`WindowsSessionPlatform`, `WindowsSecureDesktopProbe`, `WindowsProcessRunner`, `WindowsCredentialStore`, `WindowsAccountManager`, `WindowsPipeServerFactory`, `WindowsPipeEndpointProbe`, `WindowsHostProbe`, `WindowsHardwareProbes`, `WindowsPdhGpuProbe`, `WindowsAudioSessionRouter`, `WindowsProfileIsolationManager`, `WindowsControllerIsolationBackend`, `WindowsGpuMonitor`) | [W] / [V] | Compiles cleanly with `[SupportedOSPlatform("windows")]` and 0 warnings; never executed on Windows 11. Includes `#5` WTS/Secure Desktop probe, `#6` native RDP audio + WASAPI extension point, `#7` controller isolation audit/adapter, `#9` cross-session environment block merging, DPAPI user-scope + entropy + SDDL, SID-restricted named pipes, DXGI/DisplayConfig/CoreAudio/TermWrap probes, PDH/Sunshine GPU telemetry, and scoped `HKU\<SID>` DPI normalization. |
| Named-pipe IPC (`WinDuoIpcServer`, `WinDuoIpcClient`, `IpcFraming`, `CrossPlatformPipeEndpointProbe`) | [L] / [W] / [V] | Versioned length-prefixed JSON protocol (256 KiB cap, separated timeouts: connect 3s / I/O 10s / quick 15s / long 120s, zero passwords, continuous listener pre-allocation, log truncation to newest fitting events, Win32/IO backoff, exit code 3 on provably absent service, exit code 4 on unresponsive/post-connect failure, exit code 5 on access denied) tested over real named pipes on CachyOS. `config remove-profile` falls back to local editing ONLY when the service is provably absent (`NotRunning`). Windows SID ACL, `PIPE_REJECT_REMOTE_CLIENTS`, `FILE_FLAG_FIRST_PIPE_INSTANCE`, and `WaitNamedPipeW` are [W]/[V]. |
| `WinDuo.Service` & `WinDuo.Cli` | [L] / [S] / [W] | `start`/`stop`/`status`/`list`/`recover`/`logs` go exclusively over IPC (no local fallback); `config remove-profile` routes through service when running and edits locally only when service is provably absent (`NotRunning`, never on `AccessDenied` or `Unresponsive`); `config init/show/add-profile` and `doctor` stay local. `WinDuoWorker` runs `GpuWatchdogEngine` alongside the IPC server. |
| GPU Watchdog (`WatchdogOwnershipGuard`, `SessionHealthEvaluator`, `RecoveryStateMachine`, `GpuWatchdogEngine`, `PdhGpuCounterParser`, `SunshineLogTelemetryParser`, `GpuTelemetryAssembler`) | [L] / [S] / [V] | Pure OS-independent health evaluation, PDH/Sunshine telemetry parsing & assembly (`#3`), ownership guard + verified PID stop (`StopVerifiedAsync`, never terminates reused/foreign PIDs), keyed compensation replacement on streaming-host restart, per-instance serialization with `start`/`stop`/`recover`, bounded exponential-backoff recovery, `#101` lock/UAC hold, `#154` DPI drift check, and post-disconnect idle GPU release-and-rearm reconnection tested on CachyOS (`WinDuo.Watchdog.Tests`). Real Windows PDH/Sunshine telemetry and release-and-rearm effect are [W]/[V]. |
| `WinDuo.Diagnostics` (Doctor + `HostProbeInterpreter` + informational AntiCheatGuard) | [L] / [S] / [V] | Separates cross-platform, Windows-only (`Skipped` on Linux), and unprobed (`Unknown`) results; includes `#2` GPU/display/audio/TermWrap Event Log interpretation and `#15` `fSingleSessionPerUser` check. |
| Architecture boundary tests (`WinDuo.Architecture.Tests`) | [L] | Enforces layering, zero `WinDuo.TestDoubles` in `src/`, and `[SupportedOSPlatform("windows")]` on all `WinDuo.Windows` public types. |
| Windows validation kit (`docs/windows/*`, `scripts/*.ps1`) | [W] / [V] | Includes `install-termwrap.ps1` and `rollback-termwrap.ps1` (`#15`); `install-service.ps1` copies binaries to `C:\Program Files\WinDuo\Service` with restricted ACL before `New-Service`. Real execution on Windows 11 is [V]. |

## Latest Linux verification

- `dotnet build WinDuo.slnx --no-restore`: 0 warnings, 0 errors.
- `dotnet test WinDuo.slnx --no-build`: **218 tests passed** (106 Core, 17 Integrations, 30 Service/CLI/IPC, 25 Diagnostics, 23 Watchdog, 6 Controllers, 6 Manager, 5 Architecture).
- `dotnet format WinDuo.slnx --verify-no-changes --no-restore`: 0 formatting issues.
- Orchestrator, service, CLI lifecycle, watchdog failure scenarios, and Windows-snapshot Doctor tests use explicit fakes in `tests/WinDuo.TestDoubles` and are [S].

## Regression requirements (OpenStreamMultiSeat issues)

| Issue | WinDuo safeguard | State |
|---|---|---|
| [#162](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/162) controller leaks to Steam on main user | `ControllerOwnershipManager` + `Xbox360ControllerAdapter` + `WindowsControllerIsolationBackend` + `IsolatedSteamPlanner` (`#7`, `#8`) | Logic & audit [L]/[S]; Windows backend [W]; real fix [V] |
| [#154](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/154) black screen at 150/200% DPI | `DpiNormalizationPolicy` + `SessionDpiNormalizer` + `HKU\<SID>` DPI read/write/verify + `DOC-DPI-01` (`#4`) | Logic [L]; Windows implementation [W]; real fix [V] |
| [#101](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/101) elevated apps / lock screen | `UacAndLockPolicyGuard` + `ISecureDesktopProbe` + `WindowsSecureDesktopProbe` + watchdog pause/resume + `DOC-UAC-01` (`#5`) | Logic [L]/[S]; Windows probe [W]; real fix [V] |
| GPU kept allocated after Moonlight disconnect | `GpuWatchdogEngine` + `WindowsPdhGpuProbe` + `SunshineLogFileClientProbe` + `SessionHealthEvaluator` + `WatchdogOwnershipGuard` + `RecoveryStateMachine` (`#1`, `#3`) | Logic & parsers [L]/[S]; native Windows PDH/Sunshine telemetry [W]; real fix [V] |

None of these issues is "solved". They have design-level guards and diagnostic checks whose real effect needs Windows 11.
