using Microsoft.Win32;
using System.Management;
using System.Runtime.Versioning;

namespace SmartUpdate.Engine.Inventory;

[SupportedOSPlatform("windows")]
public sealed class WindowsInventoryCollector : IInventoryCollector
{
    public Task<SystemInventory> CollectAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows inventory requires Windows.");
        return Task.Run(() => CollectCore(cancellationToken), cancellationToken);
    }

    private static SystemInventory CollectCore(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var os = QuerySingle("Win32_OperatingSystem");
        cancellationToken.ThrowIfCancellationRequested();
        var computer = QuerySingle("Win32_ComputerSystem");
        cancellationToken.ThrowIfCancellationRequested();
        var bios = QuerySingle("Win32_BIOS");
        cancellationToken.ThrowIfCancellationRequested();
        var processor = QuerySingle("Win32_Processor");
        cancellationToken.ThrowIfCancellationRequested();

        var operatingSystem = new OperatingSystemInfo(
            Value(os, "Caption") ?? Environment.OSVersion.Platform.ToString(),
            Value(os, "Version") ?? Environment.OSVersion.Version.ToString(),
            Value(os, "BuildNumber") ?? Environment.OSVersion.Version.Build.ToString(),
            Value(os, "OSArchitecture") ?? (Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit"),
            Value(os, "InstallDate"),
            Value(os, "SerialNumber"))
        {
            FieldSources = new Dictionary<string, string>
            {
                ["Caption"] = "WMI/CIM", ["Version"] = "WMI/CIM", ["Build"] = "WMI/CIM",
                ["Architecture"] = "WMI/CIM", ["InstallDate"] = "WMI/CIM", ["SerialNumber"] = "WMI/CIM"
            }
        };

        var hardware = new HardwareInfo(
            Value(computer, "Manufacturer"),
            Value(computer, "Model"),
            Value(computer, "SystemType"),
            Value(bios, "SMBIOSBIOSVersion") ?? Value(bios, "Version"),
            Value(processor, "Name"),
            IntValue(processor, "NumberOfLogicalProcessors"),
            LongValue(computer, "TotalPhysicalMemory"))
        {
            FieldSources = new Dictionary<string, string>
            {
                ["Manufacturer"] = "WMI/CIM", ["Model"] = "WMI/CIM", ["SystemType"] = "WMI/CIM",
                ["BiosVersion"] = "WMI/CIM", ["Processor"] = "WMI/CIM",
                ["LogicalProcessors"] = "WMI/CIM", ["TotalMemoryBytes"] = "WMI/CIM"
            }
        };

        var signedDrivers = Query("Win32_PnPSignedDriver")
            .Where(driver => !string.IsNullOrWhiteSpace(Value(driver, "DeviceID")))
            .GroupBy(driver => Value(driver, "DeviceID")!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        cancellationToken.ThrowIfCancellationRequested();
        var devices = Query("Win32_PnPEntity")
            .Select(device => ToDevice(device, signedDrivers))
            .OrderBy(device => device.PnpClass)
            .ThenBy(device => device.Name)
            .ToArray();

        cancellationToken.ThrowIfCancellationRequested();
        var applications = ReadInstalledApplications()
            .OrderBy(application => application.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new InventoryNormalizer().Normalize(
            operatingSystem, hardware, devices, applications, DateTimeOffset.UtcNow);
    }

    private static RawDevice ToDevice(
        ManagementObject item,
        IReadOnlyDictionary<string, ManagementObject> signedDrivers)
    {
        var driver = Value(item, "PNPDeviceID") is { } deviceId &&
            signedDrivers.TryGetValue(deviceId, out var matchingDriver)
            ? matchingDriver
            : null;

        return new RawDevice(
            Value(item, "Name") ?? "Unknown device",
            Value(item, "PNPClass"),
            Value(item, "Manufacturer"),
            Value(item, "PNPDeviceID") ?? string.Empty,
            ValueArray(item, "HardwareID"),
            ValueArray(item, "CompatibleID"),
            Value(driver, "DriverProviderName"),
            Value(driver, "DriverVersion"),
            Value(driver, "DriverDate"),
            Value(driver, "InfName"),
            Value(driver, "OriginalFileName"),
            BoolValue(driver, "IsSigned"),
            BoolValue(driver, "IsWHQL"),
            Value(item, "Status"),
            IntValue(item, "ConfigManagerErrorCode"),
            null,
            "WMI/CIM");
    }

    private static IEnumerable<RawApplication> ReadInstalledApplications()
    {
        foreach (var (path, view, architecture) in new[]
        {
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", "64-bit", "x64"),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", "32-bit", "x86")
        })
        {
            using var baseKey = RegistryKey.OpenBaseKey(
                RegistryHive.LocalMachine,
                view == "64-bit" ? RegistryView.Registry64 : RegistryView.Registry32);
            using var uninstallKey = baseKey.OpenSubKey(path);
            if (uninstallKey is null)
                continue;

            foreach (var subKeyName in uninstallKey.GetSubKeyNames())
            {
                using var appKey = uninstallKey.OpenSubKey(subKeyName);
                if (appKey is null)
                    continue;

                var name = appKey.GetValue("DisplayName") as string;
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                var uninstall = appKey.GetValue("UninstallString") as string;
                var packageId = appKey.GetValue("ProductCode") as string;
                yield return new RawApplication(
                    name.Trim(),
                    appKey.GetValue("Publisher") as string,
                    appKey.GetValue("DisplayVersion") as string,
                    appKey.GetValue("InstallLocation") as string,
                    uninstall,
                    view,
                    architecture,
                    InferInstallerType(uninstall, appKey.GetValue("WindowsInstaller")),
                    packageId,
                    "Registry",
                    $"{view}:{subKeyName}",
                    name.Trim());
            }
        }
    }

    private static ManagementObject? QuerySingle(string className) =>
        Query(className).FirstOrDefault();

    private static IEnumerable<ManagementObject> Query(string className)
    {
        using var searcher = new ManagementObjectSearcher($"SELECT * FROM {className}");
        using var results = searcher.Get();
        foreach (ManagementObject item in results)
            yield return item;
    }

    private static string? Value(ManagementObject? item, string property) =>
        item is null || !item.Properties.Cast<PropertyData>()
            .Any(candidate => string.Equals(candidate.Name, property, StringComparison.OrdinalIgnoreCase))
            ? null
            : item[property]?.ToString();

    private static string[] ValueArray(ManagementObject item, string property) =>
        item.Properties.Cast<PropertyData>()
            .FirstOrDefault(candidate => string.Equals(candidate.Name, property, StringComparison.OrdinalIgnoreCase))
            ?.Value as string[] ?? Array.Empty<string>();

    private static string? First(IEnumerable<string> values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    private static int? IntValue(ManagementObject? item, string property) =>
        int.TryParse(Value(item, property), out var value) ? value : null;

    private static long? LongValue(ManagementObject? item, string property) =>
        long.TryParse(Value(item, property), out var value) ? value : null;

    private static bool? BoolValue(ManagementObject? item, string property) =>
        bool.TryParse(Value(item, property), out var value) ? value : null;

    private static string? InferInstallerType(string? uninstall, object? windowsInstaller)
    {
        if (windowsInstaller is int installer && installer == 1) return "MSI";
        if (uninstall?.Contains("msiexec", StringComparison.OrdinalIgnoreCase) == true) return "MSI";
        if (uninstall?.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == true) return "EXE";
        return null;
    }
}
