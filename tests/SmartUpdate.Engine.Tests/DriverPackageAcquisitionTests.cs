using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using SmartUpdate.Engine.Acquisition;
using SmartUpdate.Engine.Decision;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class DriverPackageAcquisitionTests
{
    [Theory]
    [InlineData("http://drivers.example.test/driver.inf")]
    [InlineData("https://untrusted.example.test/driver.inf")]
    [InlineData("https://drivers.example.test/driver.inf#fragment")]
    public void TrustedSourcePolicyRejectsUnsafeUrls(string value)
    {
        Assert.False(TrustedSourceValidator.TryValidate(new Uri(value),
            new TrustedSourcePolicy(new[] { TrustedSource.Exact("OEM", "drivers.example.test") }),
            out _, out _));
    }

    [Fact]
    public async Task IneligibleDecisionNeverCallsTransport()
    {
        var transport = new CountingTransport();
        var engine = new DriverPackageAcquisitionEngine(transport,
            new TrustedSourcePolicy(new[] { TrustedSource.Exact("OEM", "drivers.example.test") }));
        var result = await engine.AcquireAsync(Decision(eligible: false), Device());
        Assert.Equal(PackageAcquisitionStatus.Blocked, result.Status);
        Assert.Equal(0, transport.Calls);
    }

    [Fact]
    public async Task ValidInfIsHashedAndHardwareValidatedWithoutInternet()
    {
        var bytes = Encoding.UTF8.GetBytes("""
            [Version]
            Provider=TestProvider
            DriverVer=01/01/2025,1.0
            [Manufacturer]
            Test=PCI\VEN_1002&DEV_15E7
            """);
        var url = new Uri("https://drivers.example.test/driver.inf");
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var staging = Path.Combine(Path.GetTempPath(), "smartupdate-tests", Guid.NewGuid().ToString("N"));
        var engine = new DriverPackageAcquisitionEngine(
            new InMemoryPackageDownloadTransport(new[] { new KeyValuePair<Uri, byte[]>(url, bytes) }),
            new TrustedSourcePolicy(new[] { TrustedSource.Exact("OEM", "drivers.example.test") }),
            new DriverPackageValidator(new AlwaysValidSignatureVerifier()),
            options: new PackageAcquisitionOptions(staging, RequirePackageSignature: true));
        var result = await engine.AcquireAsync(Decision(), Device(), hash);
        try
        {
            Assert.Equal(PackageAcquisitionStatus.Downloaded, result.Status);
            Assert.True(result.Validation?.IsValid);
            Assert.Equal(PackageIdentityKind.Inf, result.Validation?.Identity);
            Assert.Equal(hash, result.Validation?.Sha256);
            Assert.Equal("candidate", result.Provenance?.CandidateId);
            Assert.Equal(MatchCategory.ExactMatch, result.Validation?.HardwareMatch?.Category);
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
    }

    [Fact]
    public async Task WrongHashAndOversizeDoNotLeaveStagingFiles()
    {
        var url = new Uri("https://drivers.example.test/driver.inf");
        var root = Path.Combine(Path.GetTempPath(), "smartupdate-tests", Guid.NewGuid().ToString("N"));
        var engine = new DriverPackageAcquisitionEngine(
            new InMemoryPackageDownloadTransport(new[] { new KeyValuePair<Uri, byte[]>(url, new byte[32]) }),
            new TrustedSourcePolicy(new[] { TrustedSource.Exact("OEM", "drivers.example.test") }),
            new DriverPackageValidator(new AlwaysValidSignatureVerifier()),
            options: new PackageAcquisitionOptions(root, MaximumPackageSizeBytes: 8,
                RequirePackageSignature: false));
        var result = await engine.AcquireAsync(Decision(), Device(), new string('a', 64));
        Assert.Equal(PackageAcquisitionStatus.SizeLimitExceeded, result.Status);
        Assert.Empty(Directory.Exists(root) ? Directory.GetDirectories(root) : Array.Empty<string>());
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    [Fact]
    public async Task ArchiveTraversalIsRejected()
    {
        var path = Path.Combine(Path.GetTempPath(), "smartupdate-tests-" + Guid.NewGuid() + ".zip");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("../escape.inf");
            await using var writer = new StreamWriter(entry.Open());
            await writer.WriteAsync("not safe");
        }
        try
        {
            var result = await new DriverPackageValidator(new AlwaysValidSignatureVerifier()).ValidateAsync(path,
                new PackageValidationOptions(RequirePackageSignature: false));
            Assert.Equal(PackageValidationStatus.Invalid, result.Status);
            Assert.Contains(result.Errors, error => error.Contains("unsafe", StringComparison.OrdinalIgnoreCase));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task UnknownSignatureIsNotReportedAsUnsignedAndFailsClosed()
    {
        var path = Path.Combine(Path.GetTempPath(), "smartupdate-tests-" + Guid.NewGuid() + ".inf");
        await File.WriteAllTextAsync(path, "[Version]\nProvider=Test\nDriverVer=1.0");
        try
        {
            var result = await new DriverPackageValidator(new UnknownPackageSignatureVerifier())
                .ValidateAsync(path, new PackageValidationOptions());
            Assert.Equal(PackageValidationStatus.Invalid, result.Status);
            Assert.Equal(PackageSignatureStatus.Unknown, result.Signature);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task DetailedVerifierRetainsSignerProvenance()
    {
        var path = Path.Combine(Path.GetTempPath(), "smartupdate-tests-" + Guid.NewGuid() + ".inf");
        await File.WriteAllTextAsync(path, "[Version]\nProvider=Test\nDriverVer=1.0");
        try
        {
            var result = await new DriverPackageValidator(new FakeDetailedVerifier())
                .ValidateAsync(path, new PackageValidationOptions());
            Assert.True(result.IsValid);
            Assert.Equal(PackageSignatureStatus.Signed, result.Signature);
            Assert.Equal("CN=Test signer", result.SignerSubject);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task MicrosoftSignedInfIntegrationIsOptIn()
    {
        if (!OperatingSystem.IsWindows() ||
            !string.Equals(Environment.GetEnvironmentVariable("SMARTUPDATE_E2E"), "1",
                StringComparison.Ordinal))
            return;

        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "INF", "usb.inf");
        if (!File.Exists(path))
            return;
        var verification = await new WinVerifyTrustPackageSignatureVerifier()
            .VerifyDetailedAsync(path, PackageIdentityKind.Inf);
        Assert.Equal(PackageSignatureStatus.Signed, verification.Status);
        Assert.Contains("Microsoft", verification.SignerSubject, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TimeoutCancelsTransportAndCleansStaging()
    {
        var root = Path.Combine(Path.GetTempPath(), "smartupdate-tests", Guid.NewGuid().ToString("N"));
        var engine = new DriverPackageAcquisitionEngine(new BlockingTransport(),
            new TrustedSourcePolicy(new[] { TrustedSource.Exact("OEM", "drivers.example.test") }),
            options: new PackageAcquisitionOptions(root, Timeout: TimeSpan.FromMilliseconds(20),
                RequirePackageSignature: false));
        var result = await engine.AcquireAsync(Decision(), Device());
        Assert.Equal(PackageAcquisitionStatus.TimedOut, result.Status);
        Assert.False(Directory.Exists(root) && Directory.GetDirectories(root).Length > 0);
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    private static DeviceIdentity Device()
    {
        var id = InventoryNormalizer.ParseHardwareId(@"PCI\VEN_1002&DEV_15E7");
        return new DeviceIdentity("device", "GPU", "AMD", "Display", new[] { id }, Array.Empty<NormalizedHardwareId>(),
            "x64", "10.0", "19045");
    }

    private static DriverUpdateDecision Decision(bool eligible = true)
    {
        var id = Device().HardwareIds[0];
        var candidate = new DriverCandidate("1.0", "candidate", "TestProvider", "AMD", "driver.inf", null, "1.0",
            "2025-01-01", DriverDateKind.Valid, SignatureState.Signed, WhqlState.Whql, "Display", null,
            "x64", "10.0", "19045", new[] { id }, Array.Empty<NormalizedHardwareId>(), "OEM")
        { PackageDownloadUrl = new Uri("https://drivers.example.test/driver.inf") };
        return new DriverUpdateDecision("1.0", "candidate", MatchCategory.ExactMatch,
            CompatibilityStatus.Compatible, VersionRelationship.NewerVersion,
            eligible ? DecisionState.UpdateAvailable : DecisionState.Unknown, UpdateRisk.Low,
            .98, .98, eligible, candidate, Array.Empty<DriverUpdateReason>(), "test");
    }

    private sealed class AlwaysValidSignatureVerifier : IPackageSignatureVerifier
    {
        public Task<PackageSignatureStatus> VerifyAsync(string packagePath, PackageIdentityKind identity,
            CancellationToken cancellationToken = default) => Task.FromResult(            PackageSignatureStatus.Signed);
    }

    private sealed class FakeDetailedVerifier : IPackageSignatureVerifier, IDetailedPackageSignatureVerifier
    {
        public Task<PackageSignatureStatus> VerifyAsync(string packagePath, PackageIdentityKind identity,
            CancellationToken cancellationToken = default) => Task.FromResult(PackageSignatureStatus.Unknown);

        public Task<PackageSignatureVerification> VerifyDetailedAsync(string packagePath,
            PackageIdentityKind identity, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PackageSignatureVerification(PackageSignatureStatus.Signed, "CN=Test signer"));
    }

    private sealed class CountingTransport : IPackageDownloadTransport
    {
        public int Calls { get; private set; }
        public Task<PackageDownloadResponse> DownloadAsync(Uri uri, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new PackageDownloadResponse(new MemoryStream(Array.Empty<byte>())));
        }
    }

    private sealed class BlockingTransport : IPackageDownloadTransport
    {
        public async Task<PackageDownloadResponse> DownloadAsync(Uri uri, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new OperationCanceledException(cancellationToken);
        }
    }
}
