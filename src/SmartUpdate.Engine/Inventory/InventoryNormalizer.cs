using System.Globalization;
using System.Text.RegularExpressions;
using SmartUpdate.Engine.Applications;

namespace SmartUpdate.Engine.Inventory;

public sealed class InventoryNormalizer
{
    private static readonly DateTime LegacyDriverDate = new(2006, 6, 21);

    public SystemInventory Normalize(
        OperatingSystemInfo operatingSystem, HardwareInfo hardware,
        IReadOnlyList<RawDevice> devices, IReadOnlyList<RawApplication> applications,
        DateTimeOffset collectedAtUtc)
    {
        var groups = devices
            .GroupBy(d => d.DeviceInstanceId ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => GetDeviceGroupKey(g.First()), StringComparer.OrdinalIgnoreCase);
        foreach (var device in devices)
        {
            if (device.ParentDeviceId is { Length: > 0 } parent &&
                groups.TryGetValue(parent, out var parentGroup))
                groups[device.DeviceInstanceId ?? string.Empty] = parentGroup;
        }
        var normalizedDevices = devices.Select(device =>
            NormalizeDevice(device, groups[device.DeviceInstanceId ?? string.Empty])).ToArray();
        var normalizedApplications = applications
            .GroupBy(GetApplicationGroup, StringComparer.OrdinalIgnoreCase)
            .Select(GroupApplications)
            .ToArray();

        return new SystemInventory(
            "1.0",
            collectedAtUtc,
            new RawInventory(operatingSystem, hardware, devices, applications),
            new NormalizedInventory(normalizedDevices, normalizedApplications),
            BuildQualityReport(normalizedDevices, normalizedApplications, applications.Count));
    }

