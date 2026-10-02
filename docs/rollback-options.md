# Driver rollback options (research only)

**Scope:** Task 9 is intentionally research-first. This document does not
implement rollback, alter recovery behavior, or make the currently
fail-closed Windows adapter report support. The goal is to record what Windows
can do, what is reversible, and where an attempted recovery can leave a
device unusable.

## Current SmartUpdate Engine boundary

The repository already separates installation from recovery:

- `DriverInstallationEngine` requires explicit authorization, a validated
  package, elevation, a hash recheck, a pre-install device-state recheck, and
  post-install verification. Staged INF packages are installed through
  `pnputil /add-driver ... /install`; Microsoft Update candidates use the
  isolated WUA worker.
- Installation preserves a `DriverDeviceSnapshot`, which can be used to
  construct a recovery request.
- `DriverRecoveryEngine` separately requires explicit recovery authorization,
  Windows, elevation, a preserved previous snapshot, expected-current-state
  checking, a per-device transaction guard, timeout/cancellation handling, and
  a real post-operation state recheck.
- `WindowsDriverRecoveryAdapter` currently returns `RollbackUnavailable`.
  It does not substitute reinstall, disable/enable, or driver-store deletion
  for rollback.

That fail-closed behavior is correct for this research phase: a snapshot of
provider/version/INF metadata is useful for verification, but it is not by
itself a restorable driver package or proof that Windows still retains the
previous package.

## Option comparison

The terms **supported** and **reversible** below describe the Windows
mechanism, not a capability currently implemented by SmartUpdate Engine.

| Option | What Windows supports | Reversible? | What can brick or strand a device |
| --- | --- | --- | --- |
| **Device Manager “Roll Back Driver”** | Device Manager can expose a rollback action for a device when Windows has a usable prior driver state. It is a targeted, device-specific operation, not a general package backup API. The exact availability is conditional; the UI can omit/disable it when no suitable previous state is available. Microsoft’s Device Manager guidance documents the device-driver workflow, while the Driver Store documentation explains why only staged packages can be installed. [1][2] | Often reversible in the narrow sense that the device can later be updated again, but not guaranteed. The prior package may be unavailable, superseded, removed, or unsuitable after a reboot, feature update, policy change, or hardware change. It is not a transaction with an application-level undo guarantee. | Selecting an incorrect or incompatible prior node can leave the device with Code 10/Code 31-style failures, a missing service, a nonfunctional display/network/storage path, or a boot-critical driver failure. A rollback may require a reboot and may be impossible from the running OS if the device is the boot or input path. There is no documented public API here that lets this project safely reproduce the Device Manager button for arbitrary devices. |
| **Driver Store retention plus `pnputil /delete-driver`** | Windows stages trusted packages in the Driver Store before installation. `pnputil /enum-drivers` can enumerate third-party packages; `/export-driver` can copy packages out; `/delete-driver <oem#.inf>` removes a package, with `/uninstall` removing it from devices and `/force` allowing deletion while in use. `/add-driver` stages a package and `/install` installs it only when Windows selects it. [2][3] | Retention or export can make a package available for a later, explicit reinstall. Deletion is not rollback. Once deleted, the package is not a dependable recovery source unless it was exported or reacquired from a trusted source. `pnputil` has no documented `/rollback` operation. | `/delete-driver /uninstall` can remove the only usable package for a device; `/force` can remove a package while it is in use. That can produce a nonfunctional device, remove a boot-critical path, or make recovery depend on WinRE or external media. Driver-store file manipulation outside staging is explicitly unsupported. Never infer the previous package from an INF name or delete a package merely because it is older. |
| **System Restore point** | System Restore can create a point around a system change and restore system files, settings, registry state, and installed programs to an earlier point. It is a machine-wide recovery operation, not a per-device driver rollback. `SRSetRestorePointW` marks the beginning and end of a system change; Microsoft documents dynamic loading, COM security initialization, and cancellation semantics. [4][5] | Potentially reversible at machine scope, but only if System Restore is enabled, the point is successfully created and retained, the machine can enter the restore workflow, and the restore operation succeeds. Restore points are subject to storage limits and creation-frequency limits. Personal files are not the target of System Restore, but changes to applications and system state can be broad. | A restore can undo unrelated changes, remove software installed after the point, and still fail to restore a particular device if the driver package or hardware state is not compatible. It can be unavailable or blocked by policy, fail in Safe Mode, and require recovery access (including a BitLocker recovery key in some WinRE cases). Treat it as broad last-resort recovery, not as proof that an individual device is restorable. |
| **SetupAPI / device-install APIs** | SetupAPI is the documented device-installation surface. `SetupDiInstallDevice` installs a driver from an INF, including services, files, registry entries, interfaces, and other INF-directed operations. SetupAPI can enumerate device information and execute installation requests. [6][7] | Installation through SetupAPI can be repeated with a known-good package, but SetupAPI is not documented as a general “undo last driver” API. An adapter could be reversible only if it can identify and select a retained, known-good prior driver node and verify the resulting state. | INF installation can change services, registry keys, files, and driver stacks. A wrong INF, wrong hardware match, or incomplete package can leave the device present but unusable. Calling broad INF entry points or emulating Device Manager without the same selection and policy checks risks installing an incompatible driver. SetupAPI success means the operation was accepted, not that the device is healthy after reboot. |

### Practical conclusion

The most useful recovery asset is a **trusted, complete previous package**
(or an exported copy), not only the previous version string or INF name.
Driver Store presence is not stable retention: Windows may rank another
package, a package may be deleted, and a package that once matched may no
longer be appropriate after hardware or operating-system changes.

