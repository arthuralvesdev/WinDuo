# WinDuo architecture

## Goal

Run several independent Windows desktops on one PC, each streamed to its own Moonlight client,
with reliable isolation (input, audio, profile, network), recovery, and diagnostics.

## Streaming chain per instance

```mermaid
flowchart LR
    SVC["WinDuo.Service (SYSTEM)"] -->|launch hidden, session 0| RDP["SlimFreeRDP wfreerdp.exe"]
    RDP -->|"RDP to 127.0.0.N:3389 (TermWrap)"| SES["Windows session of winduo-seatN"]
    SVC -->|launch in session N| SUN["Sunshine (own config, own ports, bound to 127.0.0.N+1 / LAN)"]
    SUN -->|captures| SES
    SUN -->|stream| ML["Moonlight client"]
    SVC --> WD["GPU watchdog"]
    SVC --> CTL["Controller ownership registry"]
```

Each instance gets its own loopback alias starting at `127.0.0.2`. Windows refuses an RDP
connection to `127.0.0.1` from the same machine, and loopback aliases such as `127.0.0.2` are the
commonly reported way around that with rdpwrap/TermWrap ([V]: to be confirmed in W2 validation).

## Projects

| Project | Responsibility | OS dependency |
|---|---|---|
| `WinDuo.Core` | Domain model, instance naming, port allocation, config store, policies (DPI, UAC/lock), session orchestrator, recovery state machine, GPU watchdog, controller ownership, interfaces for everything platform-specific | None |
| `WinDuo.Diagnostics` | Doctor engine, checks, reports | None (checks consume `HostCapabilities`) |
| `WinDuo.Integrations` | Command-line/config builders for SlimFreeRDP, Sunshine, TermWrap detection, HIDMaestro adapter contract, multi-Steam layout | None (generates arguments and files) |
| `WinDuo.Windows` | Windows implementations of the interfaces (WTS, process-in-session, DPI, registry, WMI) | Windows only, guarded by `[SupportedOSPlatform("windows")]` |
| `WinDuo.Service` | Worker host, `UseWindowsService`, composition root | Runs as a service only on Windows |
| `WinDuo.Cli` | `winduo` command line | Cross-platform; Windows-only commands refuse to run elsewhere |
| `WinDuo.Manager` | UI-agnostic view models for the future tray app | None |
| `drivers/WinDuo.Idd` | Study only (W7) | Windows driver |

Dependency rule (enforced by architecture tests): `Core` references nothing in the solution;
`Diagnostics`, `Integrations`, `Manager` only reference `Core`; only `Windows`, `Service`, `Cli`
may reference `WinDuo.Windows`.

## No fake production implementations

Test doubles live in test projects. On a non-Windows OS the composition root registers
`UnsupportedPlatform` implementations that **throw `PlatformNotSupportedException`** with a clear
message, so nothing can silently "succeed" on Linux. The only exception is the explicit
`--simulate` mode of the CLI, which uses a clearly labelled in-memory simulator and prints
`SIMULATION` on every line of output.

## Session lifecycle

```mermaid
stateDiagram-v2
    [*] --> Stopped
    Stopped --> Starting: start
    Starting --> Running: RDP up + Sunshine up + DPI ok
    Starting --> Faulted: step failed (rolled back)
    Running --> Degraded: health check failed
    Degraded --> Recovering: watchdog
    Recovering --> Running: recovered
    Recovering --> Faulted: max attempts reached
    Running --> Stopping: stop
    Degraded --> Stopping: stop
    Faulted --> Stopping: stop / recover
    Stopping --> Stopped
```

