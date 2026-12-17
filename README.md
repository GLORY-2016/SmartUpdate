# SmartUpdate

SmartUpdate helps you diagnose driver problems on Windows PCs, including
machines that have lost network access. The desktop interface and portable
report are available in English, Arabic and French.

![SmartUpdate desktop scan](docs/dashboard.png)

**[Download SmartUpdate 0.2.0 for Windows x64](https://github.com/GLORY-2016/SmartUpdate/releases/download/v0.2.0/SmartUpdate-0.2.0-win-x64.exe)** · [Release notes and checksum](https://github.com/GLORY-2016/SmartUpdate/releases/tag/v0.2.0)

**Windows 11 and compatible Windows 10 systems.** The current
build targets .NET 10 and Windows build 17763 or later. Windows 7 and 8.1
are outside this build's target. Check [Microsoft's .NET support
matrix](https://learn.microsoft.com/dotnet/core/install/windows#supported-versions)
before deploying to an older PC. Available updates depend on the Windows
edition, servicing policy, hardware and manufacturer.

Open the downloaded EXE directly. The .NET runtime and Windows Update helper
are included and unpack into a versioned directory on first use. The EXE is
unsigned. You can verify the SHA-256 against the checksum on GitHub Releases.

## Check a PC

1. Run a scan. SmartUpdate reads Windows device information, including
   hardware IDs, the installed driver and Device Manager problem codes.
2. Open the driver list. Filter by devices with problems or available
   offers. Check the device name, provider and version before acting.
3. For a Windows Update offer, open **Optional updates** and select the
   driver in Windows Settings. Older builds may open the main Windows Update
   page. Windows controls the download, installation and restart prompts.
4. Use the separate **Windows Update** check for software and system updates.
   The applications view lists locally installed programs. Desktop scans
   skip WinGet discovery and never upgrade apps automatically.

On eligible peripherals, **Update driver…** opens the [Windows driver
wizard](https://learn.microsoft.com/windows/win32/api/newdev/nf-newdev-dishowupdatedevice).
This requires explicit confirmation and a native, already-elevated build.
SmartUpdate checks the current device identity and problem code again.
The wizard lets you review a local driver folder or use Windows search.
No driver is preselected. Recheck the device after the wizard completes.
If a restart is needed, save your work and restart manually.

The scan works across PC brands. Windows Update Agent searches for the
current machine. SmartUpdate compares the results with each eligible device,
including physical adapters using generic Microsoft drivers. It also offers
links to recognized PC and component manufacturers and Microsoft Update
Catalog searches for supported hardware IDs. These are manual lookups.
SmartUpdate ships no driver database and cannot guarantee a package for
every device.

## How to read a result

| Finding | What it means |
| --- | --- |
| Missing driver | Windows reports Code 28. |
| Device problem | Windows reports another device error. For example, Code 22 means the device is disabled. |
| Newer version | An exact hardware ID match has a higher comparable version from the same provider. |
| Windows Update offer | Windows lists a matching driver. Its version may be unknown. |
| No offer | The checked sources returned no matching upgrade. The manufacturer may have additional packages. |
| Unavailable or needs review | A source failed or the available evidence was insufficient. |

## When the network driver is missing

Use **Offline tools** to save an HTML report to a USB drive. Open it on a connected
PC, follow the official support links and verify the model, hardware ID,
Windows version and architecture. Transfer the manufacturer's signed package
back to the original PC.

The report opens offline and omits Windows serial numbers, device instance
paths and installed application records. It includes the PC model, Windows
build, device details and eligible product-level hardware IDs. Review it
before sharing. Following a Catalog link sends the displayed hardware ID
to Microsoft.

You can also search an extracted local driver folder for exact hardware ID
matches in compatible INF model sections. This lookup only identifies files
for review. It does not validate signatures, execute installers or change
drivers.

## Build and test

Use Windows and the .NET 10 SDK selected by `global.json`. Run these
commands from the repository root.

```powershell
dotnet restore SmartUpdate.Engine.sln
dotnet build SmartUpdate.Engine.sln --configuration Release --no-restore
dotnet test SmartUpdate.Engine.sln --configuration Release --no-build
dotnet run --project src\SmartUpdate.Gui --configuration Release --no-build
```

The CLI also offers read-only scans and planning. Its application discovery
can query WinGet when available. Desktop scans use local app inventory only.

```powershell
dotnet run --project src\SmartUpdate.Cli -- scan
dotnet run --project src\SmartUpdate.Cli -- app-scan
dotnet run --project src\SmartUpdate.Cli -- plan --output smartupdate-plan.json
```

Keep the Windows Update worker alongside the application. The automated tests
use fixtures and simulated sources. A passing test run does not establish
hardware coverage or verify a live installation.

## Build the downloadable EXE

From the repository root in PowerShell, run
`./scripts/Publish-Release.ps1`. It builds the Windows x64 runtime and worker
into the desktop download, includes the license notices and tests the actual
EXE in isolation without scanning the PC. The EXE and its SHA-256 file are
written to `bin/release/<version>`. To run a separate check, invoke the
download with `--verify-package` and check its exit code. Zero indicates
that the dashboard, worker and notices were verified.

For a GitHub release, match the desktop version with a tag such as
`v0.2.0` and add the corresponding release notes under `docs/releases/`.
The release workflow tests the source, builds the EXE on Windows and checks
its checksum before publishing both files to the tagged release.

## Build a portable folder

Run the following from the repository root with the SDK installed.

```powershell
.\scripts\Publish-Portable.ps1 -Runtime win-x64 -Component Gui
```

The script creates a self-contained folder under `bin/portable`.
Keep all files together and launch `SmartUpdate.Gui.exe`.
An SDK is unnecessary on the destination PC. Native x86 and ARM64 builds
can be requested using `win-x86` and `win-arm64`. Each build requires separate
hardware testing. The Windows executable is currently unsigned.

## Engineering notes

The desktop app hands installation decisions to Windows. Separate CLI and
engine paths exist for explicitly authorized, validated INF packages, selected
Windows Update transactions and MSI packages. A scan alone produces no
installation authorization. General driver rollback remains unavailable.

- [Scan architecture and data sources](docs/current-pipeline.md)
- [Windows Update validation checklist](docs/wua-validation.md)
- [Rollback research](docs/rollback-options.md)
- [Contributing](CONTRIBUTING.md)

When contributing a device or source fix, add a test with synthetic IDs
and the expected outcome. Keep unknown versions unknown and source failures
visible. Please remove serial numbers, device instance paths and personal
details from issue reports.

## License

SmartUpdate is open source under the [MIT License](LICENSE).
Copyright © 2026 Oussema Nouri. Bundled dependencies retain their own
[licenses and notices](THIRD-PARTY-NOTICES.md).
