using SmartUpdate.Engine.Inventory;

namespace SmartUpdate.Engine.Installation;

/// <summary>
/// An additional guard for the command-line WUA worker. WUA selects an update,
/// not a particular PnP instance. Ambiguous targets require review in Windows.
/// </summary>
public sealed record WindowsDriverTarget(
    string InstanceId, string? Provider, string? DriverVersion, string? InfName, int ProblemCode)
{
    public static WindowsDriverTarget? Resolve(IEnumerable<RawDevice> devices, string? hardwareId, string? driverClass)
    {
        if (string.IsNullOrWhiteSpace(hardwareId) || string.IsNullOrWhiteSpace(driverClass) ||
            string.Equals(driverClass, "Firmware", StringComparison.OrdinalIgnoreCase))
            return null;
        var matches = devices.Where(d => d.HardwareIds.Contains(hardwareId, StringComparer.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (matches.Length != 1) return null;
        var device = matches[0];
        if (string.IsNullOrWhiteSpace(device.DeviceInstanceId) ||
            !string.Equals(device.PnpClass, driverClass, StringComparison.OrdinalIgnoreCase) ||
            device.ProblemCode is not (0 or 28) ||
            InventoryNormalizer.Classify(device).Category != "PhysicalHardware")
            return null;
        return new(device.DeviceInstanceId, device.DriverProvider, device.DriverVersion,
            device.InfName, device.ProblemCode.Value);
    }
}
