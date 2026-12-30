# Roadmap

Priorities: P1 = needed for a first usable release, P2 = reliability, P3 = comfort / optional.
Current state of each item: [STATUS.md](STATUS.md).

| ID | Pri | Scope | Exit criteria |
|---|---|---|---|
| W1 | P1 | Repo, solution, `WinDuo.Core`, conventions, tests, `diagnose-host.ps1`, CI, architecture docs | Builds and tests pass on Linux CI and Windows CI |
| W2 | P1 | Single session: TermWrap + SlimFreeRDP + Sunshine → Moonlight, 1080p60, 100 % DPI, SDR, loopback `127.0.0.2` | Orchestration + argument/config builders tested on Linux; Windows procedure in `docs/windows/POC-SINGLE-SESSION.md` passes on real hardware |
| W3 | P1 | `WinDuo.Service`, lifecycle, `winduo-*` instances, ports, audio, profile isolation, `WinDuo.Cli` | Service installs/uninstalls via scripts; CLI drives it on Windows |
| W4 | P1 | WinDuo Doctor: hardware, GPU topology, multi-RDP, DPI, audio, ports, Sunshine, dependencies, AntiCheatGuard (informational) | Report produced on Linux (simulated host) and on Windows (real host) |
| W5 | P2 | GPU watchdog, health monitoring, recovery state machine, disconnect detection, DPI normalization | Simulated failure scenarios pass; disconnect test on Windows releases GPU |
| W6 | P2 | Controller ownership by session, HIDMaestro x360, SessionId-aware watchdog, two Steam instances | #162 regression scenario passes on Windows |
| W7 | P3 | Manager (tray, profiles, affinity, GPU selection), WinDuo.Idd feasibility | Manager view models tested; IDD decision documented |

## Sequencing notes

- W4's check engine was started alongside W1 because Doctor is the main tool for the first Windows
  test; its Windows probes stay [W]/[V].
- The IDD (W7) never blocks W1–W6. The PoC uses whatever display the RDP session provides.
