# SmartUpdate

SmartUpdate is a Windows-first engineering project for inspecting installed
hardware and software, evaluating update candidates, and eventually applying
carefully gated updates. It is not finished software and should be treated as
work in progress. Inventory, matching, decision, discovery, acquisition,
installation, recovery, applications, orchestration, and a WPF client are
present in different levels of completeness; broad, reliable driver discovery
and a general rollback mechanism are still unresolved.

I started this project to separate the difficult parts of updating a Windows
machine instead of treating an update as “find a newer driver and install it.”
Hardware identity, provenance, compatibility, version evidence, package
validation, authorization, and post-install verification need different
failure rules. SmartUpdate keeps those concerns separate and fails closed when
the evidence is missing.

## Design

The intended flow is:

```text
Inventory
  -> Discovery
  -> Candidate normalization
  -> Hardware compatibility matching
  -> Update decision
  -> Deterministic risk/intelligence
  -> Package acquisition and validation
  -> Explicit installation
  -> Recovery
```

The first seven stages are represented in the current code, although not every
source or package type is complete. Recovery exists as a separate boundary and
currently refuses unsupported generic rollback operations. The code does not
pretend that a missing candidate, an unavailable source, an unknown match, and
an incompatible candidate mean the same thing.

The central safety rules are:

- scanning is read-only;
- matching is deterministic and is the compatibility authority;
- source failures remain visible;
- unknown evidence remains unknown;
- packages are not downloaded or installed merely because they were discovered;
- installation requires explicit confirmation, elevation, validation, device
  rechecks, and transaction guards;
- SmartUpdate never performs an automatic reboot, bulk unattended install, or
  arbitrary package execution;
- no AI, LLM, or ML service is used.

## Current status

### Implemented

- Raw and normalized Windows inventory with versioned JSON output.
- Device classification, physical grouping, normalized hardware IDs, driver
  date handling, provenance, and inventory quality reporting.
- Deterministic driver matching using hardware and compatible IDs plus
  operating-system and architecture evidence.
- Separate driver decision and metadata-only intelligence stages.
- A shared Engine scan pipeline used by the CLI and GUI.
- Windows Update Agent discovery through the isolated WUA worker.
- Fail-closed placeholders for Microsoft Update Catalog and Lenovo discovery.
- HTTPS download policy, redirect validation, hashing, staging cleanup, INF
  validation, catalog signature verification on Windows, and provenance.
- Explicit `pnputil` installation for validated staged INF packages.
- Explicit Microsoft-sourced installation through the WUA worker when all
  existing gates pass.
- Application inventory, deterministic matching and decision logic, WinGet
  discovery when available, and MSI-only installation.
- Multi-component orchestration plans with integrity checks and explicit
  confirmation.
- WPF dashboard, source-state presentation, progress/cancellation, audit
  display, and read-only audit JSON export.

### Research or incomplete

- `docs\rollback-options.md` records supported Windows mechanisms and a
  possible future adapter. The production recovery adapter remains
  `RollbackUnavailable`; no generic rollback implementation is claimed.
- WUA is a real discovery source, but its metadata is limited. Missing version,
  signature, INF, or package identity data is not guessed.
- Microsoft Catalog and Lenovo sources intentionally return unavailable states
  because no supported integration endpoint is configured.
- WinGet updates can be reported, but the installation engine remains MSI-only.
- Real-machine WUA installation and signature verification require a disposable,
  elevated Windows environment and are not covered by ordinary unit tests.

## Architecture

The production scan composition lives in
`src\SmartUpdate.Engine\Inventory\ScanPipeline.cs`. `IScanPipeline` and
`ScanPipelineFactory` provide one composition point for CLI and GUI callers.
The pipeline collects inventory, runs `DriverScanPipeline`, evaluates
applications, and returns `SystemScanResult`.

Driver discovery is source-scoped. The default sources are the Windows Update
Agent adapter and the two fail-closed adapters noted above. Results retain
`Found`, `NotFound`, `SourceUnavailable`, `Timeout`, and related states.
`LocalInstalledDriverCandidateSource` is a test fixture and is not used to
pretend that an installed driver is an available update.

