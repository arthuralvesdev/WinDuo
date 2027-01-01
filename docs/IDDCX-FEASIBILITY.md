# WinDuo.Idd Feasibility Study: Custom UMDF2 IddCx Virtual Display (#14)

Status: **Decision study complete (no Windows driver code written or shipped).**
Target platform: Windows 11 23H2 / 24H2 / 26H2 (x64, Secure Boot + HVCI enabled).

## 1. Executive Summary & Recommended Decision

**Recommendation: Do NOT build or ship a custom `WinDuo.Idd` driver for v1 (W1–W6).**

Keep the **native RDP session display** (provided by Windows Terminal Services + SlimFreeRDP +
TermWrap at 1920×1080 @ 60 Hz, 100 % DPI, SDR) as WinDuo's supported baseline, and treat a custom
UMDF2 `IddCx` indirect display driver as a **deferred, optional v2+ initiative** gated on clear
funding and Windows 11 validation milestones.

### Key reasons
1. **Zero driver-signing & Secure Boot friction for v1**: the RDP session display requires no custom
   signed driver package, no Partner Center Hardware Dashboard enrollment, and no EV HSM renewal.
2. **Sufficient for the PoC and multi-seat core**: 1080p60 SDR already validates multi-session
   isolation, GPU watchdog release-and-rearm, DPI normalization (`#4`, `#154`), secure desktop
   handling (`#5`, `#101`), audio isolation (`#6`), controller ownership (`#7`, `#162`), and
   multi-Steam (`#8`).
3. **High fixed cost & Windows-only maintenance**: even a minimal UMDF2 `IddCx` driver requires a
   Windows-only C++/WDK build pipeline, EV code-signing / Partner Center attestation signing, and
   ongoing regression testing across Windows 11 feature updates (24H2 / 26H2 WDDM changes).
4. **Per-session scoping is non-trivial**: WDDM/IddCx virtual monitors attach at the host graphics
   adapter level rather than natively inside a single WTS session; isolating displays cleanly across
   concurrent RDP sessions adds significant architecture risk beyond writing a basic sample driver.

---

## 2. Technical Comparison: RDP Session Display vs Custom UMDF2 IddCx

| Dimension | Native RDP Session Display (Baseline) | Custom UMDF2 `IddCx` Driver (`WinDuo.Idd`) |
|---|---|---|
| **Architecture** | Built-in Windows Remote Display Driver (`RdpIdd`) created automatically per WTS/RDP session via SlimFreeRDP | User-mode Indirect Display Driver (`WUDFHost.exe`, WDF/UMDF2, `IddCx` 1.8 / 1.10+) backed by `SwDeviceCreate` |
| **Max refresh rate** | Typically capped at **60 Hz** (30–60 Hz depending on RDP policy/client) | Arbitrary modes (**120 Hz / 144 Hz / 240 Hz**) via EDID / mode list |
| **Custom resolutions & aspect ratios** | Flexible via SlimFreeRDP `/w:` `/h:`, but constrained by RDP display pipeline | Full client-matched modes (ultrawide, Steam Deck 1280×800, 1440p120, 4K120) |
| **HDR / 10-bit color** | SDR baseline (HDR not reliable over headless RDP) | Supported in `IddCx` 1.10+ (Windows 11 22H2+ / WDDM 3.1+) |
| **Per-session isolation** | **Native**: each WTS session automatically gets its own isolated virtual display | **Complex**: WDDM/IddCx monitors are host-global by default; requires careful adapter/session routing to avoid exposing extra monitors on the primary desktop |
| **DPI scaling (`#154`)** | Handled via SlimFreeRDP `/scale-desktop:100` + scoped `HKU\<SID>` normalization | Still requires per-session DPI normalization; custom EDID physical dimensions can help default to 100 % |
| **GPU adapter binding** | Uses host WDDM GPU for DirectX/NVENC/AMF/QSV inside the session (`[V]`) | Explicit adapter LUID selection via `IDDCX_ADAPTER_CAPS` / `IddCxAdapterInitAsync` |
| **Signing & Secure Boot** | Signed by Microsoft (inbox Windows component) | Requires **Microsoft Attestation Signing** or **WHQL** via Partner Center + EV certificate |
| **Build environment** | Cross-platform C# (`WinDuo.Core` / `WinDuo.Integrations` / `WinDuo.Service`) | Windows-only C++ / Visual Studio + WDK (`IddCx` headers/libs); cannot compile on Linux |
| **Crash blast radius** | Contained to the single RDP session | User-mode `WUDFHost.exe` crash (no kernel BSOD), but can trigger DWM/GPU reset across sessions |

---

## 3. Signing, Attestation, Installation & Security Boundaries

### 3.1 Hard Security Non-Negotiables (Explicitly Rejected)
WinDuo **explicitly rejects**:
- **Any kernel-mode modifications or unsigned kernel drivers** (no KMDF hooks, no patching `dxgkrnl.sys` or `win32k.sys`).
- **BYOVD (Bring Your Own Vulnerable Driver)** or loading third-party vulnerable signed drivers to bypass Windows Driver Signature Enforcement (DSE).
- **Enabling Windows Test Signing mode (`bcdedit /set testsigning on`)** or disabling Secure Boot / HVCI / Kernel DMA Protection on user machines.
- **Silently installing self-signed certificates** into `LocalMachine\Root` / `TrustedPublisher` as a default installation path.

If WinDuo ever ships `WinDuo.Idd`, it **must** be a **user-mode UMDF2 (`IddCx`) driver** signed through
Microsoft's official Partner Center pipeline.

