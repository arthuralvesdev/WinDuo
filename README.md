<div align="center">

# WinDuo

**One gaming PC. Several independent Windows desktops. One Moonlight client for each.**

[![CI](https://github.com/arthuralvesdev/WinDuo/actions/workflows/ci.yml/badge.svg)](https://github.com/arthuralvesdev/WinDuo/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![.NET 11](https://img.shields.io/badge/.NET-11-512BD4.svg)](global.json)
![Status: early development](https://img.shields.io/badge/status-early%20development-orange.svg)

**English** · [Português](docs/i18n/README.pt-BR.md) · [Español](docs/i18n/README.es.md) · [简体中文](docs/i18n/README.zh-CN.md)

</div>

> [!WARNING]
> **WinDuo is not ready for gaming yet.** The orchestration code is written and unit-tested, but no
> streamed session has been started on a real Windows 11 PC. The first end-to-end test is tracked in
> [#10](https://github.com/arthuralvesdev/WinDuo/issues/10).

## What it is

WinDuo aims to let two or more people play on the same Windows 11 PC at the same time. Each person
gets a separate Windows account and desktop, streamed to a TV, laptop, phone or handheld through
[Moonlight](https://moonlight-stream.org). The main user keeps using the PC normally.

There is no virtual machine and no GPU partitioning: the sessions share one Windows installation and
one graphics card. WinDuo coordinates existing open-source tools, each running as its own process.

## How it works

```mermaid
flowchart LR
    CLI["winduo CLI"] -->|named pipe| SVC["WinDuo service"]
    SVC -->|opens| RDP["SlimFreeRDP"]
    RDP -->|local RDP, enabled by TermWrap| SES["Windows session<br/>winduo-seat1"]
    SVC -->|starts inside the session| SUN["Sunshine"]
    SES -->|screen and audio| SUN
    SUN -->|video stream| ML["Moonlight client"]
```

| Tool | Role | License |
|---|---|---|
| [TermWrap](https://github.com/llccd/TermWrap) | Allows simultaneous RDP sessions on Windows client editions | MIT |
| [SlimFreeRDP](https://github.com/OpenstreamCo/SlimFreeRDP) | Keeps each session alive without a window | Apache-2.0 |
| [Sunshine](https://github.com/SunshineStream/Sunshine) | Captures, encodes and streams each desktop | GPL-3.0 |
| [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) | Virtual controllers (planned) | MIT |

You install these tools separately. WinDuo does not bundle or modify them.

## Current state

| Area | State |
|---|---|
| Profiles, port allocation, configuration | Tested on Linux |
| CLI and service communication | Tested on Linux |
| Session start, stop and rollback | Written, awaiting Windows 11 |
| `winduo doctor` diagnostics | Partial: GPU, display and audio probes are missing ([#2](https://github.com/arthuralvesdev/WinDuo/issues/2)) |
| Watchdog that restarts failed sessions | Logic tested with simulations; GPU telemetry is missing ([#3](https://github.com/arthuralvesdev/WinDuo/issues/3)) |
| Assisted TermWrap setup | Planned ([#15](https://github.com/arthuralvesdev/WinDuo/issues/15)) |
| Audio isolation per session | Planned ([#6](https://github.com/arthuralvesdev/WinDuo/issues/6)) |
| One controller per session | Planned ([#7](https://github.com/arthuralvesdev/WinDuo/issues/7)) |
| Two Steam clients side by side | Planned ([#8](https://github.com/arthuralvesdev/WinDuo/issues/8)) |
| Graphical manager | Planned ([#13](https://github.com/arthuralvesdev/WinDuo/issues/13)) |

[docs/STATUS.md](docs/STATUS.md) lists every feature and how it was tested.

## Try it

You need [Git](https://git-scm.com) and the [.NET 11 SDK](https://dotnet.microsoft.com/download).
Building, testing and the general diagnostics work on Windows and Linux:

```bash
git clone https://github.com/arthuralvesdev/WinDuo.git
cd WinDuo
dotnet build WinDuo.slnx
dotnet test WinDuo.slnx
dotnet run --project src/WinDuo.Cli -- doctor
```

To help test a real session, use a Windows 11 PC you can afford to troubleshoot and follow the
[setup guide](docs/windows/SETUP-AND-BUILD.md), then the
[single-session guide](docs/windows/POC-SINGLE-SESSION.md).

## Commands

| Command | What it does |
|---|---|
| `winduo config init` | Creates the configuration with a default 1080p60 profile, `winduo-seat1` |
| `winduo config add-profile <name>` | Adds a profile; names start with `winduo-` |
| `winduo doctor` | Checks the PC and explains what is missing |
| `winduo start <name>` / `stop <name>` | Starts or stops a session |
| `winduo list` / `status <name>` | Shows sessions and their state |
| `winduo recover <name>` | Restarts a session that failed |
| `winduo logs [name]` | Shows recent events |

`start`, `stop`, `list`, `status`, `recover` and `logs` need the WinDuo service, which runs only on Windows.

## Limits and safety

- **Anti-cheat:** some games may refuse to run in a remote or second session. WinDuo only warns
  about anti-cheat software it finds and never tries to bypass it.
- **Windows protections:** WinDuo does not disable UAC, load unsigned drivers or patch
  `termsrv.dll` on disk. TermWrap changes how the Remote Desktop service behaves in memory, and
  installing it is your decision.
- **Licensing:** Microsoft's license terms may restrict simultaneous sessions on Windows Home and
  Pro. Check the terms that apply to you.
- **Performance:** all sessions share the same CPU, GPU, memory and video encoder.

## Documentation

[Architecture](docs/ARCHITECTURE.md) ·
[Roadmap](docs/ROADMAP.md) ·
[Research](docs/RESEARCH.md) ·
[Windows validation checklist](docs/windows/VALIDATION-CHECKLIST.md) ·
[Security](SECURITY.md)

## Contributing

The most useful help right now is testing on Windows 11: look for issues labeled
[`precisa-windows`](https://github.com/arthuralvesdev/WinDuo/labels/precisa-windows) ("needs Windows").
Issues are written in Portuguese, but English is welcome. Read [CONTRIBUTING.md](CONTRIBUTING.md) first.

## License

[MIT](LICENSE). Third-party tools keep their own licenses; see
[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
