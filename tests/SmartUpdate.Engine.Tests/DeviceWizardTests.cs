using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Installation;
using SmartUpdate.Engine.Inventory;
using Xunit;

namespace SmartUpdate.Engine.Tests;

// No test consents to opening a wizard. No test enumerates this machine.
public sealed class DeviceWizardTests
{
    private const string Id = @"PCI\VEN_1234&DEV_5678&SUBSYS_11223344";

    [Fact]
    public void DecliningNeverStartsADeviceOperation()
    {
        var finding = Finding();
        Assert.True(DeviceWizard.CanReview(finding));
        Assert.Equal(DeviceWizardResult.Denied, DeviceWizard.Show(finding, 0, confirmed: false));
    }

    [Fact]
    public void EligiblePeripheralRequiresItsOwnHardwareIdAndAnInstance()
    {
        var finding = Finding();
        Assert.True(DeviceWizard.CanReview(finding with { HardwareId = Id.ToLowerInvariant() }));
        Assert.False(DeviceWizard.CanReview(finding with { HardwareId = null }));
        Assert.False(DeviceWizard.CanReview(finding with { HardwareId = @"PCI\VEN_1234&DEV_5678" }));
        foreach (var invalid in new[] { "", "ROOT", Id, @"ROOT\Device\0000", Id + "\\A\0B" })
            Assert.False(DeviceWizard.CanReview(finding with
                { Device = finding.Device with { DeviceInstanceId = invalid } }));
    }

    [Theory]
    [InlineData("DiskDrive")]
    [InlineData("SCSIAdapter")]
    [InlineData("Firmware")]
    [InlineData("System")]
    [InlineData("Processor")]
    [InlineData("USB")]
    [InlineData("Unknown")]
    [InlineData(null)]
    public void BlockNonPeripheralAndUnknownClasses(string? deviceClass) =>
        Assert.False(DeviceWizard.CanReview(Finding(deviceClass)));

    [Fact]
    public void CriticalAndVirtualHardwareStayOutOfTheWizard()
    {
        var finding = Finding();
        Assert.False(DeviceWizard.CanReview(finding with
            { Device = finding.Device with { Importance = DeviceImportance.Critical } }));
        Assert.False(DeviceWizard.CanReview(finding with
            { Device = finding.Device with { Classification = new("VirtualDevice", "Candidate", null) } }));
    }

    [Theory]
    [InlineData(14)]
    [InlineData(22)]
    [InlineData(45)]
    [InlineData(null)]
    public void PendingRestartDisabledOrDisconnectedDevicesAreNotEligible(int? code) =>
        Assert.False(DeviceWizard.CanReview(Finding("Net", code)));

    [Fact]
    public void MissingDriverNeedsEvidenceOfAPeripheralClass()
    {
        Assert.True(DeviceWizard.CanReview(Finding(null, 28, @"PCI\CC_0200")));
        Assert.True(DeviceWizard.CanReview(Finding("Unknown", 28, @"PCI\CC_030000")));
        Assert.False(DeviceWizard.CanReview(Finding(null, 28)));
        Assert.False(DeviceWizard.CanReview(Finding(null, 28, @"PCI\CC_0106")));
        Assert.False(DeviceWizard.CanReview(Finding("SCSIAdapter", 28, @"PCI\CC_0200")));
    }

    private static DriverFinding Finding(string? deviceClass = "Net", int? problem = 0, string? compatible = null)
    {
        var raw = new RawDevice("Adapter", deviceClass, "Example", Id + @"\A", [Id],
            compatible is null ? [] : [compatible], null, null, null, null, null, null, null, null, problem,
            null, "test");
        var inventory = new InventoryNormalizer().Normalize(
            new("Windows", "10.0", "26000", "x64", null, null),
            new("Example", "Model", null, null, null, null, null), [raw], [], DateTimeOffset.UnixEpoch);
        return new(inventory.NormalizedInventory.Devices.Single(),
            problem == 28 ? DriverFindingStatus.Missing : DriverFindingStatus.NoOffer,
            null, "fixture", Id, null, null, null);
    }
}
