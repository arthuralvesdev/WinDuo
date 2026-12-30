# WinDuo

**Run several independent Windows desktops on one gaming PC and stream each one to its own
Moonlight client.**

> [!WARNING]
> Early development. WinDuo has **not** been run on Windows yet. Everything that touches Windows
> sessions, RDP, GPUs, UAC or drivers is unvalidated. See [docs/STATUS.md](docs/STATUS.md).

WinDuo is an original, clean-room project. It orchestrates proven open-source tools as separate
processes instead of forking them:

| Need | Tool | License |
|---|---|---|
| Concurrent RDP sessions on Windows client editions | [TermWrap](https://github.com/llccd/TermWrap) | MIT |
| Keeping each session alive headlessly | [SlimFreeRDP](https://github.com/OpenstreamCo/SlimFreeRDP) | Apache-2.0 |
| Capture, encoding, streaming | [Sunshine](https://github.com/SunshineStream/Sunshine) | GPL-3.0 (separate process) |
| Virtual controllers (planned) | [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) | MIT |

WinDuo itself owns the orchestration: the Windows service, session lifecycle, port and loopback
allocation, configuration and profiles, WinDuo Doctor, the GPU watchdog, controller ownership, the
CLI and (later) the tray manager.

## Status at a glance

| Milestone | State |
|---|---|
| W1 Foundation | see [STATUS](docs/STATUS.md) |
| W2 Single-session PoC | see [STATUS](docs/STATUS.md) |
| W3 Service + CLI | see [STATUS](docs/STATUS.md) |
| W4 Doctor | see [STATUS](docs/STATUS.md) |
| W5 GPU watchdog | see [STATUS](docs/STATUS.md) |
| W6 Controller isolation | see [STATUS](docs/STATUS.md) |
| W7 Manager / IDD | see [STATUS](docs/STATUS.md) |

## Building (any OS with .NET 11 SDK)

```bash
dotnet build WinDuo.slnx
dotnet test WinDuo.slnx
dotnet format WinDuo.slnx --verify-no-changes
```

The Windows service only runs on Windows 11. On Linux and macOS you can build everything and run
the OS-independent tests.

## Documentation

- [Architecture](docs/ARCHITECTURE.md)
- [Research: dependencies, licenses, prior issues](docs/RESEARCH.md)
- [Roadmap](docs/ROADMAP.md)
- [Implementation status](docs/STATUS.md)
- [Windows 11 setup and validation](docs/windows/)
- [Contributing](CONTRIBUTING.md) · [Security](SECURITY.md) · [Third-party notices](THIRD_PARTY_NOTICES.md)

## What WinDuo will not do

Bypass anti-cheat, disable UAC or other Windows protections, load unsigned or vulnerable kernel
drivers, or manipulate GPUs from kernel mode.

## License

MIT — see [LICENSE](LICENSE). Third-party tools keep their own licenses.
