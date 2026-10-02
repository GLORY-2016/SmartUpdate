using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class DriverMatchingTests
{
    [Fact]
    public void ExactHardwareIdBeatsNewerWeakCandidate()
    {
        var device = Identity(@"PCI\VEN_1002&DEV_15E7&SUBSYS_50D517AA&REV_C5", "AMD", "Display");
        var exact = Candidate("exact", device.HardwareIds[0], "1.0");
        var weak = Candidate("weak", InventoryNormalizer.ParseHardwareId(@"PCI\VEN_1002&DEV_9999"), "99.0");

        var exactMatch = DriverMatchingEngine.Evaluate(device, exact);
        var weakMatch = DriverMatchingEngine.Evaluate(device, weak);

        Assert.Equal(MatchCategory.ExactMatch, exactMatch.Category);
        Assert.NotEqual(MatchCategory.ExactMatch, weakMatch.Category);
        Assert.True(exactMatch.Score > weakMatch.Score);
    }

    [Fact]
    public void RevisionMismatchRemainsStrongWithoutClaimingExact()
    {
        var device = Identity(@"PCI\VEN_1002&DEV_15E7&SUBSYS_50D517AA&REV_C5", "AMD", "Display");
        var candidate = Candidate("candidate", InventoryNormalizer.ParseHardwareId(
            @"PCI\VEN_1002&DEV_15E7&SUBSYS_50D517AA&REV_C6"), "1.0");

        var result = DriverMatchingEngine.Evaluate(device, candidate);

        Assert.Equal(MatchCategory.StrongMatch, result.Category);
        Assert.Contains(result.Reasons, reason => reason.Rule == "HardwareIdWithoutRevision");
    }

    [Fact]
    public void SubsystemAndDeviceMismatchesDoNotMatch()
    {
        var device = Identity(@"PCI\VEN_1002&DEV_15E7&SUBSYS_50D517AA", "AMD", "Display");
        Assert.Equal(MatchCategory.CompatibleMatch,
            DriverMatchingEngine.Evaluate(device, Candidate("subsystem", InventoryNormalizer.ParseHardwareId(
                @"PCI\VEN_1002&DEV_15E7&SUBSYS_11111111"), "1.0")).Category);
        Assert.Equal(MatchCategory.Incompatible,
            DriverMatchingEngine.Evaluate(device, Candidate("device", InventoryNormalizer.ParseHardwareId(
                @"PCI\VEN_1002&DEV_9999"), "1.0")).Category);
        Assert.Equal(MatchCategory.Incompatible,
            DriverMatchingEngine.Evaluate(device, Candidate("vendor", InventoryNormalizer.ParseHardwareId(
                @"PCI\VEN_8086&DEV_15E7"), "1.0")).Category);
    }

    [Fact]
    public void CompatibleIdIsWeakerThanExactHardwareId()
    {
        var device = Identity(@"PCI\VEN_1002&DEV_15E7&SUBSYS_50D517AA", "AMD", "Display")
            with { CompatibleIds = new[] { InventoryNormalizer.ParseHardwareId(@"PCI\VEN_1002&DEV_9999") } };
        var compatible = Candidate("compatible", device.CompatibleIds[0], "1.0");

        var result = DriverMatchingEngine.Evaluate(device, compatible);

        Assert.Equal(MatchCategory.CompatibleMatch, result.Category);
        Assert.Contains(result.Reasons, reason => reason.Rule == "CompatibleId");
    }

    [Fact]
    public void ArchitectureAndOsMismatchAreIncompatible()
    {
        var device = Identity(@"PCI\VEN_1002&DEV_15E7", "AMD", "Display");
        var candidate = Candidate("bad-platform", device.HardwareIds[0], "1.0")
            with { Architecture = "ARM64", OsVersion = "10.0.19045", OsBuild = "19045" };

        var result = DriverMatchingEngine.Evaluate(device, candidate);

        Assert.Equal(CompatibilityStatus.Incompatible, result.Compatibility);
        Assert.Contains(result.Reasons, reason => reason.Rule == "Architecture");
        Assert.Contains(result.Reasons, reason => reason.Rule == "OperatingSystem");
    }

    [Fact]
    public void SignedCandidateGetsExplicitSafetyReason()
    {
        var device = Identity(@"USB\VID_0BDA&PID_8153", "Realtek", "Net");
        var candidate = Candidate("signed", device.HardwareIds[0], "1.0")
            with { Signature = SignatureState.Signed, Whql = WhqlState.Whql };

        var result = DriverMatchingEngine.Evaluate(device, candidate);

        Assert.Contains(result.Reasons, reason => reason.Rule == "Signed");
        Assert.Contains(result.Reasons, reason => reason.Rule == "Whql");
    }

    [Fact]
    public void VersionParsingIsNumericAndLegacyDateIsNotUsed()
    {
        Assert.True(DriverMatchingEngine.TryParseVersion("31.0.21924.4004", out var version));
        Assert.Equal(31, version.Major);
        Assert.Equal(21924, version.Build);
        var date = InventoryNormalizer.NormalizeDriverDate("2006-06-21");
        Assert.Equal(DriverDateKind.LegacyDefault, date.Kind);
    }

    [Fact]
    public void EngineLeavesBestMatchNullWhenNoReliableCandidateExists()
    {
        var device = new NormalizedDevice("BT", "Bluetooth device", "Bluetooth", "Generic",
            Array.Empty<NormalizedHardwareId>(), Array.Empty<NormalizedHardwareId>(),
            new DriverInfo(null, null, null, null, DriverDateKind.Missing, null, null,
                SignatureState.Unknown, WhqlState.Unknown, "OK", null, new Dictionary<string, string>()),
            new DeviceClassification("PhysicalHardware", "Candidate", null), "BT", null,
            DeviceImportance.Normal, Array.Empty<string>(), Array.Empty<string>(),
            Array.Empty<string>(), Array.Empty<string>());
        var result = new DriverMatchingEngine(new FixedSource(Array.Empty<DriverCandidate>()))
            .MatchDevice(device, new OperatingSystemInfo("Windows", "10.0.26200", "26200", "x64", null, null));

        Assert.Null(result.BestMatch);
        Assert.Equal("No sufficiently reliable driver match", result.Reason);
    }

    private static DeviceIdentity Identity(string raw, string manufacturer, string pnpClass) =>
        new("DEVICE", "Test device", manufacturer, pnpClass,
            new[] { InventoryNormalizer.ParseHardwareId(raw) }, Array.Empty<NormalizedHardwareId>(),
            "x64", "10.0.26200", "26200");

    private static DriverCandidate Candidate(string id, NormalizedHardwareId idValue, string version) =>
        new("1.0", id, "TestProvider", "AMD", "test.inf", null, version, "2025-01-01",
            DriverDateKind.Valid, SignatureState.Unknown, WhqlState.Unknown, "Display", null,
            "x64", "10.0", "26200", new[] { idValue }, Array.Empty<NormalizedHardwareId>(), "Test");

    private sealed class FixedSource(IReadOnlyList<DriverCandidate> candidates) : IDriverCandidateSource
    {
        public IReadOnlyList<DriverCandidate> GetCandidates(DeviceIdentity device) => candidates;
    }
}
