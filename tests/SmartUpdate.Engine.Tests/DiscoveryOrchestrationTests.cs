using SmartUpdate.Engine.Decision;
using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class DiscoveryOrchestrationTests
{
    [Fact]
    public async Task DiscoveryCandidatesFlowThroughMatchingAndDecision()
    {
        var candidate = new DriverCandidate("1.0", "microsoft-update", "Microsoft", "AMD",
            null, null, "2.0", null, DriverDateKind.Missing, SignatureState.Unknown,
            WhqlState.Unknown, "Display", null, "x64", "10.0", "26200",
            Array.Empty<NormalizedHardwareId>(), Array.Empty<NormalizedHardwareId>(),
            "OfficialMicrosoft");
        var pipeline = new DriverDiscoveryOrchestrator(
            new DriverDiscoveryEngine(new[] { new FixedSource(candidate) }));

        var result = await pipeline.RunAsync(Device("1.0.0.0"),
            new OperatingSystemInfo("Windows", "10.0", "26200", "x64", null, null));

        Assert.Single(result.Discovery.Candidates);
        Assert.Equal(MatchCategory.Unknown, Assert.Single(result.Matches).Candidates[0].Category);
        Assert.Equal(DecisionState.Unknown, Assert.Single(result.Decisions).Decisions[0].State);
        Assert.Null(result.Decisions[0].BestDecision);
    }

    [Fact]
    public async Task HungSourceDoesNotBlockOrchestrationCancellation()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        var task = new DriverDiscoveryOrchestrator(
            new DriverDiscoveryEngine(new[] { new BlockingSource() }))
            .RunAsync(Device("1.0.0.0"), new OperatingSystemInfo(null, null, null, "x64", null, null), cancellation.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public async Task RealInstalledDriverReachesDecisionAsRecommendedUpdate()
    {
        var candidate = Candidate("2.0.0.0");
        var result = await new DriverDiscoveryOrchestrator(
            new DriverDiscoveryEngine(new[] { new FixedSource(candidate) }))
            .RunAsync(Device("1.0.0.0"),
                new OperatingSystemInfo("Windows", "10.0", "26200", "x64", null, null));

        var match = Assert.Single(result.Matches).Candidates[0];
        var decision = Assert.Single(result.Decisions).Decisions[0];
        Assert.Equal(MatchCategory.ExactMatch, match.Category);
        Assert.Equal(CompatibilityStatus.Compatible, match.Compatibility);
        Assert.Equal(VersionRelationship.NewerVersion, decision.VersionRelationship);
        Assert.Equal(DecisionState.RecommendedUpdate, decision.State);
    }

    [Fact]
    public async Task RealInstalledDriverMakesOlderCandidateDowngrade()
    {
        var candidate = Candidate("1.0.0.0");
        var result = await new DriverDiscoveryOrchestrator(
            new DriverDiscoveryEngine(new[] { new FixedSource(candidate) }))
            .RunAsync(Device("2.0.0.0"),
                new OperatingSystemInfo("Windows", "10.0", "26200", "x64", null, null));

        var decision = Assert.Single(result.Decisions).Decisions[0];
        Assert.Equal(VersionRelationship.OlderVersion, decision.VersionRelationship);
        Assert.Equal(DecisionState.Downgrade, decision.State);
        Assert.NotEqual(DecisionState.RecommendedUpdate, decision.State);
    }

    private static DeviceIdentity Identity() =>
        new("device", "AMD GPU", "AMD", "Display",
            new[] { InventoryNormalizer.ParseHardwareId(@"PCI\VEN_1002&DEV_15E7") },
            Array.Empty<NormalizedHardwareId>(), "x64", "10.0", "26200");

    private static NormalizedDevice Device(string version) =>
        new("device", "AMD GPU", "Display", "AMD", Identity().HardwareIds,
            Array.Empty<NormalizedHardwareId>(),
            new DriverInfo("AMD", version, "2024-01-01", "2024-01-01", DriverDateKind.Valid,
                "amdgpu.inf", "installed-package", SignatureState.Signed, WhqlState.Whql,
                "OK", 0, new Dictionary<string, string>()),
            new DeviceClassification("PhysicalHardware", "Candidate", "Test device."),
            "group:device", null, DeviceImportance.High, Array.Empty<string>(),
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());

    private static DriverCandidate Candidate(string version) =>
        new("1.0", "microsoft-update", "AMD", "AMD", "amdgpu.inf", "candidate-package",
            version, "2025-01-01", DriverDateKind.Valid, SignatureState.Signed, WhqlState.Whql,
            "Display", null, "x64", "10.0", "26200", Identity().HardwareIds,
            Array.Empty<NormalizedHardwareId>(), "OfficialMicrosoft")
        { SourceType = "OfficialMicrosoft", SourceIdentifier = "microsoft-update" };

    private sealed class FixedSource(DriverCandidate candidate) : IDriverDiscoverySource
    {
        public string SourceName => "fake";
        public Task<DriverDiscoverySourceResult> DiscoverAsync(DriverDiscoveryRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriverDiscoverySourceResult(SourceName, DiscoverySourceStatus.Found,
                new[] { candidate }, Array.Empty<string>(), TimeSpan.Zero));
    }

    private sealed class BlockingSource : IDriverDiscoverySource
    {
        public string SourceName => "blocking";
        public async Task<DriverDiscoverySourceResult> DiscoverAsync(DriverDiscoveryRequest request, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new(SourceName, DiscoverySourceStatus.Found, Array.Empty<DriverCandidate>(), Array.Empty<string>(), TimeSpan.Zero);
        }
    }
}
