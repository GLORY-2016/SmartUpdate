# How a scan works

## Inventory and discovery

`ScanPipeline` in `src/SmartUpdate.Engine/Inventory` composes the hardware
and application checks. The CLI uses it for `scan`, `app-scan` and `plan`.
The desktop client presents device findings through `DriverDiagnostics`.

1. `WindowsInventoryCollector` joins Windows Plug and Play devices with
   signed-driver records by device instance ID. A device still appears when
   no driver record exists. `InventoryNormalizer` retains the original
   hardware IDs, classifies the device and records Windows problem codes.
2. `DriverScanPipeline` runs one machine-wide search using
   `WindowsUpdateDriverDiscoverySource`. The representative device supplies
   platform information. It does not limit the WUA query to a brand or model.
   Offers from the same publisher remain distinct by update ID and revision.
3. `DriverMatchingEngine` evaluates the returned candidates separately for
   each eligible device. It checks the complete list of literal hardware IDs
   before trying weaker PCI matches. It never treats equal vendor and product
   numbers across different buses as a literal match.
4. `DriverUpdateDecisionEngine` compares available versions.
   `DriverIntelligenceEngine` evaluates risks separately. A missing version
   leaves the version relationship unknown.
5. A full scan runs WinGet discovery alongside driver discovery using
   `winget list --upgrade-available`. A local maintenance scan skips both
   online sources. Discovery never authorizes installation.
6. The desktop client checks local paths and records a snapshot for
   comparison. Incomplete inventories limit which changes can be inferred.
   Stored scans cannot provide installation or download instructions.
7. **Update app** requires explicit approval and a fresh match for one
   WinGet ID, installed version and target version. The client checks the
   installed version again when WinGet finishes.

## Device findings

`DriverDiagnostics.Analyze` joins decisions with the inventory. Device
Manager Code 28 indicates a missing driver. Other positive problem codes
retain their Windows meaning. A device problem can coexist with an offer.

The desktop view requires an exact hardware ID and a comparable higher
version from the same provider for `Newer`. An exact Windows Update match
without proof of a higher version can appear as `OfficialOffer`.
`Unavailable`, `Uncertain` and `NoOffer` distinguish a failed search,
insufficient evidence and a completed search with no matching upgrade.
These findings grant no installation permissions.

## User actions and boundaries

| Action | Implementation |
| --- | --- |
| Review drivers | `WindowsUpdateCenter.OpenSettings` opens Optional updates where supported, with Windows Update as the fallback. Windows controls the selection. |
| Update one peripheral | After confirmation, `DeviceWizard` checks administrator rights, architecture, current PnP instance, hardware ID, device class and problem code. The native Windows wizard controls package selection. Critical devices and firmware are excluded. |
| Check Windows updates | A separate `WindowsUpdateCenter.ScanAsync` call launches the worker in `software-scan` mode. |
| Find support | A fixed list of official HTTPS portals is selected from PC and component evidence. Catalog searches use an escaped product-level hardware ID. No support website is scraped. |
| Export HTML | `OfflineDriverReport` writes a script-free report with selected device fields and allowlisted links. It excludes serial numbers and device instance paths. |
| Inspect a local folder | `LocalDriverFolder` scans bounded local directories for literal INF model IDs on the current architecture. Results are informational. |
| Generate a CLI plan | `OrchestrationPlanBuilder` requires validated packages to create executable items. Discovery alone supplies none. |

The old Microsoft Catalog and Lenovo adapters remain explicit unavailable
stubs for compatibility tests. Neither is a default discovery source.
`LocalInstalledDriverCandidateSource` is a test fixture. No local driver
database is bundled.

Explicit CLI installation paths are separate from the desktop review flow.
They require their own authorization and validation. Generic rollback
remains unavailable. See [Windows Update validation](wua-validation.md)
and [rollback research](rollback-options.md).
