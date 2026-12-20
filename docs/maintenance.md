# SmartUpdate desktop maintenance

Run the standalone EXE as a standard user. To inspect the earlier English
developer interface described below, start the executable with the
`--developer` flag. For normal use open **PC health** or **Applications**
on the main dashboard. The [0.4.0 notes](releases/v0.4.0.md) explain how
the integrated repair flow works.

## Choose a scan

**Local scan** checks device records, machine and current-user uninstall
entries and selected file references. It skips both online update sources.
**Full scan** also checks Windows Update and WinGet concurrently. Progress
shows which source is still running. When WMI cannot return
devices, the collector tries Windows Configuration Manager. This route
cannot determine driver signatures. Partial results and access failures
appear in Activity. A count of zero from an unavailable source does not
establish that every component is healthy.

Use the search box above a results table to filter the current tab. All
words must match, in any order. Try `Intel net`, a hardware ID, an app
name or a version. Switching tabs clears the search. Filtering out a selected
package clears the selection.

## Compare scans and save a report

After a scan, **History** offers up to 12 earlier scans saved under
`%LOCALAPPDATA%\SmartUpdate\scans`. Choose a date to compare versions,
device problem codes, detected entries and file findings. Older snapshots
may lack file findings. Partial inventories limit which changes can be
inferred. A disconnected device or removed app can make a finding disappear.
Snapshots are local records for comparison and never authorize an action.

**Save report** on Overview or History creates a standalone HTML report
with the selected comparison and full results, regardless of search filters.
It includes device and software names, versions and health findings. Review
it before sharing. The app omits registry commands, installation directories,
machine serial numbers and device instance IDs from the report.

## Health & repair

- Inspect device error codes, missing INF references, system files, missing
  install folders and registered application icon resources. An old registry
  entry may outlive an application. These checks do not execute registry
  commands, recursively search disks, or inspect arbitrary application files.
- Missing Visual C++ v14 files are optional findings. The x86 and x64
  runtimes serve different applications. Download the complete Microsoft
  package only when needed. Never replace a DLL from an unofficial site.
- **Show related packages** filters Downloads by a selected finding's
  runtime architecture, exact package ID or matching device instance.
  It is available only when the scan found a corresponding package.
  Clear the filter with **×**. Opening this view does not start a download.
- **Verify Windows** requests DISM ScanHealth followed by SFC verifyonly.
  **Repair Windows** requests DISM RestoreHealth then SFC scannow. Windows
  may use Windows Update to obtain repair files. Each tool may prompt for
  administrator permission. Stop takes effect between servicing steps.
- Check the command exit codes and new SFC file events. The view reads up to
  8 MiB of the current CBS log and lists up to 100 file messages. The log
  can be inaccessible, rotated, or shared with other servicing tasks.
  An empty list is inconclusive. Review Windows/Logs/CBS/CBS.log and
  Windows/Logs/DISM/dism.log when needed.
- **Repair selected app** looks up the exact installed name and requires a
  unique package ID. Review that ID before approving WinGet repair. The
  publisher must support repair. An installer already repairing an app will
  be allowed to finish.
- Scan again after changes. Activity logs new or missing observations.
  Inaccessible paths are counted separately. They are never classified
  as missing just because they could not be read.

## Downloads

Select one item and review the confirmation. **Download only** saves the
package without running it. **Update app** is a separate action for one
WinGet package from the latest full scan. Review the package ID, installed
version and target version before approving. SmartUpdate checks them again
and blocks the action if they changed or the match is ambiguous. WinGet
handles downloading, verification, installation and any elevation prompt.
Stop waits for an active installer. SmartUpdate checks the installed version
afterward and reports when it cannot verify the outcome. Run a new scan to
refresh the inventory. This workflow does not provide rollback.

| Source | Behavior |
| --- | --- |
| WinGet | Downloads an exact package ID and version from the winget source without its dependencies. WinGet handles installer hash checks. The list reflects the upgrade preview, even when local publisher matching is inconclusive. |
| Windows Update | Only exact hardware matches with a known update ID and revision. The worker rechecks applicability and accepted terms, then downloads to the Windows Update cache. |
| Microsoft runtime | Downloads the Visual C++ package over HTTPS and checks Authenticode publisher, product and architecture. The reported SHA-256 is a local receipt. |
| Lenovo | Matches machine type and Windows family. Direct pack downloads require a catalog SHA-256, an allowed URL and a trusted Lenovo signature. Review the listed OS release. |
| Dell and HP | Model-level deployment pack references for review on the official vendor site. |

**Check PC catalog** fetches a public model index for a supported PC and
matches locally. Successful results are cached in memory for up to 15 minutes.
A model pack may contain many unrelated drivers. It is never counted as a
device-specific update. **My devices** links supported PCI hardware to Intel,
AMD or NVIDIA support. Microsoft Catalog searches send the displayed
hardware ID only after confirmation.

**Open downloads** opens %LOCALAPPDATA%\SmartUpdate\downloads. Only the
direct runtime and Lenovo paths use SmartUpdate's resume logic. Interrupted
transfers keep a .part file. Select the same package again to resume when
a strong ETag or a catalog digest is available. A full response restarts
the transfer. Up to three attempts are made for transient errors.
Unverified files are never promoted to executable names.

## Reference documentation

- [Windows SFC](https://learn.microsoft.com/windows-server/administration/windows-commands/sfc)
- [Windows image repair](https://learn.microsoft.com/windows-hardware/manufacture/desktop/repair-a-windows-image)
- [WinGet download](https://learn.microsoft.com/windows/package-manager/winget/download)
- [WinGet list](https://learn.microsoft.com/windows/package-manager/winget/list)
- [WinGet upgrade](https://learn.microsoft.com/windows/package-manager/winget/upgrade)
- [WinGet repair](https://learn.microsoft.com/windows/package-manager/winget/repair)
- [Microsoft Visual C++ redistributables](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist)
