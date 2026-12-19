using System.Text;
using System.Text.Json;
using SmartUpdate.Engine.Applications;
using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Health;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;
using SmartUpdate.Gui;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class HealthAndCatalogTests
{
    private static SystemInventory Fixture(string brand = "LENOVO", string model = "21JT0000") =>
        new InventoryNormalizer().Normalize(
            new("Windows 11", "10.0", "26200", "x64", null, null),
            new(brand, model, "x64", null, null, 4, null),
            [new("Controller", "System", "Example", "PCI1", [@"PCI\VEN_1234&DEV_5678"], [],
                null, null, "20260717000000.000000+000", "oem77.inf", null, null, null, "Error", 28, null, "WMI"),
             new("Disabled", "Mouse", "Example", "USB1", [], [], null, null, null, null,
                null, null, null, "Error", 22, null, "WMI")],
            [new("Example Tool", "Vendor", "1.0", null, null, "64-bit", "x64", null, null, "Registry", "app", "Example Tool")
                { DisplayIcon = $"\"{Environment.SystemDirectory}\\fixture-private.exe\",0" },
             new("Share", "Vendor", "1.0", @"\\server\path", null, "x64", "x64", null, null, "Registry", "share", "Share")],
            DateTimeOffset.UtcNow);

    [Fact]
    public void LocalChecksUseEvidenceAndSkipRemoteOrUnknownPaths()
    {
        var scan = Fixture();
        var health = new DeviceHealth(path =>
        {
            Assert.False(path.StartsWith(@"\\", StringComparison.Ordinal));
            return Path.GetFileName(path) is "oem77.inf" or "fixture-private.exe" or "msvcp140.dll"
                ? PathState.Missing : PathState.Unknown;
        });
        var issues = health.Inspect(scan);
        Assert.Single(issues, i => i.Kind == FindingKind.MissingDriver);
        Assert.Contains(issues, i => i.Kind == FindingKind.MissingInf && i.HardwareId == @"PCI\VEN_1234&DEV_5678");
        Assert.Contains(issues, i => i.Kind == FindingKind.Device && i.Evidence.Contains("Code 22"));
        Assert.Contains(issues, i => i.Kind == FindingKind.ApplicationFile && i.Item == "Example Tool");
        Assert.DoesNotContain(issues, i => i.Kind is FindingKind.ApplicationFolder or FindingKind.SystemFile);
        Assert.DoesNotContain("fixture-private.exe", JsonSerializer.Serialize(scan));
        Assert.Equal("2026-07-17", scan.NormalizedInventory.Devices[0].Driver.NormalizedDate);
        Assert.Equal("Candidate", scan.NormalizedInventory.Devices[0].Classification.Updateability);
        Assert.Throws<OperationCanceledException>(() => health.Inspect(scan, new CancellationToken(true)));
    }

    [Fact]
    public void PackageLinksUseTheActualDeviceEvenWhenNamesOverlap()
    {
        var health = new DeviceHealth(path => path.EndsWith("oem77.inf", StringComparison.OrdinalIgnoreCase)
            ? PathState.Missing : PathState.Present);
        var findings = health.Inspect(Fixture());
        var missing = Assert.Single(findings, f => f.Kind == FindingKind.MissingDriver);
        var inf = Assert.Single(findings, f => f.Kind == FindingKind.MissingInf);
        var driver = new DriverCandidate("1.0", "driver", null, null, null, null, null, null,
            DriverDateKind.Missing, SignatureState.Unknown, WhqlState.Unknown, "System", null, "x64",
            "10.0", "26200", [], [], "OfficialMicrosoft");
        var option = new DownloadOption("Controller", "Windows Update", "Exact", Driver: driver)
            { MatchedDeviceIds = ["pci1"] };
        Assert.True(option.RelatesTo(missing));
        Assert.True(option.RelatesTo(inf));
        Assert.False(option.RelatesTo(missing with { DeviceInstanceId = "PCI2" }));
        Assert.False(option.RelatesTo(missing with { DeviceInstanceId = null }));
        Assert.DoesNotContain("PCI1", JsonSerializer.Serialize(missing));
    }

    [Fact]
    public void PackageLinksCannotUseAnApplicationNameAlone()
    {
        var offer = new DownloadOption("Example Tool", "WinGet", "2.0",
            Application: new ApplicationCandidate("Example.Tool", "Example Tool", null, "2.0",
                ApplicationInstallerType.Unknown, "unknown", "Example.Tool", null, "WinGet", null));
        var issue = new HealthFinding(FindingKind.ApplicationFolder, "Example Tool", "Missing folder", "Repair");
        Assert.False(offer.RelatesTo(issue));
        Assert.False(offer.RelatesTo(issue with { PackageId = "Other.Tool" }));
        Assert.True(offer.RelatesTo(issue with { PackageId = "Example.Tool" }));
    }

    [Fact]
    public async Task ScanRunsBothSourcesTogetherAndRetainsUnversionedDriversAndReviewOnlyApps()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = await new ScanPipeline(new FixtureCollector(),
            [new Drivers(signal)], [new Apps(signal)]).RunAsync(timeout.Token);
        Assert.Equal(2, result.Drivers.Discovery!.Candidates.Count);
        Assert.Equal(2, result.ApplicationEvaluations.Count);
        var decision = Assert.Single(result.ApplicationReport.Decisions);
        Assert.Equal(ApplicationDecisionState.Update, decision.Decision.State);
        Assert.False(decision.Actionable);
        Assert.False(decision.Decision.EligibleForInstall);
    }

    [Fact]
    public void LocalizedUpgradePreviewUsesAvailableVersionAndRejectsTruncatedIds()
    {
        const string text = """
            Nom                   ID                      Version  Disponible Source
            ------------------------------------------------------------------------
            Example Tool          Example.Tool            1.0      2.0        winget
            Other                 Other.Bad…              1.0      3.0        winget
            """;
        Assert.Equal("2.0", Assert.Single(WinGetOutputParser.Parse(text)).Version);
        Assert.Equal("1.0", Assert.Single(WinGetOutputParser.Parse(text, true)).Version);
        Assert.Equal("4.0", Assert.Single(WinGetOutputParser.Parse(
            """[null,{"Name":"Example Tool","Id":"Example.Tool","Version":"1.0","AvailableVersion":"4.0"}]""")).Version);
    }

    [Fact]
    public void SpecificHardwareMatchWinsOverEarlierVendorMatch()
    {
        var ids = new[] { InventoryNormalizer.ParseHardwareId(@"PCI\VEN_1002&DEV_5678&SUBSYS_00000000"),
            InventoryNormalizer.ParseHardwareId(@"PCI\VEN_1002&DEV_5678") };
        var device = new DeviceIdentity("PCI", "Graphics", "AMD", "Display", ids, [], "x64", "10.0", "26200");
        var candidate = new DriverCandidate("1.0", "first", "AMD", "AMD", null, null, null, null,
            DriverDateKind.Missing, SignatureState.Unknown, WhqlState.Unknown, "Display", null, "x64",
            "10.0", "26200", [ids[1]], [], "OfficialMicrosoft");
        Assert.Equal(MatchCategory.ExactMatch, DriverMatchingEngine.Evaluate(device, candidate).Category);
    }

    [Theory]
    [InlineData("8086", "Intel")]
    [InlineData("10DE", "NVIDIA")]
    [InlineData("1022", "AMD")]
    [InlineData("10EC", null)]
    public void ComponentSupportUsesPciIdentity(string vendor, string? expected)
    {
        var row = new DeviceRow("Test", "Display", "", "", "", "", "",
            InventoryNormalizer.ParseHardwareId($@"PCI\VEN_{vendor}&DEV_0001"));
        Assert.Equal(expected, row.ComponentVendor);
    }

    [Fact]
    public async Task CancellingWindowsRepairStopsBetweenSteps()
    {
        using var source = new CancellationTokenSource();
        var calls = new List<MaintenanceStep>();
        var maintenance = new WindowsMaintenance(step =>
        {
            calls.Add(step);
            source.Cancel();
            return Task.FromResult(0);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            maintenance.RunAsync(true, true, token: source.Token));
        Assert.Equal(MaintenanceStep.RestoreStore, Assert.Single(calls));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WindowsMaintenanceIsGatedAndReportsOnlyCurrentFileEvents(bool repair)
    {
        var calls = new List<MaintenanceStep>();
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "[SR] Cannot repair file old.dll\n");
            var tools = new WindowsMaintenance(step =>
            {
                calls.Add(step);
                File.AppendAllText(path, @"[SR] Cannot repair file C:\private\example.dll" + "\n");
                return Task.FromResult(0);
            }, path);
            await Assert.ThrowsAsync<InvalidOperationException>(() => tools.RunAsync(repair, false));
            Assert.Empty(calls);
            var report = await tools.RunAsync(repair, true);
            Assert.Equal(repair ? new[] { MaintenanceStep.RestoreStore, MaintenanceStep.RepairFiles } :
                [MaintenanceStep.CheckStore, MaintenanceStep.VerifyFiles], calls);
            Assert.Contains(report.Evidence, text => text.Contains("example.dll"));
            Assert.DoesNotContain(report.Evidence, text => text.Contains("old.dll") || text.Contains("private"));
            Assert.False(report.RestartRequired);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(3010, true)]
    [InlineData(5, false)]
    public async Task FailedOrRebootPendingDismStopsBeforeSfc(int status, bool restart)
    {
        var calls = 0;
        var result = await new WindowsMaintenance(_ => { calls++; return Task.FromResult(status); }).RunAsync(true, true);
        Assert.Equal(1, calls);
        Assert.Equal(restart, result.RestartRequired);
    }

    [Fact]
    public async Task LenovoModelAndOsMustMatchAndOnlyHashBoundOfficialPackagesCanBeStaged()
    {
        var calls = 0;
        var catalog = new ModelCatalog((url, _) =>
        {
            calls++;
            Assert.Equal("download.lenovo.com", url.Host);
            Assert.DoesNotContain("21JT", url.AbsoluteUri);
            return Task.FromResult(Encoding.UTF8.GetBytes($"""
                <ModelList><Model name="ThinkPad"><Types><Type>21AB,21JT</Type></Types>
                <SCCM os="win11" version="24H2" crc="{new string('a', 64)}">https://download.lenovo.com/pccbbs/mobiles/pack.exe</SCCM>
                <SCCM os="win10">https://download.lenovo.com/pccbbs/mobiles/old.exe</SCCM>
                <SCCM os="win11" crc="{new string('a', 64)}">https://other.invalid/pack.exe</SCCM>
                <SCCM os="win11">https://download.lenovo.com/pccbbs/mobiles/unverified.exe</SCCM>
                </Model></ModelList>
                """));
        });
        var result = await catalog.SearchAsync(Fixture(), default);
        Assert.Equal(3, result.Packs.Count);
        Assert.Single(result.Packs, p => p.Package != null);
        Assert.Contains("cached", (await catalog.SearchAsync(Fixture(), default)).Summary);
        Assert.Equal(1, calls);
        Assert.Empty((await catalog.SearchAsync(Fixture(model: "21XX"), default)).Packs);
    }

    [Theory]
    [InlineData("Dell Inc.", "<Root xmlns='urn:Dell'><DriverPackage releaseID='A42'><SupportedSystems><Model name='Test PC'/></SupportedSystems><OperatingSystem osCode='Windows11' osArch='x64'/></DriverPackage></Root>")]
    [InlineData("HP", "<NewDataSet><ProductOSDriverPack><SystemName>Test PC</SystemName><OSName>Windows 11 24H2</OSName><SoftPaqId>sp0001</SoftPaqId></ProductOSDriverPack></NewDataSet>")]
    public async Task OtherCatalogReferencesStayOutOfInstallationPlans(string maker, string xml)
    {
        var catalog = new ModelCatalog((_, _) => Task.FromResult(Encoding.UTF8.GetBytes(xml)));
        var result = await catalog.SearchAsync(Fixture(maker, "Test PC"), default);
        Assert.Null(Assert.Single(result.Packs).Package);
        Assert.Empty((await catalog.SearchAsync(Fixture(maker, "Other PC"), default)).Packs);
    }

    [Fact]
    public async Task CatalogFailureIsNotCachedAsNoUpdates()
    {
        var calls = 0;
        var catalog = new ModelCatalog((_, _) =>
        {
            calls++;
            return Task.FromResult(Encoding.UTF8.GetBytes("<!DOCTYPE ModelList><ModelList/>"));
        });
        for (var i = 0; i < 2; i++)
            Assert.Contains("unavailable", (await catalog.SearchAsync(Fixture(), default)).Summary);
        Assert.Equal(2, calls);
    }

    private sealed class FixtureCollector : IInventoryCollector
    {
        public Task<SystemInventory> CollectAsync(CancellationToken cancellationToken = default) => Task.FromResult(Fixture());
    }

    private sealed class Drivers(TaskCompletionSource signal) : IDriverDiscoverySource
    {
        public string SourceName => "Test driver source";
        public async Task<DriverDiscoverySourceResult> DiscoverAsync(DriverDiscoveryRequest request, CancellationToken cancellationToken)
        {
            await signal.Task.WaitAsync(cancellationToken);
            var candidate = new DriverCandidate("1.0", "wu:first", "Vendor", "Vendor", null, null, null, null,
                DriverDateKind.Missing, SignatureState.Unknown, WhqlState.Unknown, "System", null, "x64", "10.0",
                "26200", request.HardwareIds, [], "OfficialMicrosoft") { SourceIdentifier = "first" };
            return new(SourceName, DiscoverySourceStatus.Found, [candidate, candidate with
                { CandidateId = "wu:second", SourceIdentifier = "second" }], [], TimeSpan.Zero);
        }
    }

    private sealed class Apps(TaskCompletionSource signal) : IApplicationDiscoverySource
    {
        public string Name => "WinGet";
        public Task<ApplicationDiscoverySourceResult> DiscoverAsync(ApplicationDiscoveryRequest request,
            CancellationToken cancellationToken = default)
        {
            signal.TrySetResult();
            return Task.FromResult(new ApplicationDiscoverySourceResult(Name, ApplicationSourceStatus.Found,
                [new("Example.Tool", "Example Tool", null, "2.0", ApplicationInstallerType.Msi, "x64",
                    "Example.Tool", null, Name, new string('a', 64))], [], DateTimeOffset.UtcNow));
        }
    }
}
