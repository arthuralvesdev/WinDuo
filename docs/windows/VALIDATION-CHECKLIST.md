# Windows 11 Validation Checklist

Status: **No scenario below has been run yet.** WinDuo is currently developed on CachyOS (Linux).
When a real Windows 11 machine is available, execute these scenarios in order and record results
in [docs/STATUS.md](../STATUS.md) (or using the `Validation result` issue template).

## Minimum hardware and software requirements

| Requirement | Minimum for first real test (W1–W4) | Notes |
|---|---|---|
| OS | Windows 11 23H2 / 24H2 / 26H2 (x64) | Client editions (Home/Pro) require TermWrap for concurrent RDP. |
| GPU | Dedicated GPU with hardware encoder (NVENC / AMF / QuickSync) | Latest WHQL driver; SDR output enabled. |
| CPU / RAM | 6+ cores, 16 GB RAM | 32 GB recommended once two games run simultaneously. |
| .NET SDK | .NET 11.0.101+ (matching `global.json`) | Required to build from source on Windows. |
| Remote client | Moonlight client on a second device (LAN or localhost) | Phone, laptop, or second PC on the same LAN. |
| Privileges | Local Administrator account | Required to install TermWrap, manage `winduo-*` accounts, and register `WinDuoService`. |

## W1 — Foundation & host diagnostics

| ID | Scenario | Command / action | Expected result | Status |
|---|---|---|---|---|
| `V-W1-01` | Build & unit tests on Windows | `.\scripts\build-windows.ps1` | 0 warnings, 0 errors, all unit tests pass on Windows 11. | [V] Pending |
| `V-W1-02` | Read-only host diagnostics | `.\scripts\diagnose-host.ps1 -Zip` (as Admin) | Generates `host-diagnostics.json`, `.md`, and `.zip` without modifying system state; accurately reports OS build, GPU, PCI location, DPI, RDP/TermWrap, UAC policies, and ports. | [V] Pending |
| `V-W1-03` | Diagnostics bundle collection | `.\scripts\collect-diagnostics.ps1` | Produces zip with host diagnostics and WinDuo config/logs; contains **zero** passwords or DPAPI blobs. | [V] Pending |

## W2 — Single-session PoC (`TermWrap + SlimFreeRDP + Sunshine -> Moonlight`)

Target baseline: 1 concurrent session (`winduo-seat1`), loopback `127.0.0.2`, 1920x1080 @ 60 FPS,
100% DPI, SDR. Full step-by-step procedure: [POC-SINGLE-SESSION.md](POC-SINGLE-SESSION.md).

| ID | Scenario | Expected result | Status |
|---|---|---|---|
| `V-W2-01` | TermWrap installation & verification | `TermService` running, `TermWrap` loaded with valid offset, host console remains intact. | [V] Pending |
| `V-W2-02` | SlimFreeRDP headless login to `127.0.0.2` | `wfreerdp.exe` accepts password via `/from-stdin:force` (never on CLI), creates interactive Windows session for `winduo-seat1`, stays hidden in session 0. | [V] Pending |
| `V-W2-03` | Isolated Sunshine launch in `winduo-seat1` session | Sunshine starts inside the `winduo-seat1` WTS session using its dedicated `sunshine.conf` (base port `48089`, `origin_web_ui_allowed = pc`, `upnp = disabled`), without colliding with any console Sunshine on `47989`. | [V] Pending |
| `V-W2-04` | Moonlight stream at 1080p60 SDR, 100% DPI | Moonlight pairs and streams `winduo-seat1` desktop at 1920x1080 @ 60 FPS, SDR, 100% DPI while the primary desktop stays usable. | [V] Pending |
| `V-W2-05` | Clean teardown & rollback | Stopping `winduo-seat1` terminates Sunshine, terminates `wfreerdp.exe`, logs off the WTS session, and frees ports `48084–48110`. | [V] Pending |

## W3–W4 — Service, CLI, WinDuo.Windows hardening, and Doctor

