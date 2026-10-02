using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class WindowsUpdateDiscoveryTests
{
    [Fact]
    public async Task ProviderResultIsMappedWithoutBypassingMatching()
    {
        var candidate = new DriverCandidate("1.0", "wu:test", "Microsoft", "Test",
            "test.inf", null, "1.0", null, DriverDateKind.Missing, SignatureState.Unknown,
            WhqlState.Unknown, "Display", null, "x64", "10.0", "26200",
            Array.Empty<NormalizedHardwareId>(), Array.Empty<NormalizedHardwareId>(),
            "OfficialMicrosoft");
        var source = new WindowsUpdateDriverDiscoverySource(new FakeProvider(candidate));
        var result = await source.DiscoverAsync(new DriverDiscoveryRequest(
            Identity(), Identity().HardwareIds, Array.Empty<NormalizedHardwareId>(),
            "1002", "15E7", null, null, "Display", "AMD", "x64", "10.0", "26200"));

        Assert.Equal(DiscoverySourceStatus.Found, result.Status);
        Assert.Equal("OfficialMicrosoft", result.Candidates[0].Source);
        Assert.Empty(result.Candidates[0].HardwareIds);
    }

    [Fact]
    public async Task ProviderUnavailableRemainsUnavailable()
    {
        var source = new WindowsUpdateDriverDiscoverySource(new FakeProvider(
            DiscoverySourceStatus.SourceUnavailable));
        var result = await source.DiscoverAsync(new DriverDiscoveryRequest(
            Identity(), Identity().HardwareIds, Array.Empty<NormalizedHardwareId>(),
            "1002", "15E7", null, null, "Display", "AMD", "x64", "10.0", "26200"));

        Assert.Equal(DiscoverySourceStatus.SourceUnavailable, result.Status);
        Assert.Empty(result.Candidates);
    }

    [Fact]
    public void HardwareIdCandidateBecomesCompatibleAndMissingIdStaysUnknown()
    {
        var device = Identity();
        var matching = new DriverCandidate("1.0", "wu:match", "AMD", "AMD",
            null, null, "2.0", null, DriverDateKind.Missing, SignatureState.Unknown,
            WhqlState.Unknown, "Display", null, "x64", "10.0", "26200",
            device.HardwareIds, Array.Empty<NormalizedHardwareId>(), "OfficialMicrosoft");
        var missing = matching with
        {
            CandidateId = "wu:missing",
            HardwareIds = Array.Empty<NormalizedHardwareId>()
        };

        var directCompatible = DriverMatchingEngine.Evaluate(device, matching);
        var directUnknown = DriverMatchingEngine.Evaluate(device, missing);

        Assert.Equal(CompatibilityStatus.Compatible, directCompatible.Compatibility);
        Assert.Equal(MatchCategory.ExactMatch, directCompatible.Category);
        Assert.Equal(CompatibilityStatus.Unknown, directUnknown.Compatibility);
        Assert.Equal(MatchCategory.Unknown, directUnknown.Category);
    }

    private static DeviceIdentity Identity() =>
        new("device", "GPU", "AMD", "Display",
            new[] { InventoryNormalizer.ParseHardwareId(@"PCI\VEN_1002&DEV_15E7") },
            Array.Empty<NormalizedHardwareId>(), "x64", "10.0", "26200");

    private sealed class FakeProvider : IMicrosoftDriverDiscoveryProvider
    {
        private readonly MicrosoftProviderResult _result;
        public FakeProvider(DriverCandidate candidate) =>
            _result = new(DiscoverySourceStatus.Found, new[] { candidate }, Array.Empty<string>(), TimeSpan.Zero);
        public FakeProvider(DiscoverySourceStatus status) =>
            _result = new(status, Array.Empty<DriverCandidate>(), new[] { "Unavailable" }, TimeSpan.Zero);
        public Task<MicrosoftProviderResult> SearchAsync(
            DriverDiscoveryRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(_result);
    }

    private static NormalizedDevice Device(string version) =>
        new("device", "GPU", "Display", "AMD", Identity().HardwareIds,
            Array.Empty<NormalizedHardwareId>(),
            new DriverInfo("AMD", version, null, null, DriverDateKind.Missing, null, null,
                SignatureState.Unknown, WhqlState.Unknown, "OK", 0,
                new Dictionary<string, string>()),
            new DeviceClassification("PhysicalHardware", "Candidate", null),
            "group:device", null, DeviceImportance.High, Array.Empty<string>(),
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());

    private static OperatingSystemInfo OperatingSystem() =>
        new("Windows", "10.0", "26200", "x64", null, null);
}
