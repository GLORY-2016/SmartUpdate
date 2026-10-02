# Windows Update Agent validation

The WUA integration is Windows-only. Scanning remains read-only. An explicitly
authorized Microsoft candidate may be installed through the isolated
`SmartUpdate.WuaWorker.exe install <update-id>` command; the worker downloads
and installs through documented WUA APIs, reports
`IInstallationResult.RebootRequired`, and never restarts Windows.

## Build

From the repository root:

```powershell
dotnet restore SmartUpdate.Engine.sln
dotnet build SmartUpdate.Engine.sln --configuration Release
```

The build copies `SmartUpdate.WuaWorker.exe` beside both the CLI and GUI host
assemblies. To use a specific worker executable, set the
`SMARTUPDATE_WUA_WORKER` environment variable to its full path.

## Run a real scan

Run from an elevated or standard PowerShell session as appropriate for the
machine; installation is not performed by this command:

```powershell
dotnet run --project src\SmartUpdate.Cli\SmartUpdate.Cli.csproj -- scan
dotnet run --project src\SmartUpdate.Cli\SmartUpdate.Cli.csproj -- plan --output smartupdate-plan.json
```

Review the per-source status in the output. `Found`, `NotFound`,
`SourceUnavailable`, `Timeout`, and `Cancelled` are distinct states. A
timeout terminates only the WUA worker process tree.

## Documented WUA driver properties

The worker reads only properties documented by Microsoft for
`IWindowsDriverUpdate` / `IWindowsDriverUpdateEntry`:

- `DriverHardwareID`
- `DriverClass`
- `DriverManufacturer`
- `DriverModel`
- `DriverProvider`
- `DriverVerDate`
- `DeviceProblemNumber`
- `DeviceStatus`

It also reads the documented base `IUpdate` identity, title, and
`MoreInfoUrls` values. `DriverVerVersion` is not documented on these
interfaces, so the worker does not read or infer it; candidate version remains
unknown when WUA does not expose one. `DriverHardwareID` is normalized through
the existing inventory hardware-ID parser while preserving the raw value in
the normalized ID.

## Manual verification

Capture the command output and confirm:

1. The worker executable exists beside the CLI output.
2. Source status and warnings identify the actual WUA result.
3. A WUA candidate with a hardware ID becomes a compatible match only when
   the existing matching engine accepts that ID.
4. A candidate without hardware IDs remains unknown.
5. Scan-only validation downloads/installs nothing and Windows is not restarted.
6. In a disposable VM, after confirming the candidate and all gates, an
   `OfficialMicrosoft` execution uses the WUA worker rather than `pnputil`;
   verify the result's reboot flag and manually restart only after recording the
   audit output.

If WUA is unavailable on the machine, record `SourceUnavailable` rather than
interpreting it as `NotFound` or as evidence that no driver updates exist. 

## Manual VM-first install validation

Use a disposable, snapshotted Windows VM with network access and an elevated
PowerShell session. Record the VM snapshot name, device instance ID, candidate
update ID, authorization confirmation, pre-install device snapshot, worker
output, post-install device snapshot, and `RebootRequired` value. Validate one
device and one candidate at a time. Do not test first on a production device,
do not substitute a guessed update ID, and do not allow unattended restart.