`pnputil /delete-driver` is therefore a cleanup/administration primitive, not
a rollback primitive. System Restore is broader than the requested operation.
SetupAPI is a supported installation foundation, but the cited API surface
does not establish a supported arbitrary-driver rollback operation. Device
Manager’s UI behavior should not be assumed to be a stable public contract for
an unattended service.

## Smallest safe adapter proposal (no implementation in Task 9)

Keep the existing `IWindowsDriverRecoveryAdapter` and recovery engine
unchanged until a Windows-specific mechanism can meet all of these conditions.
The smallest future adapter should be a **single-device, explicitly selected
previous-package adapter**, not a fallback chain:

1. **Preflight capability discovery.** Enumerate the target device and its
   currently installed driver node through documented SetupAPI/device
   properties. Resolve a previous package only from an explicitly recorded,
   trusted package identity and a package that is still present or was
   exported before installation. If the previous package cannot be proven
   available and compatible, return `RollbackUnavailable`.
2. **No destructive cleanup.** Do not call `pnputil /delete-driver`, use
   `/force`, edit the Driver Store, or delete the current package as part of
   rollback. Do not use reinstall or disable/enable while labeling it
   rollback.
3. **Preserve every existing gate.** The adapter must remain behind the
   recovery authorization, Windows/elevation checks, request validation,
   expected-current-state comparison, previous-snapshot requirement,
   per-device transaction guard, timeout/cancellation handling, and the
   existing post-operation inventory verification. A capability result must be
   conservative; an unknown device state is not success.
4. **Use a documented installation path only.** If testing proves that a
   retained prior package can be selected deterministically, use the narrowest
   documented SetupAPI device-install request available for that package. Do
   not call `InstallHinfSection` or execute vendor installers as a shortcut.
5. **Verify the outcome, including reboot boundaries.** Compare the real
   post-operation device snapshot with the intended previous state, preserve
   SetupAPI/Win32 error details, and report `RebootRequired` without
   restarting Windows. A mismatch is `Failed`/`VerificationFailed`, never a
   successful rollback.
6. **Prove it on a disposable VM first.** Test boot-critical, display,
   network, storage, and ordinary peripheral devices with snapshots and
   recovery media. Test missing package, package deletion, device removal,
   reboot-required, and interrupted-operation cases. Do not enable the
   capability based only on a successful API return code.

If those tests cannot establish deterministic previous-node selection, the
smallest safe adapter is no adapter: keep returning `RollbackUnavailable` and
direct the operator to Device Manager or Windows recovery tooling with the
known limitations documented above.

## Optional restore point before installation

Creating a restore point immediately before an install is technically
feasible as a **separate opt-in preparation step**, but it should not be
silently added to the install transaction and should not be presented as a
per-device rollback guarantee.

The Windows API is `SRSetRestorePointW` in `SrClient.dll`. Microsoft requires
the caller to mark `BEGIN_SYSTEM_CHANGE` before the change and
`END_SYSTEM_CHANGE` afterward. The API documentation also requires COM
initialization/security that permits Network Service, Local Service, and
System callbacks, says it cannot run in Safe Mode or when System Restore is
disabled, and recommends run-time loading rather than load-time linking.
Microsoft’s example documents a default 24-hour creation-frequency limit.
[4][5]

A future opt-in step would need to:

- run only on Windows and under the same elevation/authorization policy as
  installation;
- fail closed or require an explicit policy decision if System Restore is
  disabled, unavailable, rate-limited, or the API reports failure;
- record the restore-point sequence/status and the association with the
  install transaction, without claiming the point is a package backup;
- close the system-change bracket after installation, including a clear
  policy for cancellation/failure (Microsoft documents optional cancellation
  of a point);
- never automatically invoke a machine-wide restore, reboot, or recovery
  workflow; and
- explain that group policy, storage limits, rate limiting, BitLocker/WinRE
  access, later changes, and unrelated application/system changes can make
  restoration unavailable or broader than the target driver.

Because the restore-point operation affects machine-wide state and has
additional COM/security and policy failure modes, it should remain a separate
opt-in capability with its own audit result. It must not weaken the existing
package validation, authorization, elevation, device-state, or post-install
verification gates.

## Sources

1. Microsoft Support, “Update drivers through Device Manager in Windows”:
   <https://support.microsoft.com/en-us/windows/update-drivers-through-device-manager-in-windows-ec62f46c-ff14-c91d-eead-d7126dc1f7b6>
2. Microsoft Learn, “Driver Store”:
   <https://learn.microsoft.com/en-us/windows-hardware/drivers/install/driver-store>
3. Microsoft Learn, “PnPUtil Command Syntax”:
   <https://learn.microsoft.com/en-us/windows-hardware/drivers/devtest/pnputil-command-syntax>
4. Microsoft Learn, “SRSetRestorePointW function”:
   <https://learn.microsoft.com/en-us/windows/win32/api/srrestoreptapi/nf-srrestoreptapi-srsetrestorepointw>
5. Microsoft Learn, “Using System Restore”:
   <https://learn.microsoft.com/en-us/windows/win32/sr/using-system-restore>
6. Microsoft Learn, “Setupapi.h header”:
   <https://learn.microsoft.com/en-us/windows/win32/api/setupapi/>
7. Microsoft Learn, “SetupDiInstallDevice function”:
   <https://learn.microsoft.com/en-us/windows/win32/api/setupapi/nf-setupapi-setupdiinstalldevice>
8. Microsoft Support, “Recovery options in Windows”:
   <https://support.microsoft.com/en-us/windows/experience/backup-recovery/recovery-options-in-windows>