    public static NormalizedHardwareId ParseHardwareId(string raw)
    {
        var value = raw.Trim();
        var bus = value.Split('\\', 2)[0].ToUpperInvariant();
        var match = Regex.Match(value,
            @"(?:VEN[_-](?<vendor>[0-9A-F]{4}).*DEV|VID[_-](?<vendor>[0-9A-F]{4}).*PID)[_-](?<device>[0-9A-F]{4})",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var subsystem = Regex.Match(value, @"SUBSYS[_-](?<subsystem>[0-9A-F]{8})", RegexOptions.IgnoreCase);
        var revision = Regex.Match(value, @"REV[_-](?<revision>[0-9A-F]{1,4})", RegexOptions.IgnoreCase);
        var instance = value.Contains('\\') ? value[(value.IndexOf('\\') + 1)..] : null;
        return new NormalizedHardwareId(value, bus,
            MatchValue(match, "vendor"), MatchValue(match, "device"),
            MatchValue(subsystem, "subsystem"), MatchValue(revision, "revision"), instance);
    }

    public static (DriverDateKind Kind, string? Normalized) NormalizeDriverDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return (DriverDateKind.Missing, null);
        // Win32_PnPSignedDriver.DriverDate normally arrives in CIM_DATETIME
        // format. Preserve the publisher's calendar date across time zones.
        DateTime date;
        if (raw.Length == 25 && raw[14] == '.' && raw[21] is '+' or '-')
        {
            if (!DateTime.TryParseExact(raw[..14], "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out date))
                return (DriverDateKind.Invalid, null);
        }
        else if (!DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out date))
            return (DriverDateKind.Invalid, null);
        if (date.Date == LegacyDriverDate)
            return (DriverDateKind.LegacyDefault, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        return (DriverDateKind.Valid, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    public static string GetDeviceGroupKey(RawDevice device)
    {
        if (!string.IsNullOrWhiteSpace(device.ParentDeviceId))
            return "parent:" + device.ParentDeviceId.Trim().ToUpperInvariant();
        var hardware = device.HardwareIds.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(hardware))
            return "hardware:" + ParseHardwareId(hardware).Raw.ToUpperInvariant();
        return "instance:" + (device.DeviceInstanceId ?? string.Empty).Trim().ToUpperInvariant();
    }

    private static NormalizedDevice NormalizeDevice(RawDevice raw, string physicalDeviceGroup)
    {
        var date = NormalizeDriverDate(raw.DriverDate);
        var classification = Classify(raw);
        var hardwareIds = raw.HardwareIds.Select(ParseHardwareId).ToArray();
        var compatibleIds = raw.CompatibleIds.Select(ParseHardwareId).ToArray();
        var missing = new List<string>();
        AddMissing(missing, "PnpClass", raw.PnpClass);
        AddMissing(missing, "Manufacturer", raw.Manufacturer);
        AddMissing(missing, "DriverVersion", raw.DriverVersion);
        AddMissing(missing, "DriverProvider", raw.DriverProvider);
        AddMissing(missing, "HardwareIds", raw.HardwareIds.Count == 0 ? null : "present");
        var normalized = new List<string>();
        if (raw.DriverDate != date.Normalized) normalized.Add("DriverDate");
        if (raw.HardwareIds.Count > 0) normalized.Add("HardwareIds");
        var ignored = date.Kind == DriverDateKind.LegacyDefault ? new[] { "LegacyDriverDateForAgeComparisons" } : Array.Empty<string>();
        var sources = new Dictionary<string, string>
        {
            ["Device"] = raw.Source,
            ["HardwareIds"] = raw.Source,
            ["Driver"] = raw.Source
        };
        return new NormalizedDevice(raw.DeviceInstanceId ?? string.Empty, raw.Name, raw.PnpClass, raw.Manufacturer,
            hardwareIds, compatibleIds,
            new DriverInfo(raw.DriverProvider, raw.DriverVersion, raw.DriverDate, date.Normalized,
                date.Kind, raw.InfName, raw.DriverPackageIdentity,
                raw.Signed == true ? SignatureState.Signed : raw.Signed == false ? SignatureState.Unsigned : SignatureState.Unknown,
                raw.Whql == true ? WhqlState.Whql : raw.Whql == false ? WhqlState.NotWhql : WhqlState.Unknown,
                raw.Status, raw.ProblemCode, sources),
            classification, physicalDeviceGroup, raw.ParentDeviceId,
            GetImportance(raw, classification), missing, Array.Empty<string>(), normalized, ignored);
    }

    public static DeviceClassification Classify(RawDevice device)
    {
        var text = $"{device.Name} {device.PnpClass} {device.DriverProvider} {device.InfName}".ToLowerInvariant();
        if (text.Contains("bluetooth") && (text.Contains("service") || text.Contains("enumerator")))
            return new("BluetoothChildService", "NotApplicable", "Logical Bluetooth child device.");
        if (text.Contains("virtual") || text.Contains("hyper-v") || text.Contains("vmware") || text.Contains("tap-windows"))
            return new("VirtualDevice", "NotApplicable", "Virtual or software-backed device.");
        if (text.Contains("firmware") || string.Equals(device.PnpClass, "Firmware", StringComparison.OrdinalIgnoreCase))
            return new("Firmware", "Candidate", "Firmware class or firmware-named device.");
        if (text.Contains("extension") || text.Contains("component"))
            return new("DriverExtensionComponent", "NotApplicable", "Driver extension/component.");
        // A generic Windows driver can be the only thing keeping a physical
        // adapter usable. The publisher does not identify the hardware.
        if (device.ProblemCode is > 0 ||
            string.Equals(device.PnpClass, "Display", StringComparison.OrdinalIgnoreCase) ||
            device.HardwareIds.Any(id =>
                id.Split('\\', 2)[0].ToUpperInvariant() is
                    "PCI" or "USB" or "HID" or "HDAUDIO" or "INTELAUDIO" or "BTHENUM" or
                    "BTHLEDEVICE" or "SD" or "SCSI" or "USBSTOR" or "DISPLAY" or "PCMCIA"))
            return new("PhysicalHardware", "Candidate", "Physical bus identity or Windows problem code.");
        if (device.DriverProvider is "Microsoft" or "Microsoft Corporation")
            return new("WindowsBuiltIn", "NotApplicable", "Microsoft-provided system driver.");
        if (device.PnpClass is "System" or "SoftwareDevice")
            return new(device.PnpClass == "SoftwareDevice" ? "SoftwareDevice" : "SystemComponent",
                "NotApplicable", "System or software device class.");
        if (device.ProblemCode is > 0 || device.HardwareIds.Count > 0)
            return new("PhysicalHardware", "Candidate", "Hardware identity is present.");
        return new("Unknown", "Unknown", "Insufficient evidence for classification.");
    }

    private static DeviceImportance GetImportance(RawDevice raw, DeviceClassification classification)
    {
        if (classification.Category is "WindowsBuiltIn" or "Unknown") return DeviceImportance.Informational;
        if (classification.Category == "BluetoothChildService") return DeviceImportance.Low;
        if (raw.PnpClass is "Display" or "Net" or "NetworkAdapter") return DeviceImportance.High;
        if (raw.PnpClass is "AudioEndpoint" or "MEDIA") return DeviceImportance.Normal;
        if (classification.Category == "Firmware") return DeviceImportance.Critical;
        return classification.Updateability == "Candidate" ? DeviceImportance.Normal : DeviceImportance.Informational;
    }

    private static NormalizedApplication GroupApplications(IGrouping<string, RawApplication> group)
    {
        var first = group.First();
        foreach (var application in group.Skip(1))
        {
            if (SmartUpdate.Engine.Applications.ApplicationVersionComparer.TryCompare(first.Version, application.Version,
                    out var comparison) && comparison < 0)
                first = application;
        }
        var missing = new List<string>();
        AddMissing(missing, "Publisher", first.Publisher);
        AddMissing(missing, "Version", first.Version);
        AddMissing(missing, "InstallLocation", first.InstallLocation);
        return new NormalizedApplication(group.Key, first.Name, first.Publisher, first.Version,
            first.Architecture, first.RegistryView, first.InstallLocation, first.UninstallString,
            first.InstallerType, first.PackageManagerIdentity, first.Source,
            group.Select(a => a.RegistryKey).ToArray(), missing,
            new[] { "LogicalGroup" });
    }

    private static string GetApplicationGroup(RawApplication app)
    {
        var name = app.Name.ToLowerInvariant();
        if (name.Contains("visual c++") || name.Contains("redistributable")) return "Microsoft Visual C++ Runtime";
        if (name.Contains(".net") || name.Contains("asp.net")) return "Microsoft .NET Runtime and Workloads";
        return ApplicationIdentityNormalizer.Normalize(app).LogicalGroup;
    }

    private static InventoryQualityReport BuildQualityReport(
        IReadOnlyList<NormalizedDevice> devices, IReadOnlyList<NormalizedApplication> apps, int rawAppCount)
    {
        var missing = devices.SelectMany(d => d.MissingFields).GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
        var normalized = devices.SelectMany(d => d.NormalizedFields).GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
        var ignored = devices.SelectMany(d => d.IgnoredFields).GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
        return new InventoryQualityReport(devices.Count, devices.Select(d => d.PhysicalDeviceGroup).Distinct().Count(),
            devices.Count(d => d.Classification.Updateability == "Candidate"),
            devices.Count(d => d.Classification.Category == "WindowsBuiltIn"),
            devices.Count(d => d.Classification.Category == "VirtualDevice"),
            devices.Count(d => d.Classification.Category == "Firmware"),
            devices.Count(d => d.Classification.Category == "Unknown"),
            devices.Count(d => d.Driver.ProblemCode is > 0),
            devices.Count(d => d.Driver.Signature == SignatureState.Signed),
            devices.Count(d => d.Driver.Signature == SignatureState.Unsigned),
            rawAppCount, apps.Count, missing, new Dictionary<string, int>(), normalized, ignored);
    }

    private static void AddMissing(ICollection<string> fields, string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) fields.Add(name);
    }

    private static string? MatchValue(Match match, string group) =>
        match.Success ? match.Groups[group].Value.ToUpperInvariant() : null;
}
