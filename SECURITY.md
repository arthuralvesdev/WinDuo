# Security policy

## Reporting

Please report vulnerabilities privately through GitHub Security Advisories on this repository
(*Security → Report a vulnerability*). Do not open public issues for security problems.

## Scope and design commitments

WinDuo's service runs as `SYSTEM` and creates local accounts and sessions, so it is security
sensitive. The project commits to:

- No bypass of UAC, Secure Desktop, Windows lock screen, anti-cheat, or driver signing.
- No kernel-mode GPU manipulation and no vulnerable-driver (BYOVD) techniques.
- Generated `winduo-*` account passwords are stored with DPAPI and never written to logs or
  command lines.
- The control channel between CLI/Manager and service accepts only local Administrators.
- Third-party tools that change system trust (for example HIDMaestro's self-generated driver
  signing certificate, TermWrap's Terminal Services patching) are opt-in and reported by
  WinDuo Doctor.

## Supported versions

Pre-release; only `main` receives fixes.
