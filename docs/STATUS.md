# WinDuo implementation status

Last updated: 2026-12-30. Development machine: CachyOS (Linux), .NET SDK 11.0.101.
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
| W3 Service and CLI | Complete on Linux (including real named-pipe IPC tests); Windows service, pipe ACL & platform APIs [W]/[V] pending |
| W4 WinDuo Doctor | Engine, cross-platform checks, `Unknown` handling, and registry probes implemented; hardware probes partially unimplemented (see below); real Windows validation [W]/[V] pending |
| W5 GPU watchdog and recovery | Not started |
| W6 Controller isolation and multi-Steam | Not started |
| W7 Manager and IDD study | Not started |

## Explicitly NOT implemented yet on Windows

To avoid any false success in production, the following return explicit `NotImplemented` / `Unknown` (`null`) states or throw `NotSupportedException` instead of pretending to succeed:

1. **Runtime per-session DPI mutation** (`WindowsSessionPlatform.NormalizeDpiAsync`): returns `DpiNormalizationOutcome.NotImplemented` and logs a warning (`#154`). Reading DPI from `HKU\<SID>\Control Panel\Desktop\WindowMetrics\AppliedDPI` (falling back to `LogPixels`, or `null` if unreadable) is implemented `[W]/[V]`.
2. **Per-session CoreAudio / virtual audio sink routing** (`WindowsAudioSessionRouter.EstablishAsync`): returns `AudioRoutingStatus.NotImplemented` and logs a warning in `AudioSessionHook`. Audio currently relies on SlimFreeRDP `/audio-mode:redirect`.
3. **Native C# hardware probes in `WindowsHostProbe`**: DXGI GPU/PCIe topology (`Gpus`), DisplayConfig monitors (`Displays`), CoreAudio endpoints (`AudioEndpoints`), and live TermWrap Event Log offset verification (`TermWrapOffsetMatched`) return `null` so WinDuo Doctor emits `DiagnosticSeverity.Unknown` (never fake `Pass` or `Fail`). Registry probes for UAC/lock policies, TermWrap `ServiceDll` / `fDenyTSConnections`, and AntiCheat service keys are implemented `[W]/[V]`. Use `scripts/diagnose-host.ps1` on Windows 11 for full hardware capture.
4. **Cross-session custom `EnvironmentVariables` overrides and `StandardInput` redirection** in `WindowsProcessRunner`: throws `NotSupportedException` instead of silently ignoring them. Standard user environment is loaded via `CreateEnvironmentBlock`.

## Components

