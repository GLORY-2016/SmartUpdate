using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class DriverDiscoveryTests
{
    [Fact]
    public async Task BuildsIdentityRequestFromHardwareAndCompatibleIds()
    {
        var source = new RecordingSource("test");
        var engine = new DriverDiscoveryEngine(new[] { source });
        await engine.DiscoverAsync(Identity());

        Assert.NotNull(source.Request);
        Assert.Equal("1002", source.Request!.VendorId);
        Assert.Equal("15E7", source.Request.DeviceId);
        Assert.Equal("Display", source.Request.PnpClass);
    }

    [Fact]
    public async Task ReportsFoundAndNormalizesDuplicatePackages()
    {
        var candidate = Candidate("package-1", "1.0");
        var engine = new DriverDiscoveryEngine(new IDriverDiscoverySource[]
        {
            new FixedSource("one", DiscoverySourceStatus.Found, candidate),
            new FixedSource("two", DiscoverySourceStatus.Found, candidate with { Source = "Other" })
        });

        var result = await engine.DiscoverAsync(Identity());

        Assert.Equal(DiscoveryStatus.Found, result.Status);
        Assert.Single(result.Candidates);
        Assert.Equal(2, result.SourceResults.Count);
    }

    [Fact]
    public async Task DistinguishesUnavailableFromNotFound()
    {
        var result = await new DriverDiscoveryEngine(new[]
        {
            new FixedSource("official", DiscoverySourceStatus.SourceUnavailable)
        }).DiscoverAsync(Identity());

        Assert.Equal(DiscoveryStatus.SourceUnavailable, result.Status);
        Assert.Empty(result.Candidates);
        Assert.Contains(result.SourceResults[0].Warnings, warning => warning.Contains("source", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CachesIdenticalRequests()
    {
        var source = new RecordingSource("cached");
        var engine = new DriverDiscoveryEngine(new[] { source });

        await engine.DiscoverAsync(Identity());
        await engine.DiscoverAsync(Identity());

        Assert.Equal(1, source.Calls);
    }

    [Fact]
    public async Task InvalidRequestDoesNotQuerySources()
    {
        var source = new RecordingSource("test");
        var device = new DeviceIdentity("empty", "Unknown", null, null,
            Array.Empty<NormalizedHardwareId>(), Array.Empty<NormalizedHardwareId>(),
            "x64", "10.0", "26200");

        var result = await new DriverDiscoveryEngine(new[] { source }).DiscoverAsync(device);

        Assert.Equal(DiscoveryStatus.InvalidRequest, result.Status);
        Assert.Equal(0, source.Calls);
    }

    [Fact]
    public async Task OfficialSourcesFailClosedWithoutFabricatingCandidates()
    {
        var result = await new DriverDiscoveryEngine(new IDriverDiscoverySource[]
        {
            new MicrosoftUpdateCatalogDiscoverySource(),
            new LenovoDriverDiscoverySource()
        }).DiscoverAsync(Identity());

        Assert.Equal(DiscoveryStatus.SourceUnavailable, result.Status);
        Assert.Empty(result.Candidates);
        Assert.All(result.SourceResults, source => Assert.Equal(DiscoverySourceStatus.SourceUnavailable, source.Status));
    }

    [Fact]
    public async Task CancellationIsPropagated()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            new DriverDiscoveryEngine(new[] { new RecordingSource("test") })
                .DiscoverAsync(Identity(), cancellation.Token));
    }

    private static DeviceIdentity Identity() =>
        new("device", "AMD GPU", "AMD", "Display",
            new[] { InventoryNormalizer.ParseHardwareId(@"PCI\VEN_1002&DEV_15E7&SUBSYS_50D517AA&REV_C5") },
            Array.Empty<NormalizedHardwareId>(), "x64", "10.0.26200", "26200");

    private static DriverCandidate Candidate(string package, string version) =>
        new("1.0", package, "AMD", "AMD", "amdgpu.inf", package, version, "2025-01-01",
            DriverDateKind.Valid, SignatureState.Signed, WhqlState.Whql, "Display", null, "x64",
            "10.0", "26200", Identity().HardwareIds, Array.Empty<NormalizedHardwareId>(), "OfficialOEM")
        { SourceType = "OfficialOEM", SourceIdentifier = package, SourceUrl = new Uri("https://example.com/catalog") };

    private sealed class FixedSource(
        string name, DiscoverySourceStatus status, params DriverCandidate[] candidates) : IDriverDiscoverySource
    {
        public string SourceName => name;
        public Task<DriverDiscoverySourceResult> DiscoverAsync(DriverDiscoveryRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriverDiscoverySourceResult(name, status, candidates,
                status == DiscoverySourceStatus.SourceUnavailable ? new[] { "Source unavailable." } : Array.Empty<string>(),
                TimeSpan.Zero));
    }

    private sealed class RecordingSource(string name) : IDriverDiscoverySource
    {
        public string SourceName => name;
        public int Calls { get; private set; }
        public DriverDiscoveryRequest? Request { get; private set; }
        public Task<DriverDiscoverySourceResult> DiscoverAsync(DriverDiscoveryRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            Request = request;
            return Task.FromResult(new DriverDiscoverySourceResult(name, DiscoverySourceStatus.NotFound,
                Array.Empty<DriverCandidate>(), Array.Empty<string>(), TimeSpan.Zero));
        }
    }
}
