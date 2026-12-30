# Windows 11 Validation Checklist

Status: **No scenario below has been run yet.** WinDuo is currently developed on CachyOS (Linux).
When a real Windows 11 machine is available, execute these scenarios in order and record results
in [docs/STATUS.md](../STATUS.md) (or using the `Validation result` issue template).

## Minimum hardware and software requirements

| Requirement | Minimum for first real test (W1–W2) | Notes |
|---|---|---|
| OS | Windows 11 23H2 / 24H2 / 26H2 (x64) | Client editions (Home/Pro) require TermWrap for concurrent RDP. |
| GPU | Dedicated GPU with hardware encoder (NVENC / AMF / QuickSync) | Latest WHQL driver; SDR output enabled. |
| CPU / RAM | 6+ cores, 16 GB RAM | 32 GB recommended once two games run simultaneously. |
| .NET SDK | .NET 11.0.101+ (matching `global.json`) | Required to build from source on Windows. |
| Remote client | Moonlight client on a second device (LAN or localhost) | Phone, laptop, or second PC on the same LAN. |
| Privileges | Local Administrator account | Required to install TermWrap, create `winduo-*` accounts, and register `WinDuoService`. |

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

## Regression validation scenarios (planned for W2–W6)

| ID | Related issue | Scenario | Expected result | Status |
|---|---|---|---|---|
| `V-REG-154` | OpenStreamMultiSeat [#154](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/154) | Set `winduo-seat1` desktop scaling to 150% and 200%, then restart session with `NormalizeDpiOnStart = true`. | WinDuo normalizes DPI to 100% before Sunshine starts; Moonlight renders desktop cleanly (no black screen). | [V] Pending |
| `V-REG-101A` | OpenStreamMultiSeat [#101](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/101) | Launch an elevated app ("Run as administrator") inside `winduo-seat1`. | Session does not freeze permanently; UAC/UIPI boundary is logged accurately without bypassing UAC. | [V] Pending |
| `V-REG-101B` | OpenStreamMultiSeat [#101](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/101) | Restart session while `winduo-seat1` desktop is locked (`E_ACCESSDENIED` on `DuplicateOutput`). | WinDuo detects locked/access-denied state, holds capture restart cleanly instead of entering a black-screen loop, and resumes after unlock. | [V] Pending |
| `V-REG-GPU` | GPU leak after disconnect | Disconnect Moonlight abruptly mid-stream and wait `IdleGpuReleaseTimeout` (30 s). | Watchdog detects idle GPU/encoder allocation and releases Sunshine/GPU resources cleanly. | [V] Pending |
| `V-REG-162` | OpenStreamMultiSeat [#162](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/162) | Play a Steam game on the main desktop while a second player uses a controller in `winduo-seat1`. | Isolated session controller never drives Steam or games on the main desktop. | [V] Pending |

## W3–W4 — Service, CLI, and WinDuo Doctor

| ID | Scenario | Command / action | Expected result | Status |
|---|---|---|---|---|
| `V-W3-01` | Service install & start | `.\scripts\install-service.ps1` | `WinDuoService` registers under `LocalSystem`, starts cleanly, and writes startup event to logs. | [V] Pending |
| `V-W3-02` | Service stop & uninstall | `.\scripts\uninstall-service.ps1` | `WinDuoService` stops gracefully and is removed from SCM without orphaned child processes. | [V] Pending |
| `V-W3-03` | CLI status, config, logs | `winduo status`, `winduo config show`, `winduo logs` | Displays accurate live/configured state with zero leaked credentials. | [V] Pending |
| `V-W4-01` | WinDuo Doctor on real host | `winduo doctor --format markdown` | Runs both cross-platform and Windows-only checks (GPU topology, TermWrap, DPI, audio, ports, UAC policy, informational AntiCheatGuard) with accurate results. | [V] Pending |
