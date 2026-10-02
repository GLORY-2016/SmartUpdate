using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Applications;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class ScanPipelineTests
{
    [Fact]
    public async Task DiscoveryRunsOnceAndMatchingUsesReturnedCandidates()
    {
        var source = new CountingSource(Candidate());
        var result = await new ScanPipeline(new FixtureCollector(),
            new[] { source }, Array.Empty<IApplicationDiscoverySource>()).RunAsync();

        Assert.Equal(1, source.Calls);
        Assert.Equal(DiscoverySourceStatus.Found, result.Drivers.SourceResults.Single().Status);
        Assert.NotEmpty(result.Drivers.Matching.Results.Single().Candidates);
        Assert.Equal(CompatibilityStatus.Compatible,
            result.Drivers.Matching.Results.Single().Candidates.Single().Compatibility);
    }

    [Fact]
    public async Task UnavailableDiscoverySourceProducesNoRecommendation()
    {
        var source = new CountingSource(DiscoverySourceStatus.SourceUnavailable);
        var result = await new ScanPipeline(new FixtureCollector(),
            new[] { source }, Array.Empty<IApplicationDiscoverySource>()).RunAsync();

        Assert.Equal(DiscoverySourceStatus.SourceUnavailable,
            result.Drivers.SourceResults.Single().Status);
        Assert.DoesNotContain(result.Drivers.Intelligence.Evaluations
            .SelectMany(evaluation => evaluation.Decisions),
            decision => decision.Actionable);
    }

    private static DriverCandidate Candidate() =>
        new("1.0", "wua:test", "AMD", "GPU", null, null, "2.0.0.0", null,
            DriverDateKind.Missing, SignatureState.Unknown, WhqlState.Unknown, "Display",
            null, "x64", "10.0", "26200",
            new[] { InventoryNormalizer.ParseHardwareId(@"PCI\VEN_1002&DEV_15E7") },
            Array.Empty<NormalizedHardwareId>(), "OfficialMicrosoft");

    private sealed class CountingSource : IDriverDiscoverySource
    {
        private readonly DriverDiscoverySourceResult _result;
        public int Calls { get; private set; }
        public CountingSource(DriverCandidate candidate) =>
            _result = new("fake", DiscoverySourceStatus.Found, new[] { candidate },
                Array.Empty<string>(), TimeSpan.Zero);
        public CountingSource(DiscoverySourceStatus status) =>
            _result = new("fake", status, Array.Empty<DriverCandidate>(),
                new[] { "source unavailable" }, TimeSpan.Zero);
        public string SourceName => "fake";
        public Task<DriverDiscoverySourceResult> DiscoverAsync(
            DriverDiscoveryRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(_result);
        }
    }

    private sealed class FixtureCollector : IInventoryCollector
    {
        public Task<SystemInventory> CollectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new SystemInventory("1.0", DateTimeOffset.UtcNow,
                new RawInventory(
                    new OperatingSystemInfo("Windows", "10.0", "26200", "x64", null, null),
                    new HardwareInfo("AMD", "Test", "x64", null, null, 1, 1),
                    Array.Empty<RawDevice>(), Array.Empty<RawApplication>()),
                new NormalizedInventory(new[] { Device() }, Array.Empty<NormalizedApplication>()),
                new InventoryQualityReport(1, 1, 1, 0, 0, 0, 0, 0, 0, 1, 0, 0,
                    new Dictionary<string, int>(), new Dictionary<string, int>(),
                    new Dictionary<string, int>(), new Dictionary<string, int>())));

        private static NormalizedDevice Device() =>
            new("device", "GPU", "Display", "AMD",
                new[] { InventoryNormalizer.ParseHardwareId(@"PCI\VEN_1002&DEV_15E7") },
                Array.Empty<NormalizedHardwareId>(),
                new DriverInfo("AMD", "1.0.0.0", null, null, DriverDateKind.Missing,
                    "test.inf", null, SignatureState.Signed, WhqlState.Whql, "OK", 0,
                    new Dictionary<string, string>()),
                new DeviceClassification("PhysicalHardware", "Candidate", null),
                "group:device", null, DeviceImportance.High, Array.Empty<string>(),
                Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
    }
}
