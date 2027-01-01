# Windows 11 Setup and Build Guide

This guide prepares a Windows 11 host to build WinDuo from source, install its independent
third-party dependencies, and run the validation checklist.

> [!NOTE]
> WinDuo has been developed and unit-tested on Linux (CachyOS). Every script and procedure below
> is prepared for first-time execution on Windows 11 and is marked `[V]` in [docs/STATUS.md](../STATUS.md).

## 1. Prerequisites

1. **Windows 11 (x64)** with Administrator access.
2. **Git for Windows** (`winget install Git.Git`).
3. **.NET 11 SDK** matching `global.json` (`11.0.101` or newer feature band).
4. **Dedicated GPU** with up-to-date WHQL drivers and SDR enabled for the baseline test.

## 2. Clone and build WinDuo

Open PowerShell (standard user is fine for building and unit tests):

```powershell
git clone <your-winduo-repo-url> WinDuo
cd WinDuo
.\scripts\build-windows.ps1
```

`build-windows.ps1` runs:
- `dotnet restore WinDuo.slnx`
- `dotnet format WinDuo.slnx --verify-no-changes --no-restore`
- `dotnet build WinDuo.slnx --no-restore -c Release`
- `dotnet test WinDuo.slnx --no-build -c Release`

## 3. Run read-only pre-flight diagnostics

Before installing any third-party tool, capture a clean baseline from an **elevated** PowerShell:

```powershell
.\scripts\diagnose-host.ps1 -Zip
```

Review `host-diagnostics.md` for:
- GPU adapter and driver version.
- Current desktop scaling (100% is the safe PoC baseline; see `#154`).
- `fDenyTSConnections` and `TermService` status.
- UAC policy values (`EnableLUA`, `ConsentPromptBehaviorAdmin`, `PromptOnSecureDesktop`).
- Free TCP ports in `48084–48110` on `127.0.0.2`.
- Informational AntiCheatGuard detection (kernel anti-cheat services may block multi-session play; WinDuo never bypasses them).

## 4. Install independent dependencies

WinDuo does **not** fork or bundle third-party binaries in Git. Install them explicitly:

```powershell
.\scripts\install-dependencies.ps1 -InstallRoot "C:\ProgramData\WinDuo\deps"
```

By default, `install-dependencies.ps1` runs in **check-only** mode and prints the exact upstream
repositories, licenses, and manual/assisted steps:
- **TermWrap** (`llccd/TermWrap`, MIT) — enables concurrent RDP sessions on Windows client SKUs.
  Use WinDuo's assisted scripts (pinned version, SHA-256 verification, explicit confirmation,
  automatic `TermService` backup, never modifies `termsrv.dll` on disk or disables Windows
  protections):
  ```powershell
  # Read-only verification:
  .\scripts\install-termwrap.ps1 -VerifyOnly

  # Assisted install (after downloading the pinned release from https://github.com/llccd/TermWrap/releases):
  .\scripts\install-termwrap.ps1 -PackagePath .\TermWrap-v1.0.2-x64.zip -ExpectedSha256 '<64-hex-sha256>'

  # Complete rollback to original TermService configuration:
  .\scripts\rollback-termwrap.ps1
  ```
  > [!IMPORTANT]
  > **Windows Licensing Notice:** Microsoft Windows 11 Home and Pro license terms may restrict
  > concurrent Remote Desktop sessions. WinDuo does not bundle TermWrap and never modifies
  > `termsrv.dll` on disk; installing TermWrap is an explicit operator choice and you are
  > responsible for complying with your Windows license terms.
- **SlimFreeRDP** (`OpenstreamCo/SlimFreeRDP`, Apache-2.0) — static headless `wfreerdp.exe` placed at
  `C:\ProgramData\WinDuo\deps\SlimFreeRDP\wfreerdp.exe`.
- **Sunshine** (`SunshineStream/Sunshine`, GPL-3.0) — installed independently (e.g.
  `C:\Program Files\Sunshine\sunshine.exe`) and launched out-of-process by WinDuo.

## 5. Install and remove the Windows Service (W3)

Publish `WinDuo.Service` first (`.\scripts\build-windows.ps1 -Configuration Release -PublishService`),
then install it from an **elevated** PowerShell. `install-service.ps1` copies the binaries into
`C:\Program Files\WinDuo\Service`, applies a `SYSTEM`/`Administrators`-only ACL, and refuses to
register binaries directly from a user-writable checkout:

```powershell
# From an elevated PowerShell:
.\scripts\install-service.ps1 -StartAfterInstall
```

To stop and cleanly remove the service (and optionally remove the installed binaries):

```powershell
.\scripts\uninstall-service.ps1 -RemoveFiles
```

## 6. Collect a diagnostic bundle for bug reports

```powershell
.\scripts\collect-diagnostics.ps1
```

This runs `diagnose-host.ps1` and packages sanitized WinDuo configuration and logs into a `.zip`
file (never copying DPAPI credential blobs or secrets).
