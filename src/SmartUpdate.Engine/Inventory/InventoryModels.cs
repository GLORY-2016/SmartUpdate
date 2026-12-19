namespace SmartUpdate.Engine.Inventory;

public sealed record SystemInventory(
    string SchemaVersion,
    DateTimeOffset CollectedAtUtc,
    RawInventory RawInventory,
    NormalizedInventory NormalizedInventory,
    InventoryQualityReport QualityReport)
{
    public IReadOnlyList<string> CollectionWarnings { get; init; } = [];
    // Null preserves the conservative all-or-nothing behavior of older snapshots.
    public bool? ApplicationInventoryComplete { get; init; }
    public int? UnreadableFileChecks { get; init; }
}

public sealed record RawInventory(
    OperatingSystemInfo OperatingSystem,
    HardwareInfo Hardware,
    IReadOnlyList<RawDevice> Devices,
    IReadOnlyList<RawApplication> Applications);

public sealed record NormalizedInventory(
    IReadOnlyList<NormalizedDevice> Devices,
    IReadOnlyList<NormalizedApplication> Applications);

public sealed record OperatingSystemInfo(
    string? Caption, string? Version, string? Build, string? Architecture,
    string? InstallDate, string? SerialNumber)
{
    public IReadOnlyDictionary<string, string> FieldSources { get; init; } =
        new Dictionary<string, string>();
}

public sealed record HardwareInfo(
    string? Manufacturer, string? Model, string? SystemType, string? BiosVersion,
    string? Processor, int? LogicalProcessors, long? TotalMemoryBytes)
{
    public IReadOnlyDictionary<string, string> FieldSources { get; init; } =
        new Dictionary<string, string>();
}

public sealed record RawDevice(
    string Name, string? PnpClass, string? Manufacturer, string? DeviceInstanceId,
    IReadOnlyList<string> HardwareIds, IReadOnlyList<string> CompatibleIds,
    string? DriverProvider, string? DriverVersion, string? DriverDate, string? InfName,
    string? DriverPackageIdentity, bool? Signed, bool? Whql, string? Status,
    int? ProblemCode, string? ParentDeviceId, string Source);

public sealed record RawApplication(
    string Name, string? Publisher, string? Version, string? InstallLocation,
    string? UninstallString, string RegistryView, string Architecture,
    string? InstallerType, string? PackageManagerIdentity, string? Source,
    string RegistryKey, string RawDisplayName)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? DisplayIcon { get; init; }
}

public sealed record NormalizedDevice(
    string DeviceInstanceId, string Name, string? PnpClass, string? Manufacturer,
    IReadOnlyList<NormalizedHardwareId> HardwareIds,
    IReadOnlyList<NormalizedHardwareId> CompatibleIds,
    DriverInfo Driver, DeviceClassification Classification,
    string PhysicalDeviceGroup, string? ParentDeviceId, DeviceImportance Importance,
    IReadOnlyList<string> MissingFields, IReadOnlyList<string> InferredFields,
    IReadOnlyList<string> NormalizedFields, IReadOnlyList<string> IgnoredFields);

public sealed record DriverInfo(
    string? Provider, string? Version, string? RawDate, string? NormalizedDate,
    DriverDateKind DateKind, string? InfName, string? PackageIdentity,
    SignatureState Signature, WhqlState Whql, string? Status, int? ProblemCode,
    IReadOnlyDictionary<string, string> FieldSources);

public sealed record DeviceClassification(
    string Category, string Updateability, string? Reason);

public sealed record NormalizedHardwareId(
    string Raw, string Bus, string? VendorId, string? DeviceId,
    string? SubsystemId, string? Revision, string? Instance);

public sealed record NormalizedApplication(
    string LogicalGroup, string ProductName, string? Publisher, string? Version,
    string Architecture, string RegistryView, string? InstallLocation,
    string? UninstallCommand, string? InstallerType, string? PackageManagerIdentity,
    string? Source, IReadOnlyList<string> RawRegistryKeys,
    IReadOnlyList<string> MissingFields, IReadOnlyList<string> NormalizedFields);

public sealed record InventoryQualityReport(
    int TotalDevices, int PhysicalDeviceGroups, int DriverCandidates,
    int BuiltInWindowsDrivers, int VirtualDevices, int FirmwareEntries,
    int UnknownDevices, int ProblematicDevices, int SignedDrivers,
    int UnsignedDrivers, int Applications, int GroupedApplications,
    IReadOnlyDictionary<string, int> FieldsMissing,
    IReadOnlyDictionary<string, int> FieldsInferred,
    IReadOnlyDictionary<string, int> FieldsNormalized,
    IReadOnlyDictionary<string, int> FieldsIgnored);

public enum DriverDateKind { Missing, Valid, LegacyDefault, Invalid }
public enum SignatureState { Unknown, Signed, Unsigned }
public enum WhqlState { Unknown, Whql, NotWhql }
public enum DeviceImportance { Critical, High, Normal, Low, Informational }
