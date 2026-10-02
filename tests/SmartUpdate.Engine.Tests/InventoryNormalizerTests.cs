using SmartUpdate.Engine.Inventory;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class InventoryNormalizerTests
{
    [Fact]
    public void ParsesPciHardwareIdWithoutLosingRawValue()
    {
        var parsed = InventoryNormalizer.ParseHardwareId(
            @"PCI\VEN_1002&DEV_15E7&SUBSYS_50D517AA&REV_C5");

        Assert.Equal("PCI", parsed.Bus);
        Assert.Equal("1002", parsed.VendorId);
        Assert.Equal("15E7", parsed.DeviceId);
        Assert.Equal("50D517AA", parsed.SubsystemId);
        Assert.Equal("C5", parsed.Revision);
        Assert.Equal(@"PCI\VEN_1002&DEV_15E7&SUBSYS_50D517AA&REV_C5", parsed.Raw);
    }

    [Fact]
    public void TreatsWindowsLegacyDriverDateAsNonAgeEvidence()
    {
        var result = InventoryNormalizer.NormalizeDriverDate("2006-06-21");

        Assert.Equal(DriverDateKind.LegacyDefault, result.Kind);
        Assert.Equal("2006-06-21", result.Normalized);
    }

    [Theory]
    [InlineData("Microsoft Bluetooth Enumerator", "BluetoothChildService", "NotApplicable")]
    [InlineData("AMD Radeon Graphics", "PhysicalHardware", "Candidate")]
    [InlineData("Hyper-V Virtual Ethernet Adapter", "VirtualDevice", "NotApplicable")]
    public void ClassifiesDevicesByEvidence(string name, string category, string updateability)
    {
        var raw = Device(name, "Display", name.Contains("Microsoft") ? "Microsoft" : "AMD");

        var result = InventoryNormalizer.Classify(raw);

        Assert.Equal(category, result.Category);
        Assert.Equal(updateability, result.Updateability);
    }

    [Fact]
    public void GroupsRuntimeComponents()
    {
        var normalizer = new InventoryNormalizer();
        var result = normalizer.Normalize(
            new OperatingSystemInfo("Windows", "1", "1", "x64", null, null),
            new HardwareInfo(null, null, null, null, null, null, null),
            Array.Empty<RawDevice>(),
            new[]
            {
                App("Microsoft Visual C++ 2015-2022 Redistributable (x64)"),
                App("Microsoft Visual C++ 2015-2022 Redistributable (x86)")
            },
            DateTimeOffset.UtcNow);

        Assert.Single(result.NormalizedInventory.Applications);
        Assert.Equal("Microsoft Visual C++ Runtime", result.NormalizedInventory.Applications[0].LogicalGroup);
        Assert.Equal(2, result.NormalizedInventory.Applications[0].RawRegistryKeys.Count);
    }

    [Fact]
    public void GroupsChildDevicesByParentAndPreservesRawRecords()
    {
        var normalizer = new InventoryNormalizer();
        var devices = new[]
        {
            Device("Parent", "Processor", null) with { DeviceInstanceId = "PARENT", ParentDeviceId = null },
            Device("Child", "Processor", null) with { DeviceInstanceId = "CHILD", ParentDeviceId = "PARENT" }
        };

        var result = normalizer.Normalize(
            new OperatingSystemInfo(null, null, null, null, null, null),
            new HardwareInfo(null, null, null, null, null, null, null),
            devices, Array.Empty<RawApplication>(), DateTimeOffset.UtcNow);

        Assert.Equal(2, result.RawInventory.Devices.Count);
        Assert.Single(result.NormalizedInventory.Devices.Select(d => d.PhysicalDeviceGroup).Distinct());
    }

    private static RawDevice Device(string name, string pnpClass, string? provider) =>
        new(name, pnpClass, provider, name, new[] { @"PCI\VEN_1002&DEV_15E7" },
            Array.Empty<string>(), provider, "1.0", "2006-06-21", "x.inf", null, true, null,
            "OK", 0, null, "Test");

    private static RawApplication App(string name) =>
        new(name, "Microsoft", "1.0", null, null, "64-bit", "x64", "MSI", null,
            "Registry", name, name);
}
