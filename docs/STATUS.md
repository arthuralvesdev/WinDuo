# WinDuo implementation status

Last updated: 2026-12-29. Development machine: CachyOS (Linux), .NET SDK 11.0.101.
No part of WinDuo has been run on Windows yet.

## Validation categories

Every item below sits in exactly one category:

| Code | Meaning |
|---|---|
| **[L] Tested on CachyOS** | Implemented, and automated tests ran and passed on Linux. Only covers logic that is OS-independent. |
| **[W] Not executable on Linux** | Implemented against Windows APIs/tools. Compiles on Linux (where it is C#), but has never been run. |
| **[S] Simulated / mocked** | Behaviour exercised only through test doubles or simulations. Says nothing about real Windows behaviour. |
| **[V] Awaiting Windows 11 validation** | Needs a real Windows 11 host to be confirmed. See `docs/windows/VALIDATION-CHECKLIST.md`. |

An item can be [L] for its logic and still [V] for its real-world effect; both are listed.

## Milestones

| Milestone | State |
|---|---|
| W1 Project foundation | Done (see below) |
| W2 Single-session PoC (orchestration side) | In progress: orchestration and launch/config builders implemented; Windows PoC not run |
| W3 Service and CLI | Not started |
| W4 WinDuo Doctor | Not started |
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
| Platform interfaces (`ISessionPlatform`, `IHostProbe`, `IGpuMonitor`, `IControllerIsolationBackend`, ...) | — | Interfaces only. |
| Session orchestrator and rollback | [L] / [S] | Linux unit tests exercise lifecycle, compensation, and failure paths using test doubles; no Windows session API is implemented yet. |
| SlimFreeRDP launch builder | [L] | Linux tests inspect the generated 1080p/60/100%-DPI/SDR arguments. The Windows executable and `from-stdin` support still need validation [V]. |
| Sunshine config/launch builder | [L] | Linux tests inspect per-instance config and session target; Sunshine has not been launched by WinDuo. |
| W2 integrated session | [V] | Requires TermWrap installation, real Windows RDP/session creation, Sunshine, GPU capture, and Moonlight client. |

## Latest Linux verification

- `dotnet test WinDuo.slnx --no-restore`: 66 tests passed (55 Core, 11 Integrations).
- `dotnet build WinDuo.slnx --no-restore`: included in the test command; passed with warnings treated as errors.
- Tests of the orchestrator use explicit fakes and are [S]. Builder tests validate generated values only, not third-party executable behavior.
- The current solution contains Core and Integrations plus their test projects. Other project directories are placeholders and are not part of W2 validation.

## Regression requirements (OpenStreamMultiSeat issues)

| Issue | WinDuo safeguard | State |
|---|---|---|
| [#162](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/162) controller leaks to Steam on main user | planned W6 | Not addressed |
| [#154](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/154) black screen at 150/200% DPI | `DpiNormalizationPolicy` | Logic [L]; fix [V] |
| [#101](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/101) elevated apps / lock screen | `UacAndLockPolicyGuard` | Logic [L]; fix [V] |
| GPU kept allocated after Moonlight disconnect | planned W5 | Not addressed |

None of these issues is "solved". They have design-level guards whose real effect needs Windows.
