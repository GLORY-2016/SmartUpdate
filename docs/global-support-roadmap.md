# Global platform and device support roadmap

SmartUpdate is currently a Windows desktop application. “Global” support means
adding verified platform inventory and update sources by operating system and
hardware vendor; it does not mean searching arbitrary files or treating every
newer package as compatible.

## Current coverage

| Area | Current state |
| --- | --- |
| Desktop client | WPF, Windows only |
| System and device inventory | Windows WMI/CIM and registry |
| Driver discovery | Windows Update Agent for individual drivers, Lenovo/Dell/HP model packs on demand, hardware ID search in a browser |
| Application discovery | WinGet preview, selected downloads, confirmed single-package updates and supported repairs |
| Local scan history | Versioned JSON snapshots, comparison with earlier scans and printable HTML reports |
| Installation | Explicit, gated Windows installation paths; incomplete for several package types |

The application never scans a drive for random files to infer update state.
Installed software is read from package-manager or operating-system inventory,
and installed drivers are read from platform device inventory.

## Extension boundaries

The existing pipeline separates `IInventoryCollector`,
`IDriverDiscoverySource`, `IApplicationDiscoverySource`, matching, decisions,
and installation. New platform support should add collectors and source
adapters behind those boundaries; it should not bypass compatibility checks
or combine discovery with installation.

1. Add platform inventory collectors that return the existing normalized
   device and application models while preserving the source and quality of
   each field.
2. Add OS update sources that report actual available updates without applying
   them. Preserve source-specific `NotFound`, unavailable, and error states.
3. Add hardware vendor adapters only when their official endpoints or tools
   provide stable device matching and trustworthy package provenance.
4. Add tests for each collector and source using captured/fake data, followed
   by opt-in validation on representative physical hardware.
5. Add a cross-platform presentation client after the engine and collectors
   have stable cross-platform targets. WPF itself does not run on Linux or
   macOS.

## Device families and support tiers

Start with device families for which Windows exposes stable hardware IDs and
Windows Update or a supported OEM channel provides applicable packages:

- motherboard/chipset and system devices;
- display adapters;
- network and Bluetooth adapters;
- audio devices;
- storage controllers and peripherals.

Each source should declare supported OS versions, architectures, vendors,
device families, and its evidence limits. A source that can only find packages
by a marketing name must not be treated as authoritative compatibility data.

## Release gates

- No installation during inventory, discovery, or comparison.
- Show the installed version, candidate version, source, match evidence, and
  missing evidence before asking the user to approve an update.
- Do not recommend a candidate when identity, compatibility, or version
  evidence is insufficient.
- Keep downloaded package validation, explicit user approval, elevation,
  device rechecks, and post-install verification as separate gates.
- Test source failures and empty results so they cannot appear as “up to date.”

This roadmap is intentionally staged. The current release must not be marketed
as supporting Linux, macOS, or every OEM driver until those collectors and
official sources exist and have passed hardware validation.