| Component | Category | Notes |
|---|---|---|
| `InstanceName` (`winduo-*` validation, SAM 20-char limit) | [L] | `InstanceNameTests` |
| `PortAllocator` (127.0.0.2+, Sunshine port families) | [L] | `PortAllocatorTests`. Real binding of Sunshine to a loopback alias is [V]. |
| `JsonConfigurationStore` | [L] | Atomic write via temp file + move. |
| `DpiNormalizationPolicy` (#154 guard) | [L] decision logic / [V] effect | Orchestrator handles `null` DPI and `NotImplemented` normalization with explicit warnings. |
| `UacAndLockPolicyGuard` (#101 guard) | [L] decision logic / [V] effect | Desktop-state detection beyond WTS connect state (lock/secure desktop) is [V]. |
| `AccountOwnershipGuard` & `WindowsCommandLineBuilder` | [L] | Refuses accounts without `[WinDuo-Managed]` marker; derives per-account SHA-256 DPAPI entropy; escapes Windows command lines per `CommandLineToArgvW`. |
| Session orchestrator and rollback | [L] / [S] | Linux unit tests exercise lifecycle, account provisioning hook, DPI unknown/unimplemented states, compensation, and failure paths using test doubles. |
| SlimFreeRDP & Sunshine adapters | [L] / [V] | Launch arguments and `sunshine.conf` generation tested on Linux; real executables and `/from-stdin:force` need [V]. |
| `WinDuo.Windows` (`WindowsSessionPlatform`, `WindowsProcessRunner`, `WindowsCredentialStore`, `WindowsAccountManager`, `WindowsPipeServerFactory`, `WindowsHostProbe`, `WindowsAudioSessionRouter`, `WindowsProfileIsolationManager`) | [W] / [V] | Compiles cleanly with `[SupportedOSPlatform("windows")]` and 0 warnings; never executed on Windows 11. DPAPI uses current-user scope (`SYSTEM`), per-account entropy, and fail-closed `SYSTEM`/`Administrators`-only SDDL DACL; control pipe uses `CreateNamedPipeW` with SID SDDL + `PIPE_REJECT_REMOTE_CLIENTS`; `WindowsHostProbe` queries `TermService` directly from SCM. |
| Named-pipe IPC (`WinDuoIpcServer`, `WinDuoIpcClient`, `IpcFraming`) | [L] / [W] / [V] | Versioned length-prefixed JSON protocol (256 KiB cap, separated timeouts: connect 3s / I/O 10s / quick 15s / long 120s, zero passwords, continuous listener pre-allocation, log truncation to newest fitting events, Win32/IO backoff, exit code 4 on post-connect failure) tested over real named pipes on CachyOS. Windows SID ACL, `PIPE_REJECT_REMOTE_CLIENTS`, and `FILE_FLAG_FIRST_PIPE_INSTANCE` are [W]/[V]. |
| `WinDuo.Service` & `WinDuo.Cli` | [L] / [S] / [W] | `start`/`stop`/`status`/`list`/`recover`/`logs` go exclusively over IPC (exit code 3 when service is stopped, exit code 4 on post-connect drop/timeout); `config remove-profile` routes through service when running and edits locally only when stopped; `config init/show/add-profile` and `doctor` stay local. |
| `WinDuo.Diagnostics` (Doctor + informational AntiCheatGuard) | [L] / [S] / [V] | Separates cross-platform, Windows-only (`Skipped` on Linux), and unprobed (`Unknown`) results. |
| Architecture boundary tests (`WinDuo.Architecture.Tests`) | [L] | Enforces layering, zero `WinDuo.TestDoubles` in `src/`, and `[SupportedOSPlatform("windows")]` on all `WinDuo.Windows` public types. |
| Windows validation kit (`docs/windows/*`, `scripts/*.ps1`) | [W] / [V] | 6 scripts parsed and linted with PSScriptAnalyzer (0 errors, 0 warnings); `install-service.ps1` copies binaries to `C:\Program Files\WinDuo\Service` with restricted ACL before `New-Service`. |

## Latest Linux verification

- `dotnet build WinDuo.slnx --no-restore`: 0 warnings, 0 errors.
- `dotnet test WinDuo.slnx --no-build --no-restore`: **120 tests passed** (71 Core, 11 Integrations, 25 Service/CLI/IPC, 9 Diagnostics, 4 Architecture).
- `dotnet format WinDuo.slnx --verify-no-changes --no-restore`: 0 formatting issues.
- `pwsh -NoProfile -File tools/lint-powershell.ps1`: 6 scripts parsed, 0 errors, 0 warnings.
- Orchestrator, service, CLI lifecycle, and Windows-snapshot Doctor tests use explicit fakes in `tests/WinDuo.TestDoubles` and are [S].

## Regression requirements (OpenStreamMultiSeat issues)

| Issue | WinDuo safeguard | State |
|---|---|---|
| [#162](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/162) controller leaks to Steam on main user | planned W6 | Not addressed |
| [#154](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/154) black screen at 150/200% DPI | `DpiNormalizationPolicy` + `HKU\<SID>` DPI read + `DOC-DPI-01` | Logic [L]; live DPI mutation not implemented; real fix [V] |
| [#101](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/101) elevated apps / lock screen | `UacAndLockPolicyGuard` + registry `DOC-UAC-01` | Logic [L]; real fix [V] |
| GPU kept allocated after Moonlight disconnect | planned W5 | Not addressed |

None of these issues is "solved". They have design-level guards and diagnostic checks whose real effect needs Windows 11.
