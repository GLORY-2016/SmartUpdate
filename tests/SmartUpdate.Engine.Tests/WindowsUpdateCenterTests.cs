using SmartUpdate.Engine.Installation;
using SmartUpdate.Engine.Inventory;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class WindowsUpdateCenterTests
{
    private static readonly WindowsUpdateOffer Offer = new(
        "565104cd-4775-49cd-93b7-38a76dd09d92", 42, "Security Update", "KB5000001", 4200);

    [Fact]
    public void SearchRetainsDistinctRevisionsAndIgnoresDuplicateIdentities()
    {
        var scan = WindowsUpdateScan.FromSearch(2, [
            Offer, Offer with { UpdateId = Offer.UpdateId.ToUpperInvariant() },
            Offer with { Revision = 43 }]);
        Assert.True(scan.Available);
        Assert.Null(scan.Error);
        Assert.Equal([42, 43], scan.Offers.Select(x => x.Revision).ToArray());
        Assert.Equal("KB5000001", scan.Offers[0].Kb);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void FailedOrPartialSearchIsNeverAnEmptySuccessfulSearch(int result)
    {
        var scan = WindowsUpdateScan.FromSearch(result, [Offer]);
        Assert.False(scan.Available);
        Assert.NotNull(scan.Error);
        Assert.Empty(scan.Offers);
        var complete = WindowsUpdateScan.FromSearch(2, []);
        Assert.True(complete.Available);
        Assert.Empty(complete.Offers);
    }

    [Fact]
    public void IncompleteOrMalformedUpdateIdentityStopsTheScan()
    {
        foreach (var bad in new[]
        {
            Offer with { UpdateId = "missing" }, Offer with { UpdateId = Guid.Empty.ToString() },
            Offer with { Revision = -1 }, Offer with { Title = " " }, Offer with { DownloadBytes = -1 }
        })
        {
            var scan = WindowsUpdateScan.FromSearch(2, [Offer, bad]);
            Assert.False(scan.Available);
            Assert.Empty(scan.Offers);
            Assert.NotNull(scan.Error);
        }
    }

    [Theory]
    [InlineData(2, 2, 0, 0, true)]
    [InlineData(2, 3, 0, 0, false)]
    [InlineData(3, 2, 0, 0, false)]
    [InlineData(2, 2, -1, 0, false)]
    [InlineData(2, 2, 0, -1, false)]
    [InlineData(4, 2, 0, 0, false)]
    public void SuccessRequiresBothOperationAndItem(int operation, int item, int hr, int itemHr, bool success) =>
        Assert.Equal(success, WindowsUpdateOutcome.Succeeded(operation, item, hr, itemHr));

    [Fact]
    public async Task CancelledScanNeverLaunchesAWorker()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WindowsUpdateCenter.ScanAsync(cancel.Token));
    }

    [Fact]
    public void DriverGuardRequiresOneExactPhysicalDeviceAndConsistentState()
    {
        const string hardware = @"PCI\VEN_1234&DEV_AAAA&SUBSYS_11112222";
        var device = new RawDevice("Adapter", "Net", "Example", "instance-a", [hardware], [],
            "Example", "1.0", null, "oem12.inf", null, true, null, "OK", 0, null, "test");
        var before = WindowsDriverTarget.Resolve([device], hardware.ToLowerInvariant(), "NET");
        Assert.NotNull(before);
        Assert.Equal("instance-a", before.InstanceId);
        Assert.NotEqual(before, WindowsDriverTarget.Resolve([device with { DriverVersion = "1.1" }], hardware, "Net"));
        Assert.Null(WindowsDriverTarget.Resolve([], hardware, "Net"));
        Assert.Null(WindowsDriverTarget.Resolve([device, device with { DeviceInstanceId = "instance-b" }], hardware, "Net"));
        Assert.Null(WindowsDriverTarget.Resolve([device], @"PCI\VEN_1234&DEV_AAAA", "Net"));
        Assert.Null(WindowsDriverTarget.Resolve([device], hardware, "Display"));
        Assert.Null(WindowsDriverTarget.Resolve([device with { PnpClass = "Firmware" }], hardware, "Firmware"));
        Assert.Null(WindowsDriverTarget.Resolve([device with { ProblemCode = 45 }], hardware, "Net"));
        Assert.Null(WindowsDriverTarget.Resolve([device with { Name = "Virtual adapter" }], hardware, "Net"));
    }
}