Start sequence (orchestrator): allocate network → ensure Windows session (RDP) → check desktop
access (#101) → normalize DPI (#154) → launch Sunshine in the session → attach controllers (#162)
→ Running. Any failure rolls back the steps already done, in reverse order.

## Security boundaries

- The service runs as `SYSTEM` because it must start processes in other sessions (`WTSQueryUserToken`
  + `CreateProcessAsUserW`) and hold DPAPI current-user-scope credentials.
- **CLI ↔ Service IPC**: `WinDuo.Cli` sends `start`, `stop`, `status`, `list`, `recover`, and
  `logs` exclusively over a versioned, length-prefixed JSON named pipe (`WinDuo.Control.v1`,
  256 KiB max frame, never falling back to local execution when the service is stopped).
  `config remove-profile` routes through the service when running (to protect active sessions) and
  falls back to local config editing only when the service is stopped; `config init/show/add-profile`
  and `doctor` execute locally. Timeouts are separated: connect `3s`, framing I/O `10s`, fast
  queries `15s`, long lifecycle operations (`start`/`stop`/`recover`) `120s`. Oversized log queries
  return the newest fitting events with a truncation notice; post-connect I/O failures or timeouts
  return CLI exit code `4` warning that the operation outcome may be unknown. On Windows,
  `WindowsPipeServerFactory` creates the pipe via `CreateNamedPipeW` with a protected DACL
  (`D:P(A;;GA;;;SY)(A;;GA;;;BA)` — `SYSTEM` `S-1-5-18` and `Administrators` `S-1-5-32-544` by SID),
  `PIPE_REJECT_REMOTE_CLIENTS`, and `FILE_FLAG_FIRST_PIPE_INSTANCE` on startup ([W]/[V]). Passwords
  never travel over the pipe or appear in logs.
- WinDuo never disables UAC, never injects into elevated processes, never touches anti-cheat
  drivers, never loads unsigned kernel drivers, never uses BYOVD.
- `winduo-*` passwords are generated, stored with DPAPI (current-user scope for `SYSTEM` +
  per-account SHA-256 entropy in a `SYSTEM`/`Administrators`-only directory), and passed to
  SlimFreeRDP through standard input (`/from-stdin:force`), never on the command line.
  The selected SlimFreeRDP build must be checked on Windows to confirm it supports
  `/from-stdin:force`; this behavior is not established by the Linux argument-builder tests.

## GPU watchdog: idle release & automatic reconnection (rearm)

When Moonlight disconnects abruptly and GPU/encoder resources remain allocated past
`IdleGpuReleaseTimeout` (default `30s`), the watchdog executes a two-phase **release-and-rearm**
cycle so the instance frees leaked GPU resources **and** returns to accepting new Moonlight
connections without requiring a manual `winduo recover`:

1. **Release**: stops the WinDuo-owned streaming host process (verified via `StopVerifiedAsync`
   against WTS session ID, executable name, and creation timestamp) and invokes
   `IGpuMonitor.ReleaseOrphanedGpuResourcesAsync`, removing the old streaming-host compensation so
   a reused PID can never be touched on later shutdown.
2. **Cooldown & Rearm**: after `IdleGpuRearmDelay` (default `2s`, giving the GPU driver time to
   tear down the previous encoder/DXGI context), the watchdog automatically spawns a fresh idle
   streaming host inside the existing Windows session (`RestartStreamingHostAsync`) and transitions
   the session back to `Running`.
3. **Anti-loop guard**: consecutive idle GPU recycles without a client connection are capped by
   `MaxIdleGpuRecyclesWithoutClient` (default `2`), resetting to `0` as soon as a client connects;
   exceeding the cap marks the session `Faulted` instead of recycling indefinitely.
4. **Concurrency & manual `stop` precedence**: all watchdog actions and `start`/`stop`/`recover`
   commands for the same instance serialize through a per-instance async gate
   (`SessionOrchestrator.ExecuteExclusiveAsync`), re-evaluating live state under the lock before
   acting so a manual `stop` issued during a watchdog cycle always leaves the session `Stopped`.

Native Windows PDH GPU/encoder/VRAM probes (`WindowsPdhGpuProbe`) and per-instance Sunshine log
client-connection probing (`SunshineLogFileClientProbe`) are implemented in C# (`[W]`/`[V]`), with
parsing and assembly tested on Linux (`[L]`). End-to-end GPU leak cleanup still requires Windows 11
validation (`[V]`).

## Display & per-session DPI normalization (#4, #154)

SDR, 1920×1080, 60 Hz, 100 % DPI is the PoC baseline. High refresh rate (≥120 Hz) needs a
virtual display per session — see [docs/IDDCX-FEASIBILITY.md](IDDCX-FEASIBILITY.md) (`#14`:
recommends deferring a custom UMDF2 `IddCx` driver until after W1–W6 Windows 11 validation,
keeping the native RDP session display as the v1 baseline and explicitly rejecting kernel
modifications or BYOVD).

### Per-session DPI decision
OpenStreamMultiSeat #154 causes black-screen capture when a session opens at 150% or 200% scaling.
Options evaluated for normalizing DPI per session without affecting the primary console user:

1. **SlimFreeRDP `/scale-desktop:100`** — sets the initial RDP scale on connect, but does not
   override pre-existing per-user registry DPI values (`AppliedDPI` / `LogPixels`) on reconnect.
2. **Undocumented `DisplayConfigSetDeviceInfo` (`-4`)** — mutates live display scale immediately,
   but relies on an undocumented Windows API and must run inside the target interactive session.
3. **Scoped `HKU\<SID>` per-user DPI write + mandatory read-back verification (chosen)** —
   `SessionDpiNormalizer` verifies via WTS that the target session belongs to a WinDuo-managed
   `winduo-*` account (strictly refusing session 0 or the primary user), writes `Win8DpiScaling=1`,
   `LogPixels`, and `AppliedDPI` strictly inside `HKU\<SID>\Control Panel\Desktop`, and immediately
   re-reads `QueryDpiScaleAsync`. It reports `Applied` **only** when the re-read confirms the target
   percentage; otherwise it returns `Failed` and logs a warning. Combined with SlimFreeRDP
   `/scale-desktop:100`, this avoids undocumented APIs and guarantees the primary user's DPI is never
   modified (`[L]` decision logic / `[W]`/`[V]` Windows effect).

## Per-session audio isolation (#6)

WinDuo isolates audio per session without installing third-party virtual audio drivers by default:

1. **Default strategy — Native RDP session audio isolation (`AudioRoutingMode.RdpNativeRedirect`)**:
   SlimFreeRDP launches with `/audio-mode:redirect` and `/sound:sys:winmm` (plus optional
   `/microphone:sys:winmm,dev:<id>`). Windows creates an isolated Remote Audio endpoint scoped to
   each `winduo-*` WTS session so Sunshine captures only that session's audio and never mixes it
   with the primary console desktop. `WindowsAudioSessionRouter` explicitly confirms
   `AudioRoutingStatus.RdpNativeRedirect` when no explicit `OutputDeviceId` is requested.
2. **Future extension point — Explicit WASAPI / virtual sink (`AudioRoutingMode.ExplicitWasapiSink`)**:
   When a profile specifies a dedicated `OutputDeviceId`, `AudioRoutingPolicy` selects
   `ExplicitWasapiSink` and delegates to an optional `IWasapiAudioSinkProvider`. If no provider is
   registered, `WindowsAudioSessionRouter` returns `AudioRoutingStatus.NotImplemented` and logs an
   honest warning (never throwing `NotImplementedException` and never faking success). Real Windows
   11 multi-seat audio isolation verification remains `[V]` (`V-REV-02`).

## Controller isolation & backend evaluation (#7, #162)

OpenStreamMultiSeat #162 occurs when a virtual or physical gamepad intended for an isolated seat
leaks into Steam or games running on the primary desktop.

### Virtualization & HID isolation options evaluated
| Option | License | Maintenance status | Assessment for WinDuo |
|---|---|---|---|
| **HIDMaestro** (`hifihedgehog/HIDMaestro`) | MIT | Actively maintained | Preferred optional per-session HID isolation backend; avoids kernel patching and BYOVD. |
| **ViGEmBus** (`nefarius/ViGEmBus`) | MIT / BSD-3-Clause | **Archived / EOL (2023)** | Still used by Sunshine for Xbox 360 (`x360`) / DS4 virtual gamepads; no upstream security updates, and without HID filtering it leaks to all sessions. |
| **HidHide** (`nefarius/HidHide`) | MIT | Maintained | Useful for hiding physical/virtual HIDs from non-target processes, but misconfiguration (e.g. whitelisting `steam.exe`) reproduces `#162`. |
| **WinDuo `ControllerOwnershipManager` + `Xbox360ControllerAdapter`** | MIT (in-repo) | Maintained by WinDuo | Enforces strict per-instance `SessionId` ownership, prevents two sessions from claiming the same session or physical device, supports disconnect/reconnect without restarting the session, and audits `#162` leak conditions (`SteamXboxFilterInStack`, `SteamWhitelistedInHidHide`, `DeferredNodeRestartDetected`). |

### Design
- `ControllerOwnershipManager` (`IControllerRouter`) owns the authoritative map of virtual and
  physical controllers per `winduo-*` instance and `WindowsSessionId`.
- `ControllerSessionHook` attaches the configured virtual profile (default `"x360"`, VID `0x045E` /
  PID `0x028E`) on session start and detaches all owned controllers on stop.
- Controller disconnects mark the controller disconnected and detach only the stale virtual handle
  without restarting or logging off the Windows session; `ReconnectForSessionAsync` re-attaches a
  fresh virtual handle in the same session.
- `WindowsControllerIsolationBackend` is `[W]`/`[V]` and must be validated on Windows 11 (`V-REG-162`).