### 3.2 Signing & Certification Path
1. **Organization identity & EV Code Signing (HSM / Hardware Token)**:
   - Required to enroll in the **Microsoft Partner Center Hardware Program** (individual personal
     accounts are not accepted; requires a registered legal entity / business identity + EV
     certificate stored on a FIPS 140-2 Level 2+ HSM or cloud HSM).
2. **Microsoft Attestation Signing (minimum viable production path)**:
   - Submit the EV-signed `.cab` package containing `.inf`, `.dll` (UMDF2), and `.cat` to Partner
     Center for **Attestation Signing** (Windows 10/11 x64).
   - Microsoft countersigns the driver so it loads cleanly with **Secure Boot** and **HVCI** enabled
     without Test Signing.
   - Limitation: attestation-signed drivers are distributed directly by WinDuo (not via Windows
     Update) and still require administrator elevation during installation.
3. **WHQL / HLK Certification (enterprise / Windows Update path)**:
   - Requires running the **Windows Hardware Lab Kit (HLK)** test suite on physical Windows 11 test
     hardware and submitting `.hlkx` logs to Partner Center.
   - Higher setup and per-release effort, justified only if broad unattended distribution via
     Windows Update is needed.

### 3.3 Installation, Upgrade & Rollback
- **Install**: `pnputil /add-driver WinDuoIdd.inf /install` (elevated) + software device creation
  via `SwDeviceCreate` from `WinDuo.Service` (`SYSTEM`), so virtual monitors exist only while
  sessions need them and disappear cleanly when stopped.
- **Upgrade**: versioned driver package (`DriverVer`) with graceful session drain before replacing
  the UMDF binary.
- **Rollback / Uninstall**: `pnputil /delete-driver oemXX.inf /uninstall /force` plus automatic
  fallback to the native RDP session display if `WinDuo.Idd` fails to initialize.

---

## 4. Maintenance Burden & Risk Analysis

| Risk / Burden | Impact | Mitigation |
|---|---|---|
| **Windows 11 feature updates (24H2 / 26H2+)** | WDDM / `IddCx` behavioral changes or HDR/swapchain regressions | Pin supported `IddCx` version (1.10+), keep RDP display fallback always functional |
| **Anti-cheat false positives** | Low for signed UMDF2 display drivers (unlike kernel input/memory drivers), but still possible | Strictly signed via Microsoft Partner Center; zero kernel hooks; `AntiCheatGuard` stays informational |
| **Orphaned virtual monitors on crash** | Extra phantom display left on primary desktop if service crashes | Use `SwDeviceCreate` with `SWDeviceCapabilitiesDriverRequired` so Windows tears down the software device automatically if `WinDuo.Service` exits |
| **Dual-toolchain CI complexity** | Requires Windows runners with Visual Studio C++ + WDK + signing HSM access | Keep `drivers/WinDuo.Idd` completely decoupled from the main `.NET` solution (`WinDuo.slnx`) |

---

## 5. Cost & Effort Estimate

All figures are planning estimates (USD) for a small open-source / indie maintainer team:

### 5.1 Recurring Direct Costs
| Item | Estimated Cost | Notes |
|---|---|---|
| Business entity / DUNS verification (if not already registered) | $100 – $500 one-time | Required by Microsoft Partner Center Hardware Program |
| EV Code Signing Certificate (cloud HSM or FIPS hardware token) | **$350 – $700 / year** | Required for Partner Center enrollment and `.cab` submission |
| Microsoft Partner Center Hardware Program | $0 (no annual fee) | Requires active EV cert / verified organization |
| Dedicated physical Windows 11 HLK test machine (only if WHQL) | $0 (existing host) – $1,000 | Optional unless pursuing WHQL over Attestation Signing |

### 5.2 Engineering Effort
| Phase | Estimated Effort | Deliverables |
|---|---|---|
| **Phase 1 — Minimal UMDF2 `IddCx` 1.10 prototype** | 2 – 3 weeks | C++/WDF driver, dynamic mode list (1080p/1440p/4K @ 60–144 Hz), `SwDeviceCreate` control pipe from `WinDuo.Service`, clean teardown |
| **Phase 2 — Multi-seat isolation & HDR/DPI hardening** | 2 – 4 weeks | Adapter LUID binding, swapchain frame pacing, `#154` DPI stability, clean behavior on lock/UAC (`#101`) and service crash |
| **Phase 3 — Attestation Signing, installer & rollback** | 1 – 2 weeks | Automated WDK build, `.cab` packaging, Partner Center submission workflow, `install-idd.ps1` / `rollback-idd.ps1`, Doctor check |
| **Ongoing maintenance** | ~2 – 4 days / Windows release | WDK updates, EV cert renewal, Windows 11 Insider / feature-update validation |
| **Total initial investment** | **5 – 9 engineering weeks + ~$350–$700/yr** | Not counting optional WHQL HLK certification (+2–3 weeks) |

---

## 6. Trigger Criteria to Revisit `WinDuo.Idd`

WinDuo should revisit building `WinDuo.Idd` only when **all** of the following are true:
1. W1–W6 have passed real-hardware Windows 11 validation (`docs/windows/VALIDATION-CHECKLIST.md`)
   using the native RDP session display.
2. Users demonstrably hit the **60 Hz RDP ceiling** or require **HDR / custom ultrawide modes**
   that cannot be satisfied by the RDP session display.
3. Funding and a verified organization entity are in place to sustain annual **EV Code Signing +
   Microsoft Attestation Signing** without ever falling back to test-signing or unsigned drivers.
