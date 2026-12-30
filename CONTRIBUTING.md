# Contributing to WinDuo

## Ground rules

1. **Clean room.** Do not paste code from OpenStreamMultiSeat, DuoStream or any other project. Do
   not read DuoStream source at all (no license). Dependencies are used as separate processes or
   libraries with compatible licenses; record each one in `THIRD_PARTY_NOTICES.md`.
2. **Honest status.** Every feature is listed in `docs/STATUS.md` with one of the categories
   [L] tested on Linux, [W] not executable on Linux, [S] simulated, [V] awaiting Windows
   validation. Never mark something as working on Windows without running it on Windows.
3. **No fake production code.** Test doubles go in `tests/`. Non-Windows hosts get implementations
   that throw `PlatformNotSupportedException`.
4. **Safety.** No anti-cheat bypass, no UAC bypass, no unsigned/vulnerable kernel drivers.

## Development

```bash
dotnet build WinDuo.slnx      # analyzers run as errors
dotnet test WinDuo.slnx
dotnet format WinDuo.slnx --verify-no-changes
```

- C# file-scoped namespaces, nullable enabled, warnings are errors.
- Windows-only code lives in `src/WinDuo.Windows` and is annotated with
  `[SupportedOSPlatform("windows")]`.
- Tests: xunit, `Method_Scenario_Result` naming. Regression tests for prior issues include the
  issue number in the test name (e.g. `Dpi154_...`).

## Commits and pull requests

- Small, logical commits with imperative subjects (`W3: add instance manager`).
- One concern per pull request; fill in the template, including the validation category.
