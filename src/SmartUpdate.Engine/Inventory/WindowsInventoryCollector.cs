using Microsoft.Win32;
using System.Management;
using System.Runtime.Versioning;
using Row = System.Collections.Generic.Dictionary<string, object?>;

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
        var warnings = new List<string>();
        List<Row> Query(string className, string fields)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rows = new List<Row>();
            try
            {
                using var searcher = new ManagementObjectSearcher($"SELECT {fields} FROM {className}");
                using var results = searcher.Get();
                foreach (ManagementObject item in results)
                {
                    using (item)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var row = new Row(StringComparer.OrdinalIgnoreCase);
                        foreach (PropertyData field in item.Properties)
                            row[field.Name] = field.Value;
                        rows.Add(row);
                    }
                }
            }
            catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or
                System.Runtime.InteropServices.COMException or System.Security.SecurityException)
            { warnings.Add($"{className} inventory incomplete (0x{ex.HResult:X8})."); }
            return rows;
        }
        var os = Query("Win32_OperatingSystem", "Caption,Version,BuildNumber,OSArchitecture,InstallDate,SerialNumber").FirstOrDefault();
        var computer = Query("Win32_ComputerSystem", "Manufacturer,Model,SystemType,TotalPhysicalMemory").FirstOrDefault();
        var bios = Query("Win32_BIOS", "SMBIOSBIOSVersion,Version").FirstOrDefault();
        var processor = Query("Win32_Processor", "Name,NumberOfLogicalProcessors").FirstOrDefault();
        cancellationToken.ThrowIfCancellationRequested();

        var operatingSystem = new OperatingSystemInfo(
            Value(os, "Caption") ?? System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            Value(os, "Version") ?? Environment.OSVersion.Version.ToString(),
            Value(os, "BuildNumber") ?? Environment.OSVersion.Version.Build.ToString(),
            Value(os, "OSArchitecture") ?? (Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit"),
            Value(os, "InstallDate"),
            Value(os, "SerialNumber"))
        {
            FieldSources = new Dictionary<string, string>
            {
                ["Caption"] = os == null ? "Runtime" : "WMI/CIM", ["Version"] = os == null ? "Runtime" : "WMI/CIM",
                ["Build"] = os == null ? "Runtime" : "WMI/CIM", ["Architecture"] = os == null ? "Runtime" : "WMI/CIM",
                ["InstallDate"] = os == null ? "Unknown" : "WMI/CIM", ["SerialNumber"] = os == null ? "Unknown" : "WMI/CIM"
            }
        };

        static string? ReadLocalValue(string property, string path = @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\BIOS")
        {
            try { return (Registry.GetValue(path, property, null) as string)?.Trim(); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            { return null; }
        }
        var hardware = new HardwareInfo(
            Value(computer, "Manufacturer") ?? ReadLocalValue("SystemManufacturer"),
            Value(computer, "Model") ?? ReadLocalValue("SystemProductName"),
            Value(computer, "SystemType"),
            Value(bios, "SMBIOSBIOSVersion") ?? Value(bios, "Version") ?? ReadLocalValue("BIOSVersion"),
            Value(processor, "Name") ?? ReadLocalValue("ProcessorNameString",
                @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0"),
            IntValue(processor, "NumberOfLogicalProcessors") ?? Environment.ProcessorCount,
            LongValue(computer, "TotalPhysicalMemory"))
        {
            FieldSources = new Dictionary<string, string>
            {
                ["Manufacturer"] = computer == null ? "Registry" : "WMI/CIM",
                ["Model"] = computer == null ? "Registry" : "WMI/CIM",
                ["SystemType"] = computer == null ? "Unknown" : "WMI/CIM",
                ["BiosVersion"] = bios == null ? "Registry" : "WMI/CIM",
                ["Processor"] = processor == null ? "Registry" : "WMI/CIM",
                ["LogicalProcessors"] = processor == null ? "Runtime" : "WMI/CIM",
                ["TotalMemoryBytes"] = computer == null ? "Unknown" : "WMI/CIM"
            }
        };

        var signedDrivers = Query("Win32_PnPSignedDriver", "*")
            .Where(driver => !string.IsNullOrWhiteSpace(Value(driver, "DeviceID")))
            .GroupBy(driver => Value(driver, "DeviceID")!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        cancellationToken.ThrowIfCancellationRequested();
        var devices = Query("Win32_PnPEntity", "Name,PNPClass,Manufacturer,PNPDeviceID,HardwareID,CompatibleID,Status,ConfigManagerErrorCode")
            .Select(device => ToDevice(device, signedDrivers))
            .OrderBy(device => device.PnpClass)
            .ThenBy(device => device.Name)
            .ToArray();

        cancellationToken.ThrowIfCancellationRequested();
        if (devices.Length == 0 || signedDrivers.Count == 0)
        {
            try
            {
                var fallback = ConfigurationManagerInventory.Read(cancellationToken);
                if (fallback.Length > 0)
                {
                    devices = fallback;
                    warnings.Add("Using Windows Configuration Manager. Driver signature metadata is unavailable.");
                }
                else warnings.Add("Windows did not return any device records.");
            }
            catch (Exception ex) when (ex is IOException or EntryPointNotFoundException or DllNotFoundException)
            { warnings.Add(ex.Message); }
        }
        var beforeApplications = warnings.Count;
        var applications = ReadInstalledApplications(warnings, cancellationToken)
            .OrderBy(application => application.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new InventoryNormalizer().Normalize(
            operatingSystem, hardware, devices, applications, DateTimeOffset.UtcNow)
            with
            {
                CollectionWarnings = warnings.Distinct().ToArray(),
                ApplicationInventoryComplete = beforeApplications == warnings.Count
            };
    }

    private static RawDevice ToDevice(
        Row item,
        IReadOnlyDictionary<string, Row> signedDrivers)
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

    private static IEnumerable<RawApplication> ReadInstalledApplications(List<string> warnings, CancellationToken token)
    {
        const string path = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        foreach (var (hive, registryView, view, architecture) in new[]
        {
            (RegistryHive.LocalMachine, RegistryView.Registry64, "64-bit", "x64"),
            (RegistryHive.LocalMachine, RegistryView.Registry32, "32-bit", "x86"),
            (RegistryHive.CurrentUser, RegistryView.Default, "Current user", "unknown")
        })
        {
            RegistryKey? root;
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, registryView);
                root = baseKey.OpenSubKey(path);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            { warnings.Add($"{view} application registry unavailable."); continue; }
            using var uninstallKey = root;
            if (uninstallKey is null)
                continue;

            string[] names;
            try { names = uninstallKey.GetSubKeyNames(); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            { warnings.Add($"{view} application registry unavailable."); continue; }
            foreach (var subKeyName in names)
            {
                token.ThrowIfCancellationRequested();
                RawApplication? app;
                try
                {
                    using var appKey = uninstallKey.OpenSubKey(subKeyName);
                    if (appKey == null)
                    {
                        warnings.Add($"Some {view} application entries changed during the scan.");
                        continue;
                    }
                    app = ReadApplication(appKey, subKeyName, view, architecture);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
                { warnings.Add($"Some {view} application entries were inaccessible."); continue; }
                if (app != null) yield return app;
            }
        }
    }

    private static RawApplication? ReadApplication(RegistryKey appKey, string subKeyName, string view, string architecture)
    {
        var name = (appKey.GetValue("DisplayName") as string)?.Trim();
        if (string.IsNullOrWhiteSpace(name)) return null;
        var uninstall = appKey.GetValue("UninstallString") as string;
        return new RawApplication(name, appKey.GetValue("Publisher") as string,
            appKey.GetValue("DisplayVersion") as string, appKey.GetValue("InstallLocation") as string,
            uninstall, view, architecture, InferInstallerType(uninstall, appKey.GetValue("WindowsInstaller")),
            appKey.GetValue("WinGetPackageIdentifier") as string, "Registry", $"{view}:{subKeyName}", name)
            { DisplayIcon = appKey.GetValue("DisplayIcon") as string };
    }

    private static string? Value(Row? item, string property) => item?.GetValueOrDefault(property)?.ToString();

    private static string[] ValueArray(Row item, string property) =>
        item.GetValueOrDefault(property) as string[] ?? Array.Empty<string>();

    private static int? IntValue(Row? item, string property) =>
        int.TryParse(Value(item, property), out var value) ? value : null;

    private static long? LongValue(Row? item, string property) =>
        long.TryParse(Value(item, property), out var value) ? value : null;

    private static bool? BoolValue(Row? item, string property) =>
        bool.TryParse(Value(item, property), out var value) ? value : null;

    private static string? InferInstallerType(string? uninstall, object? windowsInstaller)
    {
        if (windowsInstaller is int installer && installer == 1) return "MSI";
        if (uninstall?.Contains("msiexec", StringComparison.OrdinalIgnoreCase) == true) return "MSI";
        if (uninstall?.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == true) return "EXE";
        return null;
    }
}
