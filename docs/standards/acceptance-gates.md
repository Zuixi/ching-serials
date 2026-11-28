# Acceptance Gates & Imperative Verification Standard

> Quality cannot rely on memory or goodwill. Every standard in Ching Serials is backed by an **imperative, reproducible command** executed identically by local developers, AI agents, Git hooks, and GitHub Actions CI.

---

## 1. Single Universal Command (`scripts/verify.ps1`)

All quality checks flow through one entrypoint:

```powershell
pwsh scripts/verify.ps1 -Doctor        # Preflight check: .NET 10 SDK, Windows SDK, git hooks, com0com env
pwsh scripts/verify.ps1 -Docs          # Documentation integrity: zero broken links, English-only docs, package license guard
pwsh scripts/verify.ps1 -Format        # Auto-fix code formatting via dotnet format
pwsh scripts/verify.ps1 -Fast          # Gate 1 (Mandatory before EVERY commit / agent handoff)
pwsh scripts/verify.ps1 -Full          # Gate 2 (Mandatory before milestone completion / PR merge / CI)
pwsh scripts/verify.ps1 -Release       # Gate 3 (Full gate + portable ZIP + SHA256SUMS)
pwsh scripts/verify.ps1 -Milestone M1  # Scoped milestone verification filter
```

Every run prints a structured `[PASS] / [FAIL] / [SKIP]` summary table and returns:
- Exit code `0`: All required checks passed.
- Exit code `!= 0`: At least one gate failed, with the exact failing step and remediation command printed.

---

## 2. Three-Tier Acceptance Gates

### Gate 1 — Fast Gate (`pwsh scripts/verify.ps1 -Fast`, target `< 30s`)
**Mandatory before every commit and every AI agent task handoff.** An agent MUST NOT mark a task `[x]` or claim completion until Gate 1 exits with `0`.

| Check | Enforcement Mechanism | Failure Condition |
|---|---|---|
| **Doc & Hygiene Guard** | `verify.ps1 -Docs` | Any broken relative link in `AGENTS.md`/`docs/**`, unintended CJK in `docs/**`, or unapproved/GPL package in `Directory.Packages.props` |
| **Formatting Guard** | `dotnet format --verify-no-changes` | Any diff against `.editorconfig` |
| **Compile & Analyzer Lock** | `dotnet build -c Release -p:Platform=x64` with `TreatWarningsAsErrors=true` & `EnforceCodeStyleInBuild=true` | Any compiler warning, nullable warning, or elevated `.editorconfig` violation |
| **Core & Guard Test Suite** | `dotnet test tests/ChingSerials.Core.Tests` | Any failing unit test, `ArchitectureGuardTests` violation, or `LocalizationGuardTests` violation |

### Gate 2 — Full / Milestone Gate (`pwsh scripts/verify.ps1 -Full`)
**Mandatory when closing any milestone (`M0`–`M5`) and in GitHub Actions CI.**

Includes everything in Gate 1, plus:

| Check | Enforcement Mechanism | Failure Condition |
|---|---|---|
| **Core Code Coverage** | XPlat Code Coverage (`coverlet.collector`) on `ChingSerials.Core` | Line coverage `< 80%` on pure Core blocks (`Processing`, `Session`, `Storage`, `Automation`) once implemented (`M2+`) |
| **Virtual-Port Integration Tests** | `dotnet test tests/ChingSerials.IntegrationTests` | Any failure when `CHINGSERIALS_TEST_PORT_A/B` are set (cleanly skipped when hardware/com0com env vars are absent) |
| **WinUI 3 Self-Contained Publish Smoke** | `dotnet publish src/ChingSerials.App -c Release -r win-x64 --self-contained` | Missing `ChingSerials.App.exe`, `resources.pri`, or compiled `.xbf` files in publish output |

### Gate 3 — Release Gate (`pwsh scripts/verify.ps1 -Release`)
**Mandatory before tagging a public release.**

Includes everything in Gate 2, plus:
1. Clean portable ZIP archive (`ChingSerials-<version>-win-x64-portable.zip`) + `SHA256SUMS.txt`.
2. `THIRD-PARTY-NOTICES.md` audited against every entry in `Directory.Packages.props`.
3. Every item in the [Pre-Release Manual Test Matrix](../testing/test-strategy.md#5-pre-release-manual-test-matrix) executed and checked off.

---

## 3. Compile-Time & Structural Locks

1. **SDK Pin (`global.json`)**: Locks the `.NET 10` SDK major version (`rollForward: latestFeature`).
2. **Global MSBuild Locks (`Directory.Build.props`)**: Applies `Nullable=enable`, `ImplicitUsings=enable`, `TreatWarningsAsErrors=true`, `EnforceCodeStyleInBuild=true`, `EnableNETAnalyzers=true`, and `AnalysisLevel=latest-recommended` across every project automatically.
3. **Central Package Management (`Directory.Packages.props`)**:
   - Individual `.csproj` files MUST NOT specify `Version="..."` on `<PackageReference>`.
   - All dependencies and versions are centrally reviewed and locked in `Directory.Packages.props`.
   - Every third-party package MUST use a permissive OSI license (`MIT`, `Apache-2.0`, `BSD-2/3-Clause`, `Ms-PL`). **GPL / AGPL / unlicensed packages are forbidden.**
4. **Automated Guard Tests (implemented starting in `M0` / `M3`)**:
   - `ArchitectureGuardTests`: verifies `ChingSerials.Core` has zero references to `Microsoft.WindowsAppSDK`, `Microsoft.UI.*`, `WinRT.Runtime`, `System.Management`, or `System.IO.Ports`; verifies UI `Blocks/*` and `Panels/*` do not directly reference each other's namespaces.
   - `LocalizationGuardTests`: verifies 100% key parity between `en-US/Resources.resw` and `zh-CN/Resources.resw` and scans `App/**/*.xaml` for hardcoded display text.

---

## 4. Local Git Hooks (Zero-Friction Enforcement)

Repository-managed hooks live in `.githooks/`. Activate once per clone:

```powershell
git config core.hooksPath .githooks
```

- **`.githooks/pre-commit`**: Runs `pwsh scripts/verify.ps1 -Docs` (and fast format verification once `.sln` exists).
- **`.githooks/pre-push`**: Runs `pwsh scripts/verify.ps1 -Fast`.

---

## 5. Agent Completion Rule (Non-Negotiable)

Before any AI agent reports a task as finished or checks `[x]` in `docs/tasks/M*.md`:
1. Run `pwsh scripts/verify.ps1 -Fast` (or `-Docs` for doc-only tasks before `M0`, `-Full` for milestone closeouts).
2. Confirm exit code `0` and paste/summarize the verified check summary in the handoff note.
3. Never bypass hooks with `--no-verify` or suppress warnings with `#pragma warning disable` unless documented with a concise technical rationale.
