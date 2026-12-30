# Third-party notices

WinDuo does not currently redistribute any third-party binaries or source. The tools below are
installed separately by the user (or, in future, by an installer that must then ship these notices
and license texts).

| Component | License | Source | Relationship |
|---|---|---|---|
| TermWrap | MIT | https://github.com/llccd/TermWrap | Detected only |
| SlimFreeRDP (FreeRDP 3.33.0, OpenSSL 3.6.5) | Apache-2.0 | https://github.com/OpenstreamCo/SlimFreeRDP | Launched as a separate process |
| Sunshine | GPL-3.0 | https://github.com/SunshineStream/Sunshine | Launched as a separate process; not linked |
| HIDMaestro | MIT | https://github.com/hifihedgehog/HIDMaestro | Planned optional backend |

NuGet packages used at build/test time (Microsoft.Extensions.*, xunit, coverlet,
Microsoft.NET.Test.Sdk) are MIT or Apache-2.0; run `scripts/audit-licenses.sh` for the current list.
