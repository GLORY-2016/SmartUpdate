using SmartUpdate.Engine.Decision;
using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class DriverDiagnosticsTests
{
    private const string Gpu = @"PCI\VEN_10DE&DEV_1C82";
    private const string Nic = @"USB\VID_0BDA&PID_8153";

    [Fact]
    public async Task SamePublisherOffersSurviveAndAreAssignedToTheCorrectDevices()
    {
        var gpu = Offer(Gpu);
        var nic = Offer(Nic);
        var inventory = Inventory("Dell Inc.",
            Device("Missing identity", null) with { Manufacturer = null, ProblemCode = 10 },
            Device("Generic GPU", Gpu) with
            {
                HardwareIds = [Gpu + "&SUBSYS_01234567&REV_A1", Gpu],
                DriverProvider = "Microsoft"
            },
            Device("USB Ethernet", Nic) with { DriverProvider = "Microsoft" });
        var (scan, findings) = await Scan(inventory, DiscoverySourceStatus.Found, nic, gpu, nic);

        Assert.Equal(2, scan.Discovery!.Candidates.Count);
        Assert.Equal(DriverFindingStatus.Problem, findings[0].Status);
        Assert.Equal(gpu.SourceIdentifier, findings[1].Candidate?.SourceIdentifier);
        Assert.Equal(nic.SourceIdentifier, findings[2].Candidate?.SourceIdentifier);
        Assert.All(findings.Skip(1), item => Assert.Equal(DriverFindingStatus.OfficialOffer, item.Status));
        Assert.All(scan.Decisions.Evaluations.SelectMany(e => e.Decisions), decision =>
            Assert.False(decision.EligibleForUpdateConsideration));
    }

    [Fact]
    public async Task MissingIsBasedOnCode28AndDoesNotRequireAnInstalledVersion()
    {
        var inventory = Inventory("HP",
            Device("Unconfigured", Nic) with { DriverVersion = null, ProblemCode = 28, PnpClass = "System" },
            Device("No version", Gpu) with { DriverVersion = null },
            Device("Disabled", @"PCI\VEN_1002&DEV_15E7") with { ProblemCode = 22 });
        var (_, findings) = await Scan(inventory, DiscoverySourceStatus.Found, Offer(Nic));
        Assert.Equal(DriverFindingStatus.Missing, findings[0].Status);
        Assert.NotNull(findings[0].Candidate);
        Assert.Contains("28", findings[0].Evidence);
        Assert.NotEqual(DriverFindingStatus.Missing, findings[1].Status);
        Assert.Equal(DriverFindingStatus.Problem, findings[2].Status);
        Assert.Contains("disabled", findings[2].Evidence);
    }

    [Theory]
    [InlineData(DiscoverySourceStatus.Timeout, DriverFindingStatus.Unavailable)]
    [InlineData(DiscoverySourceStatus.SourceUnavailable, DriverFindingStatus.Unavailable)]
    [InlineData(DiscoverySourceStatus.NetworkError, DriverFindingStatus.Unavailable)]
    [InlineData(DiscoverySourceStatus.NotFound, DriverFindingStatus.NoOffer)]
    public async Task FailedSearchIsNotReportedAsCurrent(DiscoverySourceStatus source, DriverFindingStatus expected)
    {
        var (_, items) = await Scan(Inventory("Unknown", Device("GPU", Gpu)), source);
        Assert.Equal(expected, Assert.Single(items).Status);
    }

    [Fact]
    public async Task NeverConfusesAnOfficialOfferWithProofOfANewerVersion()
    {
        var inventory = Inventory("Other", Device("GPU", Gpu));
        foreach (var (version, status) in new (string?, DriverFindingStatus)[]
        {
            ("2.0", DriverFindingStatus.Newer),
            ("0.8", DriverFindingStatus.NoOffer),
            ("1.0", DriverFindingStatus.NoOffer),
            (null, DriverFindingStatus.OfficialOffer)
        })
        {
            var (_, items) = await Scan(inventory, DiscoverySourceStatus.Found, Offer(Gpu) with { Version = version });
            Assert.Equal(status, Assert.Single(items).Status);
        }
        var (_, differentPublisher) = await Scan(inventory, DiscoverySourceStatus.Found,
            Offer(Gpu) with { Version = "2.0", Provider = "Another vendor" });
        Assert.Equal(DriverFindingStatus.OfficialOffer, differentPublisher.Single().Status);
    }

    [Fact]
    public async Task UnidentifiedOfferCannotBeAssignedOrReportedAsACompletedNegative()
    {
        var inventory = Inventory("Custom PC", Device("GPU", Gpu));
        var (_, items) = await Scan(inventory, DiscoverySourceStatus.Found,
            Offer(Gpu) with { HardwareIds = [], PnpClass = "Display" });
        Assert.Equal(DriverFindingStatus.Uncertain, Assert.Single(items).Status);
        Assert.Null(items[0].Candidate);
    }

    [Fact]
    public async Task NoOfferBasedOnlyOnAPciFamilyOrUsbCompositeDevice()
    {
        var inventory = Inventory("Unknown",
            Device("Display", Gpu + "&SUBSYS_00000001"), Device("Composite", Nic + "&MI_00"));
        var (scan, items) = await Scan(inventory, DiscoverySourceStatus.Found,
            Offer(Gpu + "&SUBSYS_00000002"), Offer(Nic + "&MI_01"));
        Assert.All(items, item => Assert.Null(item.Candidate));
        Assert.DoesNotContain(scan.Matching.Results[1].Candidates,
            match => match.Compatibility == CompatibilityStatus.Compatible);
    }

    [Theory]
    [InlineData("Dell Inc.", "Dell")]
    [InlineData("LENOVO", "Lenovo")]
    [InlineData("Hewlett-Packard", "HP")]
    [InlineData("ASUSTeK COMPUTER INC.", "ASUS")]
    [InlineData("Acer", "Acer")]
    [InlineData("Micro-Star International Co., Ltd.", "MSI")]
    [InlineData("Custom PC", "NVIDIA")]
    public async Task SupportUsesTheCurrentMachineOrComponentAndNoInstanceData(string maker, string portal)
    {
        var (_, items) = await Scan(Inventory(maker, Device("GPU", Gpu) with
        {
            DeviceInstanceId = Gpu + @"\PRIVATE-SERIAL"
        }), DiscoverySourceStatus.NotFound);
        var result = Assert.Single(items);
        Assert.Equal(portal, result.SupportName);
        Assert.True(DriverDiagnostics.IsSupportLink(result.SupportUrl));
        Assert.True(DriverDiagnostics.IsSupportLink(result.CatalogUrl));
        if (portal != "NVIDIA")
        {
            Assert.Equal("NVIDIA", result.ComponentName);
            Assert.True(DriverDiagnostics.IsSupportLink(result.ComponentUrl));
        }
        else Assert.Null(result.ComponentUrl);
        Assert.Equal("?q=" + Uri.EscapeDataString(Gpu), result.CatalogUrl!.Query);
        Assert.DoesNotContain("PRIVATE", result.CatalogUrl.AbsoluteUri);
    }

    [Fact]
    public async Task MicrosoftBasicDisplayAdapterUsesPCAndGpuPortalsWithoutInferringAnUpdate()
    {
        var (_, items) = await Scan(Inventory("HP",
            Device("Microsoft Basic Display Adapter", @"PCI\VEN_8086&DEV_5916") with
            {
                Manufacturer = "Microsoft",
                DriverProvider = "Microsoft",
                InfName = "basicdisplay.inf"
            },
            Device("Realtek USB", Nic)), DiscoverySourceStatus.NotFound);
        Assert.Equal(2, items.Count);
        Assert.Equal("Intel", items[0].ComponentName);
        Assert.Equal("Realtek", items[1].ComponentName);
        Assert.All(items, item =>
        {
            Assert.Equal("HP", item.SupportName);
            Assert.True(DriverDiagnostics.IsSupportLink(item.ComponentUrl));
            Assert.Equal(DriverFindingStatus.NoOffer, item.Status);
            Assert.Null(item.Candidate);
        });
    }

    [Fact]
    public async Task CatalogNeverUsesBluetoothAddressesSerialsOrArbitraryUrlParameters()
    {
        var inventory = Inventory("Unknown",
            Device("Bluetooth", @"BTHENUM\DEV_AABBCCDDEEFF"),
            Device("USB instance", Nic + @"\PRIVATE-SERIAL"),
            Device("Bad query", Gpu + "&url=https://example.org"));
        var (_, results) = await Scan(inventory, DiscoverySourceStatus.NotFound);
        Assert.Equal(3, results.Count);
        Assert.All(results, finding => Assert.Null(finding.CatalogUrl));
        Assert.False(DriverDiagnostics.IsSupportLink(new Uri("https://www.dell.com/redirect?target=evil")));
        Assert.False(DriverDiagnostics.IsSupportLink(new Uri("https://support.hp.com@evil.invalid/us-en/drivers")));
        Assert.False(DriverDiagnostics.IsSupportLink(new Uri("file:///C:/test.html")));
        Assert.False(DriverDiagnostics.IsSupportLink(new Uri("https://www.catalog.update.microsoft.com/Search.aspx?q=x&redirect=1")));
    }

    [Fact]
    public void ReadsWindowsDeviceProviderDatesAndUsbProductIds()
    {
        var id = InventoryNormalizer.ParseHardwareId(Nic + "&REV_3000");
        Assert.Equal("0BDA", id.VendorId);
        Assert.Equal("8153", id.DeviceId);
        Assert.Equal("3000", id.Revision);
        Assert.Equal((DriverDateKind.LegacyDefault, "2006-06-21"),
            InventoryNormalizer.NormalizeDriverDate("20060621000000.000000+000"));
    }

    private static RawDevice Device(string name, string? id) => new(name, "Display", "Example", name,
        id is null ? [] : [id], [], "Example", "1.0", null, null, null, true, null, "OK", 0, null, "Test");

    private static SystemInventory Inventory(string manufacturer, params RawDevice[] devices) =>
        new InventoryNormalizer().Normalize(new("Windows", "10.0", "22631", "x64", null, null),
            new(manufacturer, "Model", "x64", null, null, null, null), devices, [], DateTimeOffset.UtcNow);

    private static DriverCandidate Offer(string id)
    {
        var guid = Guid.NewGuid().ToString("D");
        return new DriverCandidate("1.0", "wu:" + guid, "Example", null, null, null, null,
            null, DriverDateKind.Missing, SignatureState.Unknown, WhqlState.Unknown,
            null, null, "x64", "10.0", "22631", [InventoryNormalizer.ParseHardwareId(id)], [], "OfficialMicrosoft")
        { SourceIdentifier = guid, UpdateRevision = 2 };
    }

    private static async Task<(DriverScanPipelineResult, IReadOnlyList<DriverFinding>)> Scan(
        SystemInventory inventory, DiscoverySourceStatus status, params DriverCandidate[] candidates)
    {
        var pipeline = new DriverScanPipeline([new WindowsUpdateDriverDiscoverySource(new Provider(status, candidates))]);
        var result = await pipeline.RunAsync(inventory);
        return (result, DriverDiagnostics.Analyze(inventory, result));
    }

    private sealed class Provider(DiscoverySourceStatus status, DriverCandidate[] candidates) : IMicrosoftDriverDiscoveryProvider
    {
        public Task<MicrosoftProviderResult> SearchAsync(
            DriverDiscoveryRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new MicrosoftProviderResult(status, candidates, [], TimeSpan.Zero));
    }
}