The detailed call graph is in
[`docs/current-pipeline.md`](docs/current-pipeline.md). Windows Update
validation instructions are in
[`docs/wua-validation.md`](docs/wua-validation.md), and rollback research is
in [`docs/rollback-options.md`](docs/rollback-options.md).

## Repository layout

| Path | Purpose |
| --- | --- |
| `src\SmartUpdate.Engine` | Inventory, discovery, matching, decisions, acquisition, installation, recovery, applications, and orchestration |
| `src\SmartUpdate.Cli` | Read-only scan/plan commands and explicit transaction commands |
| `src\SmartUpdate.Gui` | WPF presentation layer |
| `src\SmartUpdate.WuaWorker` | Isolated Windows Update Agent process |
| `tests\SmartUpdate.Engine.Tests` | Unit and presentation tests using fakes and in-memory providers |
| `docs` | Current pipeline, WUA validation, and rollback research |

## Build and run

Requirements: Windows and the .NET 10 SDK specified by `global.json`.

```powershell
dotnet restore SmartUpdate.Engine.sln
dotnet build SmartUpdate.Engine.sln --configuration Release
dotnet test SmartUpdate.Engine.sln --configuration Release
```

Read-only CLI commands:

```powershell
dotnet run --project src\SmartUpdate.Cli\SmartUpdate.Cli.csproj -- scan
dotnet run --project src\SmartUpdate.Cli\SmartUpdate.Cli.csproj -- app-scan
dotnet run --project src\SmartUpdate.Cli\SmartUpdate.Cli.csproj -- plan --output smartupdate-plan.json
```

`scan`, `app-scan`, and `plan` do not download or install packages. The
`install`, `app-install`, `execute`, and `recover` commands are separate,
explicit transaction boundaries and require their respective manifests,
authorization, and safety gates.

The GUI can be built or launched with:

```powershell
dotnet build src\SmartUpdate.Gui\SmartUpdate.Gui.csproj
dotnet run --project src\SmartUpdate.Gui\SmartUpdate.Gui.csproj
```

## Testing

Tests cover hardware-ID parsing, inventory normalization and grouping,
classification, driver matching and decisions, discovery state propagation,
application parsing and decisions, package validation, installation and
recovery gates, WUA worker boundaries, CLI behavior, and GUI presentation.
The normal suite uses fakes; it does not require internet access or modify
drivers. A small number of Windows integration checks are opt-in and documented
in the validation guide.

CI runs restore, Release build, and tests on `windows-latest`. Build output,
IDE caches, and test result files are excluded by `.gitignore`.

## Roadmap

1. Inventory — implemented.
2. Driver matching — implemented.
3. Update decision — implemented.
4. Driver discovery — partially implemented; WUA is available, broader
   supported sources are not.
5. Driver intelligence — implemented as deterministic metadata evaluation.
6. Package acquisition and validation — implemented with deliberate provider
   and package-type limits.
7. Installation — implemented for validated staged INF and selected WUA paths.
8. Recovery/rollback — research and fail-closed boundary; generic rollback
   remains planned.
9. Application updates — partially implemented; discovery and MSI-only
   installation are available.
10. Orchestration and GUI — implemented as explicit, safety-gated clients.

## Contributing

Contributions are welcome, but changes should follow the existing boundaries.
Compatibility decisions must remain deterministic and must stay in the matching
engine. Providers should use reliable sources and must never fabricate
candidates, versions, URLs, hashes, or availability. Unknown evidence should
remain unknown. Behavior changes need tests using fakes or in-memory data.
Installation changes must preserve explicit authorization, validation, device
rechecks, cancellation, and no-automatic-reboot rules. Read the current
pipeline document before changing scan composition.

## License

This repository currently has no explicit open-source license. Until one is
added by the project owner, normal repository access should not be interpreted
as permission to redistribute or relicense the work.
