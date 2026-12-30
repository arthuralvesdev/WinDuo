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
| W3 Service and CLI | Implemented and tested on Linux with fakes; Windows service & platform APIs [W]/[V] pending |
| W4 WinDuo Doctor | Engine, cross-platform checks, Windows-only checks, informational AntiCheatGuard, and CLI wiring tested on Linux; real Windows host probe [W]/[V] pending |
| W5 GPU watchdog and recovery | Not started |
| W6 Controller isolation and multi-Steam | Not started |
| W7 Manager and IDD study | Not started |

## Components

| Component | Category | Notes |
|---|---|---|
| `InstanceName` (`winduo-*` validation, SAM 20-char limit) | [L] | `InstanceNameTests` |
| `PortAllocator` (127.0.0.2+, Sunshine port families) | [L] | `PortAllocatorTests`. Real binding of Sunshine to a loopback alias is [V]. |
| `JsonConfigurationStore` | [L] | Atomic write via temp file + move. |
| `DpiNormalizationPolicy` (#154 guard) | [L] decision logic / [V] effect | Whether forcing 100% DPI actually avoids the black screen is unverified. |
| `UacAndLockPolicyGuard` (#101 guard) | [L] decision logic / [V] effect | Desktop-state detection on Windows not yet implemented. |
| Session orchestrator and rollback | [L] / [S] | Linux unit tests exercise lifecycle, compensation, and failure paths using test doubles. |
| SlimFreeRDP launch builder | [L] | Linux tests inspect the generated 1080p/60/100%-DPI/SDR arguments. Real executable & `/from-stdin:force` need [V]. |
| Sunshine config/launch builder | [L] | Linux tests inspect per-instance config and session target; Sunshine has not been launched by WinDuo [V]. |
| Audio & profile isolation hooks (`AudioSessionHook`, `ProfileIsolationHook`, `ProfileLayoutBuilder`) | [L] / [S] | Hook wiring and isolated directory layout tested on Linux with fakes; real Windows audio endpoints & ACLs are [W]/[V]. |
| `InstanceManager` & `WinDuo.Service` (`WinDuoWorker`, `ServiceRegistration`) | [L] / [S] / [W] | Profile CRUD, lifecycle, recovery, and graceful shutdown tested on Linux with fakes; `UseWindowsService` and `WinDuoService` execution under SCM are [W]/[V]. Non-Windows hosts register `Unsupported*` implementations that throw `PlatformNotSupportedException`. |
| `WinDuo.Windows` (WTS session, `CreateProcessAsUserW`, DPAPI credentials, audio/profile adapters, host probe) | [W] / [V] | Compiles cleanly with `[SupportedOSPlatform("windows")]` and 0 warnings; never executed on Windows 11. |
| `WinDuo.Cli` (`list`, `status`, `start`, `stop`, `recover`, `config`, `logs`, `doctor`, `version`) | [L] / [S] | All CLI commands tested on Linux (including exit code 2 when `start` runs on non-Windows and live `winduo doctor` on CachyOS). |
| `WinDuo.Diagnostics` (Doctor engine, 5 cross-platform checks, 6 Windows-only checks, informational AntiCheatGuard, text/markdown/json formatters) | [L] / [S] / [V] | Cross-platform checks run live on CachyOS (`CrossPlatformHostProbe`) and skip Windows-only checks cleanly; Windows-only checks tested against simulated Windows host snapshots [S] and await real Windows 11 validation [V]. |
| Architecture boundary tests (`WinDuo.Architecture.Tests`) | [L] | Verifies `WinDuo.Core` isolation, no `WinDuo.Windows` leakage into cross-platform libraries, no `WinDuo.TestDoubles` in `src/`, and `[SupportedOSPlatform("windows")]` on all `WinDuo.Windows` public types. |
| Windows validation kit (`docs/windows/*`, `scripts/*.ps1`) | [W] / [V] | PowerShell scripts parsed and linted with PSScriptAnalyzer on Linux (0 errors, 0 warnings); never executed on Windows 11. |
| W2 integrated session | [V] | Requires TermWrap installation, real Windows RDP/session creation, Sunshine, GPU capture, and Moonlight client. |

## Latest Linux verification

- `dotnet build WinDuo.slnx --no-restore`: 0 warnings, 0 errors.
- `dotnet test WinDuo.slnx --no-build --no-restore`: **87 tests passed** (55 Core, 11 Integrations, 11 Service/CLI, 6 Diagnostics, 4 Architecture).
- `dotnet format WinDuo.slnx --verify-no-changes --no-restore`: 0 formatting issues.
- `pwsh -NoProfile -File tools/lint-powershell.ps1`: 6 scripts parsed, 0 errors, 0 warnings.
- Live CLI smoke test on CachyOS: `winduo doctor --format text` runs 5 cross-platform checks and skips 6 Windows-only checks cleanly.
- Orchestrator, service, CLI lifecycle, and Windows-snapshot Doctor tests use explicit test doubles and are [S].

## Regression requirements (OpenStreamMultiSeat issues)

| Issue | WinDuo safeguard | State |
|---|---|---|
| [#162](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/162) controller leaks to Steam on main user | planned W6 | Not addressed |
| [#154](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/154) black screen at 150/200% DPI | `DpiNormalizationPolicy` + `DOC-DPI-01` | Logic & check [L]; real fix [V] |
| [#101](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/101) elevated apps / lock screen | `UacAndLockPolicyGuard` + `DOC-UAC-01` | Logic & check [L]; real fix [V] |
| GPU kept allocated after Moonlight disconnect | planned W5 | Not addressed |

None of these issues is "solved". They have design-level guards and diagnostic checks whose real effect needs Windows 11.
