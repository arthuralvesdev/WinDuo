# W2 Single-Session Proof of Concept — Windows 11 Validation Procedure

Target architecture:

`TermWrap + SlimFreeRDP + Sunshine -> Moonlight`

Target baseline configuration:
- **Instances**: 1 concurrent session (`winduo-seat1`) alongside the main console desktop.
- **Networking**: loopback `127.0.0.2:3389` for RDP; Sunshine base port `48089` (family `48084–48110`), leaving stock host Sunshine (`47984–48010`) untouched.
- **Display**: `1920x1080` @ `60 FPS`, `100%` DPI, **SDR** (`ColorMode.Sdr`).

## Step 1 — Pre-flight checks

1. Run `.\scripts\diagnose-host.ps1` as Administrator.
2. Verify:
   - `remoteDesktop.termServiceStatus` is `Running`.
   - `remoteDesktop.termWrapLikely` is `true` (after installing TermWrap via `llccd/TermWrap`).
   - `ports` for `127.0.0.2` (`48084, 48089, 48090, 48098, 48099, 48100, 48110`) are all `free: true`.
   - `dependencies.sunshine.found` is `true`.
   - `dependencies.slimFreeRdp.found` is `true`.

## Step 2 — Account lifecycle (`winduo-seat1`)

- **When running through `WinDuoService` (W3+)**: WinDuo automatically generates a DPAPI-protected
  password, creates `winduo-seat1` with the `[WinDuo-Managed]` comment marker, and adds it to
  `Remote Desktop Users` (`S-1-5-32-555`). **Do not pre-create `winduo-seat1` manually** if you
  intend to let `WinDuoService` manage it — WinDuo refuses to modify any existing account that
  lacks the `[WinDuo-Managed]` marker.
- **When running the manual W2 PoC step-by-step below** (without `WinDuoService`): use a separate
  disposable test account such as `winduo-poc` so you do not conflict with `winduo-seat1`, or
  delete the manual account before testing `WinDuoService`:

```powershell
$pw = Read-Host -AsSecureString "Enter password for winduo-poc"
New-LocalUser -Name "winduo-poc" -Password $pw -FullName "WinDuo PoC Seat" -Description "Manual W2 PoC test account"
# Resolve Remote Desktop Users by SID (S-1-5-32-555) so it works on any Windows locale (e.g. pt-BR).
$rdpGroup = (New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-555').Translate([System.Security.Principal.NTAccount]).Value.Split('\')[-1]
Add-LocalGroupMember -Group $rdpGroup -Member "winduo-poc"
```

## Step 3 — Verify headless SlimFreeRDP session creation (`V-W2-02`)

Test that SlimFreeRDP accepts the password through stdin (never `/p:` on the command line) and
establishes a headless RDP session on `127.0.0.2`:

```powershell
$wfreerdp = "C:\ProgramData\WinDuo\deps\SlimFreeRDP\wfreerdp.exe"
$plain = Read-Host "Password for winduo-seat1 (piped to stdin only)"
$plain | & $wfreerdp /v:127.0.0.2 /u:winduo-seat1 /d:. /from-stdin:force /cert:ignore `
    /w:1920 /h:1080 /bpp:32 /scale-desktop:100 /network:lan `
    /audio-mode:redirect /sound:sys:winmm +disable-output /log-level:WARN
```

In a second elevated terminal, run `query session` (or `qwinsta`):
- Expected: Your primary console session remains `Active` AND a new `RDP-Tcp#...` session exists for `winduo-seat1`.
- Note the integer `SESSION ID` (e.g. `2` or `3`).

> [!IMPORTANT]
> If SlimFreeRDP does not accept `/from-stdin:force` in the exact upstream build `3.33.0`, record
> that immediately in `V-W2-02` so `SlimFreeRdpAdapter` can be updated before W3 service testing.

## Step 4 — Generate and verify isolated Sunshine config (`V-W2-03`)

WinDuo generates `sunshine.conf` per instance with:
- `sunshine_name = winduo-seat1`
- `port = 48089`
- `port_profile = standard`
- `origin_web_ui_allowed = pc`
- `upnp = disabled`
- Separate `file_state`, `credentials_file`, `log_path`, `file_apps`, `pkey`, `cert` under the instance config directory.

Launch Sunshine inside the `winduo-seat1` WTS session (never session 0), passing the generated
`sunshine.conf` path as its sole argument.

## Step 5 — Connect Moonlight and verify baseline (`V-W2-04`)

1. Open `https://localhost:48090` (Web UI of `winduo-seat1`, `origin_web_ui_allowed = pc`) to pair Moonlight.
2. Connect from Moonlight to `<host-lan-ip>:48089` at **1080p, 60 FPS, SDR**.
3. Verify:
   - Desktop renders cleanly (not black screen).
   - Display settings inside `winduo-seat1` report `1920x1080`, `100%` scale, SDR.
   - Moving windows or playing a lightweight SDR workload in `winduo-seat1` does not hijack the primary desktop.

## Step 6 — Clean teardown (`V-W2-05`)

1. Disconnect Moonlight.
2. Stop the `winduo-seat1` Sunshine process.
3. Stop `wfreerdp.exe`.
4. Log off the `winduo-seat1` session (`logoff <sessionId>`).
5. Confirm via Task Manager / `query session` and `netstat -ano` that no orphaned Sunshine or `wfreerdp.exe` processes remain and ports `48084–48110` are free.

## Troubleshooting

| Symptom | Likely cause | Check |
|---|---|---|
| RDP connection to `127.0.0.2` refused or kicks console user | TermWrap not active or Windows update broke offset | Check Application Event Log for TermWrap entries; verify `fSingleSessionPerUser = 0` and `fDenyTSConnections = 0`. |
| Black screen with visible cursor in Moonlight | Desktop scaling at 150%/200% (`#154`) or capture started on locked desktop (`#101`) | Verify scaling is `100%`; check Sunshine log for `DuplicateOutput failed: E_ACCESSDENIED`. |
| Sunshine fails to bind port `48089` | Port conflict or Windows Firewall rule blocking `48084–48110` | Run `diagnose-host.ps1` port check and verify firewall inbound rules for the Sunshine binary. |
| No audio in Moonlight | RDP audio redirection or virtual audio sink missing | Confirm `/audio-mode:redirect /sound:sys:winmm` and Windows Audio service running. |
