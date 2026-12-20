using SmartUpdate.Engine.Inventory;

namespace SmartUpdate.Engine.Health;

public enum FindingKind { Device, MissingDriver, MissingInf, ApplicationFolder, ApplicationFile, SystemFile, Runtime }
public sealed record HealthFinding(FindingKind Kind, string Item, string Evidence, string NextStep,
    string? HardwareId = null, string? RuntimeArchitecture = null, string? PackageId = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? DeviceInstanceId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? LocalPath { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? InstalledVersion { get; init; }
}

public enum PathState { Present, Missing, Unknown }
public sealed record FileInspection(IReadOnlyList<HealthFinding> Findings, int CheckedPaths, int UnreadablePaths);

public sealed class DeviceHealth(Func<string, PathState>? probe = null)
{
    private readonly Func<string, PathState> _probe = probe ?? Probe;

    public IReadOnlyList<HealthFinding> Inspect(SystemInventory inventory, CancellationToken token = default) =>
        InspectWithCoverage(inventory, token).Findings;

    public FileInspection InspectWithCoverage(SystemInventory inventory, CancellationToken token = default)
    {
        var findings = new List<HealthFinding>();
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var checkedPaths = new Dictionary<string, PathState>(StringComparer.OrdinalIgnoreCase);
        bool Missing(string path)
        {
            token.ThrowIfCancellationRequested();
            if (!checkedPaths.TryGetValue(path, out var state))
                checkedPaths[path] = state = _probe(path);
            return state == PathState.Missing;
        }

        foreach (var device in inventory.NormalizedInventory.Devices)
        {
            token.ThrowIfCancellationRequested();
            var id = device.HardwareIds.FirstOrDefault()?.Raw;
            if (device.Driver.ProblemCode is > 0 and var code)
            {
                var (symptom, advice) = code switch
                {
                    28 => ("Driver not installed", "Check Windows Update and model-specific drivers."),
                    10 => ("Device cannot start", "Check connections and the manufacturer's driver."),
                    22 => ("Device disabled", "Check whether it was disabled intentionally."),
                    31 or 39 => ("Windows cannot load the driver", "Check driver files and the vendor package."),
                    43 => ("Device reported an error", "Check hardware, power and vendor diagnostics."),
                    45 => ("Device disconnected", "Reconnect if needed. A new driver may not be required."),
                    52 => ("Signature could not be verified", "Use a signed package from Windows Update."),
                    _ => ("Windows reported a device problem", "Inspect the device in Device Manager.")
                };
                findings.Add(new(code == 28 ? FindingKind.MissingDriver : FindingKind.Device,
                    device.Name, $"Code {code} · {symptom}", advice, id)
                    { DeviceInstanceId = device.DeviceInstanceId });
            }
            var inf = device.Driver.InfName;
            if (!string.IsNullOrWhiteSpace(inf) && inf.EndsWith(".inf", StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(inf) == inf && inf.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
                && Missing(Path.Combine(windows, "INF", inf)))
                findings.Add(new(FindingKind.MissingInf, device.Name, $"{inf} absent from Windows\\INF",
                    "Review the full driver package. Do not replace individual INF files.", id)
                    { DeviceInstanceId = device.DeviceInstanceId });
        }
        var systemRoot = Path.GetPathRoot(windows)!;
        bool IsLocal(string? path) => !string.IsNullOrWhiteSpace(path) &&
            path.StartsWith(systemRoot, StringComparison.OrdinalIgnoreCase) &&
            !path.Contains('%') && !path.Contains("..") && !path.AsSpan(2).Contains(':') &&
            !path.Contains('"') && !path.Any(char.IsControl);
        var manifests = 0;
        foreach (var app in inventory.RawInventory.Applications)
        {
            token.ThrowIfCancellationRequested();
            var path = app.InstallLocation?.Trim().Trim('"');
            // Never chase network shares or disconnected drives from registry entries.
            if (IsLocal(path) && Missing(path!))
            {
                findings.Add(new(FindingKind.ApplicationFolder, app.Name, "Registered install folder missing",
                    "Check for a stale entry. Use Repair or reinstall from the publisher.",
                    PackageId: app.PackageManagerIdentity) { LocalPath = path, InstalledVersion = app.Version });
                continue;
            }
            // DisplayIcon may point at an executable or resource DLL. Never run this registry value.
            var icon = app.DisplayIcon?.Trim();
            if (string.IsNullOrWhiteSpace(icon)) continue;
            var comma = icon.LastIndexOf(',');
            if (comma > 0 && int.TryParse(icon[(comma + 1)..], out _)) icon = icon[..comma];
            icon = icon.Trim().Trim('"');
            if (!IsLocal(icon) || !(icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                icon.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))) continue;
            if (Missing(icon))
            {
                findings.Add(new(FindingKind.ApplicationFile, app.Name,
                    $"Registered icon file missing: {Path.GetFileName(icon)}",
                    "Check whether the app moved. Repair only if affected.", PackageId: app.PackageManagerIdentity)
                    { LocalPath = icon, InstalledVersion = app.Version });
                continue;
            }
            if (!icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                checkedPaths[icon] != PathState.Present || manifests >= 256) continue;
            manifests++;
            foreach (var assembly in ManagedDependencies.Read(icon))
            {
                var dll = Path.Combine(Path.GetDirectoryName(icon)!, assembly);
                if (Missing(dll))
                    findings.Add(new(FindingKind.ApplicationFile, app.Name,
                        $"Project DLL missing: {assembly}", "Repair the full application package.",
                        PackageId: app.PackageManagerIdentity) { LocalPath = dll, InstalledVersion = app.Version });
            }
        }

        foreach (var file in new[] { "kernel32.dll", "user32.dll", "advapi32.dll", "ucrtbase.dll", "ntdll.dll",
            "combase.dll", "ole32.dll", "oleaut32.dll", "shell32.dll", "gdi32.dll", "ws2_32.dll",
            "winhttp.dll", "crypt32.dll", "bcrypt.dll", "msvcrt.dll", "d3d11.dll", "dxgi.dll", "sfc.exe", "Dism.exe" })
            if (Missing(Path.Combine(Environment.SystemDirectory, file)))
                findings.Add(new(FindingKind.SystemFile, file, "Not found in System32",
                    "Run Verify Windows to check protected files."));
        if (System.Runtime.InteropServices.RuntimeInformation.OSArchitecture ==
            System.Runtime.InteropServices.Architecture.X64)
        {
            foreach (var (arch, folder) in new[] { ("x64", "System32"), ("x86", "SysWOW64") })
            {
                var files = new[] { "vcruntime140.dll", "msvcp140.dll", "msvcp140_1.dll", "msvcp140_2.dll", "concrt140.dll" };
                var absent = (arch == "x64" ? files.Append("vcruntime140_1.dll") : files)
                    .Where(file => Missing(Path.Combine(windows, folder, file))).ToArray();
                if (absent.Length != 0)
                    findings.Add(new(FindingKind.Runtime, $"Visual C++ v14 ({arch})",
                        $"Not in {folder}: {string.Join(", ", absent)}",
                        "Optional. Download the Microsoft runtime only if an app needs it.",
                        RuntimeArchitecture: arch));
            }
        }
        return new(findings.Distinct().ToArray(), checkedPaths.Count,
            checkedPaths.Values.Count(state => state == PathState.Unknown));
    }

    internal static PathState Probe(string path)
    {
        try { _ = File.GetAttributes(path); return PathState.Present; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        { return PathState.Missing; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException or
            NotSupportedException or System.Security.SecurityException)
        { return PathState.Unknown; }
    }
}
