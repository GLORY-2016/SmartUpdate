# Windows Update validation

Run read-only checks as a standard user first. Keep the worker and its
dependencies next to the desktop or CLI executable. Use the [build
instructions](../README.md#build-and-test) from the repository root.

## Search checks

1. Run a desktop scan or use the following CLI command.

   ```powershell
   dotnet run --project src\SmartUpdate.Cli --configuration Release --no-build -- scan
   ```

2. Compare device names, installed versions, hardware IDs and problem codes
   with Device Manager. Include a generic Microsoft display adapter, an
   unknown device and a USB adapter where possible.
3. Confirm that devices sharing a publisher can show different offers. Check
   that a missing version never produces a newer-version claim. A missing
   driver requires Windows Code 28.
4. Review an offer. On supported Windows builds the desktop app opens
   **Optional updates**. Other builds can open the main **Windows Update**
   page. Opening Settings does not preselect or install a package.
5. Run the separate Windows Update check. Compare titles and KB numbers
   with Windows Settings. Policies, timing and applicability can affect the
   results. Leave the Settings page without installing anything.
6. In a test environment, check cancellation and an unavailable source.
   An incomplete search must not report that the device is current.
   Verify that an HTML report still opens offline and contains no device
   instance paths or Windows serial numbers.

## What the worker knows

The isolated worker uses [Windows Update Agent search
criteria](https://learn.microsoft.com/windows/win32/api/wuapi/nf-wuapi-iupdatesearcher-search).
It asks for uninstalled, visible updates of type `Driver` or, in a separate
request, `Software`. Search result codes other than complete success are
treated as unavailable.

Driver results include the Windows Update ID, revision, title and available
hardware ID, provider, manufacturer, class and date. An update revision
identifies a revision of the offer. It cannot establish the driver binary's
version. The worker never parses a version out of a localized title.
A matching offer does not prove that a driver is newer, that a rollback is
available or that a third-party download is safe.

## Optional installation testing

On a disposable test system, check the **Update driver…** button for one
eligible peripheral. A standard user must receive an explanation of the
administrator requirement and can still open Optional updates. In the
elevated native build, confirm only the named test device. Cancel once to
verify there is no automatic installation. After a deliberate change,
rescan and compare the driver and device status in Device Manager. Restart
manually only if necessary. The old scan must no longer be actionable.

Only test the separate privileged installation path in a disposable,
snapshotted Windows VM or a recoverable test machine. Use one explicitly
approved device and update at a time. Avoid firmware, production devices
and unattended restarts.

Record the initial driver, problem code and update identity privately.
Verify that the worker rejects ambiguous devices, incomplete WUA results,
a changed revision and pending restarts. After an authorized installation,
check the individual update result, the restart flag and the active driver
in Device Manager. If a restart is required, restart manually and verify
again. Restore the test snapshot when finished. Automated tests use
fixtures and do not perform this live validation.