| ID | Scenario | Command / action | Expected result | Status |
|---|---|---|---|---|
| `V-REV-01` | Real per-session DPI read & honest `NotImplemented` normalize | Set `winduo-seat1` DPI to 150%, start session under `WinDuoService`. | `QueryDpiScaleAsync` reads `150` from `HKU\<SID>` (or `null` if hive unloaded, never fake `100`); `NormalizeDpiAsync` logs explicit `NotImplemented` warning (`#154`). | [V] Pending |
| `V-REV-02` | Honest unimplemented audio routing | Start `winduo-seat1` and inspect `winduo logs winduo-seat1`. | Logs `Warning` that per-session CoreAudio routing is not implemented yet; never logs `"Audio routing established"`. | [V] Pending |
| `V-REV-03` | Real registry probes & `Unknown` hardware in Doctor | Run `winduo doctor --format text` on Windows 11. | `DOC-UAC-01`, `DOC-RDP-01` (ServiceDll/fDenyTSConnections), and `DOC-ACG-01` reflect real registry values; unprobed `DOC-GPU-01`, `DOC-DSP-01`, `DOC-AUD-01`, and `TermWrapOffsetMatched` report `UNKNOWN` (never fake `PASS` or `FAIL`). | [V] Pending |
| `V-REV-04` | Managed `winduo-*` account provisioning & foreign-account refusal | (a) Start `winduo-seat1` when account does not exist; (b) pre-create local user `winduo-foreign` without `[WinDuo-Managed]` comment and try to start it. | (a) Account created with `[WinDuo-Managed]` comment, added to Remote Desktop Users (`S-1-5-32-555`), password matches DPAPI store and SlimFreeRDP logs in; (b) WinDuo refuses to touch `winduo-foreign` with explicit error. | [V] Pending |
| `V-REV-05` | DPAPI user-scope (`SYSTEM`) + entropy + credentials ACL | Run `icacls C:\ProgramData\WinDuo\data\credentials` and attempt to read/decrypt `.dpapi` from a non-admin account. | Directory ACL has inheritance disabled and grants access only to `SYSTEM` and `Administrators`; non-admin cannot read or decrypt the blob. | [V] Pending |
| `V-REV-06` | Cross-session `CreateEnvironmentBlock` & command-line escaping | Inspect environment of Sunshine launched inside `winduo-seat1` (e.g. `USERPROFILE`, `APPDATA`, `TEMP`) and test a config path containing spaces. | Sunshine receives `winduo-seat1`'s user environment block (not `SYSTEM`'s) and parses paths with spaces/quotes cleanly. | [V] Pending |
| `V-REV-07` | Real `GetUserProfileDirectoryW` profile path | Inspect `WindowsSessionHandle.ProfilePath` when `WinDuoService` runs as `SYSTEM`. | Resolves to `C:\Users\winduo-seat1` (not `C:\Windows\system32\config\systemprofile\...`). | [V] Pending |
| `V-REV-08` | Protected `Program Files` service install & uninstall (locale-independent SIDs) | Run `.\scripts\install-service.ps1` on pt-BR/en-US Windows (and test `-InstallDirectory C:\Users\...` rejection), verify `icacls "C:\Program Files\WinDuo\Service"`, then `.\scripts\uninstall-service.ps1 -RemoveFiles`. | Refuses paths outside `Program Files`; installs to `C:\Program Files\WinDuo\Service` using `*S-1-5-18` and `*S-1-5-32-544` (works on pt-BR); starts and uninstalls cleanly. | [V] Pending |
| `V-IPC-01` | CLI ↔ Service named pipe across processes | Start `WinDuoService`; run `winduo start winduo-seat1` in terminal 1, then `winduo list`, `winduo status winduo-seat1`, `winduo logs`, `winduo stop winduo-seat1` in terminal 2. Stop `WinDuoService` and run `winduo status`. | Terminal 2 sees live session started by terminal 1 under `SYSTEM`; when `WinDuoService` is stopped, `winduo status` exits with code 3 and clear message (no local fallback), while `winduo doctor` and `winduo config show` still work locally. | [V] Pending |
| `V-IPC-02` | Named pipe ACL, remote-client rejection & `FILE_FLAG_FIRST_PIPE_INSTANCE` | Attempt to connect to `\\.\pipe\WinDuo.Control.v1` from a standard (non-admin) user and from another host via `\\<host>\pipe\WinDuo.Control.v1`; also verify starting a second `WinDuo.Service` instance fails cleanly instead of attaching to an existing pipe. | Non-admin and remote SMB access are denied by Windows (`ERROR_ACCESS_DENIED` / `PIPE_REJECT_REMOTE_CLIENTS`); duplicate service fails loudly due to `FILE_FLAG_FIRST_PIPE_INSTANCE`. | [V] Pending |
| `V-IPC-03` | `config remove-profile` active-session protection & slow logon timeout | With `winduo-seat1` running under `WinDuoService`, run `winduo config remove-profile winduo-seat1`; also test first-time `winduo start` taking >10s (past `IoTimeout` 10s, within `LongOperationTimeout` 120s). | Removal is refused while active and succeeds after `winduo stop`; first-time logon >10s completes cleanly without timing out. | [V] Pending |
| `V-IPC-04` | `config remove-profile` fail-closed on access denied / busy pipe | With `WinDuoService` running, run `winduo config remove-profile winduo-seat1` from a non-admin prompt (`AccessDenied`) and while the pipe is busy/unresponsive (`Unresponsive`). | CLI exits with code 5 (`Access denied`) or 4 (`Service unresponsive`), never falls back to local config editing, and preserves the active profile. Local edit occurs only when `WaitNamedPipeW` confirms `ERROR_FILE_NOT_FOUND`. | [V] Pending |
| `V-RDP-SCM` | `DOC-RDP-01` distinguishes `RdpEnabled` vs `TermServiceRunning` | Enable RDP (`fDenyTSConnections = 0`) while `TermService` is stopped, then run `winduo doctor`. | `DOC-RDP-01` fails specifically reporting `TermService` is not running (not confused with `fDenyTSConnections`). | [V] Pending |

