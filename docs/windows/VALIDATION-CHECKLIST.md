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
| `V-W2-01` | TermWrap assisted install, verification & rollback (`#15`) | `.\scripts\install-termwrap.ps1` installs pinned verified package with backup, sets `fDenyTSConnections=0` and `fSingleSessionPerUser=0`, `TermService` running, `TermWrap` loaded with matched offset, host console intact; `.\scripts\rollback-termwrap.ps1` restores original `TermService` config cleanly; `winduo start` blocks cleanly when TermWrap/Multi-RDP is missing or offset mismatched. | [V] Pending |
| `V-W2-02` | SlimFreeRDP headless login to `127.0.0.2` | `wfreerdp.exe` accepts password via `/from-stdin:force` (never on CLI), creates interactive Windows session for `winduo-seat1`, stays hidden in session 0. | [V] Pending |
| `V-W2-03` | Isolated Sunshine launch in `winduo-seat1` session | Sunshine starts inside the `winduo-seat1` WTS session using its dedicated `sunshine.conf` (base port `48089`, `origin_web_ui_allowed = pc`, `upnp = disabled`), without colliding with any console Sunshine on `47989`. | [V] Pending |
| `V-W2-04` | Moonlight stream at 1080p60 SDR, 100% DPI | Moonlight pairs and streams `winduo-seat1` desktop at 1920x1080 @ 60 FPS, SDR, 100% DPI while the primary desktop stays usable. | [V] Pending |
| `V-W2-05` | Clean teardown & rollback | Stopping `winduo-seat1` terminates Sunshine, terminates `wfreerdp.exe`, logs off the WTS session, and frees ports `48084–48110`. | [V] Pending |

## W3–W4 — Service, CLI, WinDuo.Windows hardening, and Doctor

| ID | Scenario | Command / action | Expected result | Status |
|---|---|---|---|---|
| `V-REV-01` | Scoped per-session DPI read, normalize & read-back verification (`#4`) | Set `winduo-seat1` DPI to 150% and 200%, start session under `WinDuoService`; verify primary user DPI is untouched. | `QueryDpiScaleAsync` reads `150`/`200` from `HKU\<SID>`; `NormalizeDpiAsync` writes `96` DPI strictly in `HKU\<SID>` for `winduo-*`, re-reads `100%` before returning `Applied` (or returns `Failed` + warning log if verification mismatches), and never touches primary user DPI. | [V] Pending |
| `V-REV-02` | Per-session audio isolation (`#6`) | (a) Start `winduo-seat1` with default profile (`OutputDeviceId = null`) and verify sound stays isolated from console desktop via `/audio-mode:redirect`; (b) configure an explicit `OutputDeviceId` without a WASAPI provider and inspect `winduo logs winduo-seat1`. | (a) Logs `Info` confirming native RDP session redirect (`/audio-mode:redirect`) and audio plays only inside `winduo-seat1` -> Moonlight; (b) logs `Warning` that explicit WASAPI routing is not implemented (never throws `NotImplementedException` and never logs `"Audio routing established"`). | [V] Pending |
| `V-REV-03` | Real hardware, Event Log & registry probes in Doctor (`#2`, `#15`) | Run `winduo doctor --format text` on Windows 11. | `DOC-GPU-01` (DXGI/SetupAPI), `DOC-DSP-01` (DisplayConfig), `DOC-AUD-01` (CoreAudio), `DOC-RDP-01` (`ServiceDll`/`fDenyTSConnections`/`fSingleSessionPerUser`/`TermService`/TermWrap Event Log offset), `DOC-UAC-01`, and `DOC-ACG-01` report real host data; any unreadable probe reports `UNKNOWN` (never fake `PASS` or `FAIL`). | [V] Pending |
| `V-REV-04` | Managed `winduo-*` account provisioning & foreign-account refusal | (a) Start `winduo-seat1` when account does not exist; (b) pre-create local user `winduo-foreign` without `[WinDuo-Managed]` comment and try to start it. | (a) Account created with `[WinDuo-Managed]` comment, added to Remote Desktop Users (`S-1-5-32-555`), password matches DPAPI store and SlimFreeRDP logs in; (b) WinDuo refuses to touch `winduo-foreign` with explicit error. | [V] Pending |
| `V-REV-05` | DPAPI user-scope (`SYSTEM`) + entropy + credentials ACL | Run `icacls C:\ProgramData\WinDuo\data\credentials` and attempt to read/decrypt `.dpapi` from a non-admin account. | Directory ACL has inheritance disabled and grants access only to `SYSTEM` and `Administrators`; non-admin cannot read or decrypt the blob. | [V] Pending |
| `V-REV-06` | Cross-session `CreateEnvironmentBlock` + custom overrides & command-line escaping (`#9`) | Launch a process inside `winduo-seat1` with custom `EnvironmentVariables` (including case-insensitive overrides) and paths containing spaces; inspect `USERPROFILE`, `APPDATA`, `TEMP`, and custom variables. | Process receives `winduo-seat1`'s user environment block merged with custom overrides (not `SYSTEM`'s), preserves case-insensitive override semantics, and parses paths with spaces/quotes cleanly. | [V] Pending |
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
| `V-W5-01` | Real PDH GPU/encoder & Sunshine client probes on Windows (`#3`) | Start `winduo-seat1` under `WinDuoService`, connect/disconnect Moonlight, and inspect `winduo logs winduo-seat1`. | `WindowsGpuMonitor.SampleSessionAsync` verifies the tracked streaming PID via `ProcessIdToSessionId`, samples PDH GPU utilization/VRAM/encoder and Sunshine log client state (`Available` or `Partial`), and keeps any unreadable field `null` (never zero/false). | [V] Pending |
| `V-W5-02` | Ownership boundary & PID-reuse protection | Trigger `SuspendStreamingAsync`, `RestartStreamingHostAsync`, `StopAsync`, and `ReleaseOrphanedGpuResourcesAsync` on a tracked `winduo-seat1` PID vs a foreign/reused PID in another WTS session. | Stops ONLY the tracked WinDuo process verified via `ProcessIdToSessionId`, executable name, and creation timestamp; refuses any non-`winduo-*` instance or reused PID (`RefusedOwnershipMismatch`/`RefusedNotOwned`) and never leaves stale old-PID compensations behind. | [V] Pending |
| `V-W5-03` | Unexpected process crash recovery, bounded retries & manual `stop` precedence | Kill `sunshine.exe` inside `winduo-seat1` (verify only streaming host restarts while WTS session stays alive); issue `winduo stop winduo-seat1` mid-watchdog cycle; kill `wfreerdp.exe` repeatedly past `MaxConsecutiveRecoveries`. | Streaming host restarts without logging off the session; manual `stop` during a watchdog cycle always leaves the session `Stopped`; repeated RDP crashes back off exponentially and transition to `Faulted` at `MaxConsecutiveRecoveries` without thrashing. | [V] Pending |
| `V-W5-04` | Idle GPU release-and-rearm automatic reconnection | After native Windows GPU/client probes are implemented, disconnect Moonlight, wait `IdleGpuReleaseTimeout` + `IdleGpuRearmDelay`, then reconnect Moonlight without running `winduo recover`. | Watchdog releases the leaked Sunshine process, automatically rearms a fresh idle Sunshine in the same Windows session after cooldown, and accepts the new Moonlight connection without manual intervention. | [V] Pending |

