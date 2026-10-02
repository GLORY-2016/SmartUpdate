# Current production pipeline

This document describes the implementation currently in the repository. The
source code is authoritative; this file is not a design proposal.

## Call flow

```text
CLI scan / CLI plan / CLI app-scan
                 |
GUI SmartUpdateUiService.ScanAsync
                 |
        ScanPipelineFactory.Create
                 |
             IScanPipeline
                 |
       ScanPipeline.RunAsync
                 |
  InventoryCollector.CollectAsync
                 |
  DriverScanPipeline.RunAsync
                 |
 DriverDiscoveryEngine.DiscoverAsync
   |             |              |
 WUA source   Catalog stub   Lenovo stub
                 |
 DriverMatchingEngine.MatchDevice (per eligible device)
                 |
 DriverUpdateDecisionEngine.Evaluate
                 |
 DriverIntelligenceEngine.EvaluateAsync
                 |
 ApplicationDiscoveryEngine.DiscoverAsync
                 |
 ApplicationMatchingEngine -> ApplicationDecisionEngine
                 |
 ApplicationIntelligenceEngine
                 |
             SystemScanResult
                 |
 CLI formatting / GUI rendering / OrchestrationPlanBuilder
```

## Entry points and composition

- `src\SmartUpdate.Cli\CliApplication.cs`
  - `RunScanAsync`, `RunPlanAsync`, and `RunApplicationScanAsync` call the
    injected `IScanPipeline`.
- `src\SmartUpdate.Gui\SmartUpdateUiService.cs`
  - `ScanAsync` calls the injected `IScanPipeline`.
- `src\SmartUpdate.Engine\Inventory\ScanPipeline.cs`
  - `IScanPipeline`, `ScanPipeline`, `SystemScanResult`, and
    `ScanPipelineFactory` are the single composition point.
  - The default collector is `WindowsInventoryCollector`.
  - The default driver sources are created by `DriverScanPipeline`:
    `WindowsUpdateDriverDiscoverySource`, the fail-closed Microsoft Update
    Catalog adapter, and the fail-closed Lenovo adapter.
  - Application sources are created by `ApplicationProviderFactory`.

## Processing stages

`ScanPipeline.RunAsync` first collects raw and normalized inventory. It then
passes eligible normalized devices to `DriverScanPipeline`. That pipeline
builds one representative discovery request, invokes
`DriverDiscoveryEngine.DiscoverAsync` once for the configured sources, and
matches the returned candidate set against each eligible device. Decisions and
deterministic intelligence are evaluated after matching.

The same scan then runs `ApplicationDiscoveryEngine.DiscoverAsync`. Each
installed normalized application is matched against the discovered candidates,
evaluated by `ApplicationDecisionEngine`, and passed through
`ApplicationIntelligenceEngine`. No source failure is converted into a
no-update result.

`CliApplication.RunPlanAsync` and
`SmartUpdateUiService.BuildPlan` pass the scan's driver intelligence,
application intelligence, and discovery result to `OrchestrationPlanBuilder`.
Plan generation does not download or install packages.

## Candidate sources

Production driver sources are the three sources constructed in
`DriverScanPipeline.DefaultSources`: WUA plus the two fail-closed adapters.
`LocalInstalledDriverCandidateSource` exists only in
`src\SmartUpdate.Engine\Matching\LocalInstalledDriverCandidateSource.cs` and
is not referenced by the production scan pipeline.

Tests use in-memory `IDriverDiscoverySource` implementations and injected
`IScanPipeline` fakes. They do not use installed drivers as fabricated update
candidates.

## Honest states and limitations

`DriverDiscoverySourceResult.Status` and
`ApplicationDiscoveryResult.Status` remain source-scoped. `Found`,
`NotFound`, `SourceUnavailable`, `Timeout`, `NetworkError`, and cancellation
are preserved for callers. A scan can complete with zero candidates.

The WUA source remains metadata-limited and all package acquisition,
validation, installation, and recovery remain separate gated operations.
The Catalog and Lenovo adapters intentionally return fail-closed unavailable
states. This stage does not add providers, change WUA behavior, or fabricate
candidate metadata.

Future Stage B work is outside this document and must address only the WUA
ground-truth/property validation requested for that stage.
