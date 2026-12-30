# Research: dependencies, references, and prior issues

Checked 2026-12-29 through the GitHub API and shallow clones in `~/.cache/winduo-research/`
(outside this repository). Commit hashes are the ones read. Nothing from the reference projects
was copied into WinDuo.

## Dependencies (used as separate processes or libraries, never forked)

| Project | Repository | License (verified) | Activity | How WinDuo uses it |
|---|---|---|---|---|
| TermWrap | [llccd/TermWrap](https://github.com/llccd/TermWrap) @ `238679b` | MIT | pushed 2026-12-29, 135 stars | Enables concurrent RDP sessions on client SKUs. Installed by the user with its own setup script; WinDuo only **detects** it (Doctor) and never patches `termsrv.dll` itself. |
| SlimFreeRDP | [OpenstreamCo/SlimFreeRDP](https://github.com/OpenstreamCo/SlimFreeRDP) @ `b7be5a7` | Apache-2.0 (FreeRDP 3.33.0 + OpenSSL 3.6.5, both Apache-2.0) | pushed 2026-11-08, 1 star | Headless `wfreerdp.exe` that keeps each `winduo-*` RDP session alive. Launched as a child process. |
| Sunshine | `LizardByte/Sunshine` now redirects to [SunshineStream/Sunshine](https://github.com/SunshineStream/Sunshine) | GPL-3.0 | pushed 2026-12-29, ~45.6k stars | One Sunshine process per session, driven only by its config file and command line. Not linked into WinDuo. |
| HIDMaestro | [hifihedgehog/HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) @ `3b014f6` | MIT text (GitHub shows `NOASSERTION` because the file has a preamble before the MIT text) | pushed 2026-12-29, 163 stars | Candidate virtual-controller backend for W6, behind `IControllerIsolationBackend`. Not referenced yet. |

### License consequences

- **Sunshine (GPL-3.0)**: WinDuo (MIT) runs Sunshine as an independent program and talks to it
  through files, arguments, and its HTTP API. That is "aggregation", not a derivative work. If a
  future WinDuo installer **redistributes** Sunshine binaries, it must ship the GPL-3.0 text and
  offer the corresponding source. No Sunshine code may be pasted into WinDuo.
- **SlimFreeRDP / FreeRDP / OpenSSL (Apache-2.0)**: redistribution requires shipping the license and
  `NOTICE` contents. Compatible with MIT.
- **TermWrap, HIDMaestro (MIT)**: keep copyright notices if redistributed.
- **DuoStream/Duo**: no license file → all rights reserved. Reference for documented behaviour only;
  its code must not be read for reuse.
- **OpenStreamMultiSeat (MIT)**: used only as an architectural reference. Even though MIT would
  allow reuse, the brief requires a clean-room implementation.

### Linux buildability (checked, nothing executed)

| Project | Builds on Linux? | Why |
|---|---|---|
| TermWrap | No | Visual Studio C++ solution (`TermWrap.sln`) targeting Windows DLL injection into the TermService. |
| SlimFreeRDP | No | `build.cmd` needs Visual Studio 2022/2026 C++, Strawberry Perl, NASM; output is `wfreerdp.exe`. |
| Sunshine | Linux build exists, but it would be the **Linux** Sunshine | Irrelevant for the Windows PoC; not built. |
| HIDMaestro | SDK projects target `net10.0-windows10.0.26100.0`; they can compile on Linux with `EnableWindowsTargeting`, but the drivers (`.inf`, UMDF) only install and run on Windows. | Not built yet. |

### Security notes discovered

- **HIDMaestro driver signing**: per its `docs/INTERNALS.md`, `DriverBuilder.EnsureTestCertificate`
  creates `CN=HIDMaestroTestCert` and adds it to LocalMachine `My`, `Root` and `TrustedPublisher`,
  keeping the private key on the machine. Some profiles (sound, ARM64) also install the
  usbip-win2 kernel-mode driver. WinDuo must treat HIDMaestro installation as an **explicit,
  documented opt-in**, surface it in Doctor, and point to `HIDMaestroUninstall.exe`.
- **TermWrap** modifies the in-memory behaviour of the Terminal Services DLL. It may conflict with
  Windows licensing terms on client SKUs; WinDuo documents this and leaves the decision to the user.

## Architectural references

- **OpenStreamMultiSeat** (`b2757b7`): one Windows service (ASP.NET + web UI) with `Services/`
  folders for Audio, Drivers, Extensions, Gamepad, Hud, Input, Metrics, Mosaic, Seats, Session,
  StreamingHosts, Sunshine, TrayApp, Updates. Per-session Sunshine under `sessions/<id>/Sunshine`,
  state in `sessions.json`. Useful confirmation of the TermWrap + FreeRDP + Sunshine chain. WinDuo
  deliberately drops Mosaic, Extensions, HUD, WebRTC/Tizen and local seats, and splits the
  remaining responsibilities into separate, testable libraries.
- **DuoStream/Duo**: per-user Windows sessions each with a Sunshine backend and its own IDD
  (`DuoIdd`) matching the client's mode; free tier limited to 1 instance at 30 Hz. Confirms that a
  virtual display per session is the main lever for refresh rate, which WinDuo treats as optional (W7).

## Prior issues (all in OpenStreamMultiSeat)

The issue numbers in the brief match these reports; the titles and contents were confirmed.

### [#162](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/162) — controller of an isolated session drives Steam on the main user

Reported causes (by the reporter, from reading the code; not confirmed by maintainers):
1. Virtual pads (ViGEmBus) are **machine-wide devices**; Windows does not scope HID/XInput devices to a session.
2. HidHide decides visibility by **process image path**, at handle-open time. If `steam.exe` is on
   the allow-list, every Steam — in any session — sees the pad.
3. Steam's `steamxbox` filter driver can sit in the device stack.
4. HidHide does not revoke handles already open; a deferred device restart leaves Steam reading the pad.

**WinDuo consequences**: controller ownership must be an explicit model (`controller → session`)
with an auditable state; isolation must never rely on an allow-list entry that is shared by the
same executable path in two sessions. Design for W6: one Steam install directory per instance so a
path-based filter can tell them apart, plus a SessionId-aware watchdog that detects foreign
handles and reports a named cause. All of this is **[V]** until tested on Windows.

### [#154](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/154) — black screen at 150 % / 200 % scaling

Environment: Windows 11, RTX 3070, 4K, FreeRDP-hosted session, virtual display. Cursor visible,
desktop black. Root cause not established in the issue. WinDuo response: 100 % DPI baseline,
normalization on start/reconnect, and Doctor warnings for ≥150 % (`DpiNormalizationPolicy`).

### [#101](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/101) — elevated apps freeze isolated seats; locked seat stays on invisible lock screen

Reported causes: the in-session agent runs with a medium-integrity token, so UIPI blocks
input/capture for elevated windows; restarting a locked session yields
`DuplicateOutput failed: E_ACCESSDENIED`; `DisableLockWorkstation = 1` policy observed.
WinDuo response: treat secure desktop / lock / access-denied as explicit states
(`UacAndLockPolicyGuard`), never bypass UAC, never retry capture in a tight loop, and report the
UIPI boundary instead of hiding it. Doctor reports UAC and lock-workstation policies.

### GPU resources held after Moonlight disconnect

No single issue number was given. WinDuo response: W5 watchdog that ties GPU telemetry to the
session's client-connection state and releases the encoder/streaming process after a timeout.