## Regression validation scenarios (planned for W2–W6)

| ID | Related issue | Scenario | Expected result | Status |
|---|---|---|---|---|
| `V-REG-154` | OpenStreamMultiSeat [#154](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/154) | Set `winduo-seat1` desktop scaling to 150% and 200%, then restart session with `NormalizeDpiOnStart = true` (`#4`). | `SessionDpiNormalizer` + SlimFreeRDP `/scale-desktop:100` normalize `winduo-seat1` to 100% (verified via read-back) without changing the primary user's DPI; Moonlight renders desktop cleanly. | [V] Pending |
| `V-REG-101A` | OpenStreamMultiSeat [#101](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/101) | Launch an elevated app ("Run as administrator") inside `winduo-seat1` (`#5`). | `WindowsSecureDesktopProbe` detects UAC Secure Desktop (`consent.exe` / `Winlogon`), pauses streaming capture cleanly without bypassing UAC or entering a restart loop, and automatically resumes capture after UAC dismissal. | [V] Pending |
| `V-REG-101B` | OpenStreamMultiSeat [#101](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/101) | Lock `winduo-seat1` desktop (`WTS_SESSIONSTATE_LOCK` / `E_ACCESSDENIED` on `DuplicateOutput`), wait several watchdog cycles, then unlock (`#5`). | WinDuo detects locked state, pauses capture without incrementing `ConsecutiveRecoveries` or entering a black-screen loop, and resumes streaming automatically after unlock. | [V] Pending |
| `V-REG-GPU` | GPU leak after disconnect (`#1`, `#3`) | Disconnect Moonlight abruptly mid-stream and wait `IdleGpuReleaseTimeout` (30 s). | `WindowsPdhGpuProbe` + `SunshineLogFileClientProbe` detect client disconnect and active GPU/encoder; watchdog releases and rearms `sunshine.exe` within the configured timeout without affecting the primary session. | [V] Pending |
| `V-REG-162` | OpenStreamMultiSeat [#162](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/162) | Play a Steam game on the main desktop while a second player uses an Xbox 360 (`x360`) controller and isolated Steam instance in `winduo-seat1` (`#7`, `#8`), including unplugging/replugging the controller. | Isolated session controller never drives Steam or games on the main desktop; reconnect re-attaches without restarting the session; closing `winduo-seat1` Steam leaves main-desktop / `winduo-seat2` Steam unaffected; `AntiCheatGuard` stays informational. | [V] Pending |
| `V-W7-01` | Manager tray & IPC (`#13`) | Connect `WinDuo.Manager` to `WinDuoService` over `WinDuo.Control.v1`, start/stop/recover seats, edit CPU affinity & GPU selection. | All control operations travel exclusively over the named pipe; UI reflects live state and service-offline/access-denied errors accurately. | [V] Pending |