## W5 — GPU watchdog and recovery

| ID | Scenario | Command / action | Expected result | Status |
|---|---|---|---|---|
| `V-W5-01` | Honest unimplemented GPU/client probes on Windows | Start `winduo-seat1` under `WinDuoService` and observe watchdog cycles in `winduo logs winduo-seat1`. | `WindowsGpuMonitor.SampleSessionAsync` verifies the tracked streaming PID via `ProcessIdToSessionId` and reports `TelemetryProbeStatus.NotImplemented` with `null` GPU/client metrics (logs once, never fabricates a GPU leak or kills the session). | [V] Pending |
| `V-W5-02` | Ownership boundary & PID-reuse protection | Trigger `SuspendStreamingAsync`, `RestartStreamingHostAsync`, `StopAsync`, and `ReleaseOrphanedGpuResourcesAsync` on a tracked `winduo-seat1` PID vs a foreign/reused PID in another WTS session. | Stops ONLY the tracked WinDuo process verified via `ProcessIdToSessionId`, executable name, and creation timestamp; refuses any non-`winduo-*` instance or reused PID (`RefusedOwnershipMismatch`/`RefusedNotOwned`) and never leaves stale old-PID compensations behind. | [V] Pending |
| `V-W5-03` | Unexpected process crash recovery, bounded retries & manual `stop` precedence | Kill `sunshine.exe` inside `winduo-seat1` (verify only streaming host restarts while WTS session stays alive); issue `winduo stop winduo-seat1` mid-watchdog cycle; kill `wfreerdp.exe` repeatedly past `MaxConsecutiveRecoveries`. | Streaming host restarts without logging off the session; manual `stop` during a watchdog cycle always leaves the session `Stopped`; repeated RDP crashes back off exponentially and transition to `Faulted` at `MaxConsecutiveRecoveries` without thrashing. | [V] Pending |
| `V-W5-04` | Idle GPU release-and-rearm automatic reconnection | After native Windows GPU/client probes are implemented, disconnect Moonlight, wait `IdleGpuReleaseTimeout` + `IdleGpuRearmDelay`, then reconnect Moonlight without running `winduo recover`. | Watchdog releases the leaked Sunshine process, automatically rearms a fresh idle Sunshine in the same Windows session after cooldown, and accepts the new Moonlight connection without manual intervention. | [V] Pending |

## Regression validation scenarios (planned for W2–W6)

| ID | Related issue | Scenario | Expected result | Status |
|---|---|---|---|---|
| `V-REG-154` | OpenStreamMultiSeat [#154](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/154) | Set `winduo-seat1` desktop scaling to 150% and 200%, then restart session with `NormalizeDpiOnStart = true`. | SlimFreeRDP `/scale-desktop:100` keeps 100% scaling or WinDuo logs warning when live DPI remains >=150%; Moonlight renders desktop cleanly. | [V] Pending |
| `V-REG-101A` | OpenStreamMultiSeat [#101](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/101) | Launch an elevated app ("Run as administrator") inside `winduo-seat1`. | Session does not freeze permanently; UAC/UIPI boundary is logged accurately without bypassing UAC. | [V] Pending |
| `V-REG-101B` | OpenStreamMultiSeat [#101](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/101) | Restart session while `winduo-seat1` desktop is locked (`E_ACCESSDENIED` on `DuplicateOutput`). | WinDuo detects locked/access-denied state, holds capture restart cleanly instead of entering a black-screen loop, and resumes after unlock. | [V] Pending |
| `V-REG-GPU` | GPU leak after disconnect | Disconnect Moonlight abruptly mid-stream and wait `IdleGpuReleaseTimeout` (30 s). | Watchdog engine logic (W5) is implemented and simulated on Linux; real Windows validation requires implementing native DXGI/PDH GPU & Sunshine client probes in `WindowsGpuMonitor` first, then confirming clean release on Windows 11. | [V] Pending |
| `V-REG-162` | OpenStreamMultiSeat [#162](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/162) | Play a Steam game on the main desktop while a second player uses a controller in `winduo-seat1`. | Isolated session controller (W6) never drives Steam or games on the main desktop. | [V] Pending |
