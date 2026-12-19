using System.IO.Compression;
using SmartUpdate.Engine.Applications;
using SmartUpdate.Engine.Inventory;
using Xunit;
using ApplicationIdentity = SmartUpdate.Engine.Applications.ApplicationIdentity;

namespace SmartUpdate.Engine.Tests;

public sealed class ApplicationPipelineTests
{
    [Fact]
    public void IdentityNormalizationIsStableAcrossCaseAndWhitespace()
    {
        var first = ApplicationIdentityNormalizer.Normalize(Raw("  Contoso   Tool  ", "  Contoso ",
            "1.0", "winget.contoso.tool"));
        var second = ApplicationIdentityNormalizer.Normalize(Raw("CONTOSO TOOL", "CONTOSO",
            "2.0", "winget.contoso.tool"));

        Assert.Equal(first.LogicalGroup, second.LogicalGroup);
        Assert.Equal("Contoso Tool", first.ProductName);
        Assert.Equal("id:winget.contoso.tool", first.LogicalGroup);
    }

    [Fact]
    public async Task UnavailableWinGetDoesNotFabricateCandidates()
    {
        var result = await new WinGetApplicationDiscoverySource(new UnavailableWinGetProvider())
            .DiscoverAsync(new ApplicationDiscoveryRequest());

        Assert.Equal(ApplicationSourceStatus.SourceUnavailable, result.Status);
        Assert.Empty(result.Candidates);
        Assert.Contains("fabricated", result.Warnings[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SafeVersionComparisonRejectsUntrustedText()
    {
        Assert.Equal(ApplicationVersionRelationship.Newer,
            ApplicationVersionComparer.Compare("1.9.0", "1.10.0"));
        Assert.Equal(ApplicationVersionRelationship.Unknown,
            ApplicationVersionComparer.Compare("1.0-beta", "2.0"));
        Assert.True(ApplicationVersionComparer.TryCompare("1.0", "1.0.1", out var comparison));
        Assert.True(comparison < 0);
    }

    [Fact]
    public void DecisionRequiresNewerHashBoundSupportedCandidate()
    {
        var installed = ApplicationIdentityNormalizer.Normalize(Raw("Contoso Tool", "Contoso", "1.0", null));
        var candidate = new ApplicationCandidate("tool-2", "Contoso Tool", "Contoso", "2.0",
            ApplicationInstallerType.Msi, "x64", null, new Uri("https://updates.example/tool.msi"),
            "Official", new string('a', 64));

        var result = new ApplicationDecisionEngine().Evaluate(
            new ApplicationMatchingEngine().Match(installed, new[] { candidate }));

        Assert.Equal(ApplicationDecisionState.Update, result.BestDecision?.State);
        Assert.True(result.BestDecision!.EligibleForInstall);
    }

    [Fact]
    public void WinGetUpdateIsReportedButNotInstallableWithoutMsiArtifact()
    {
        var installed = ApplicationIdentityNormalizer.Normalize(
            Raw("Contoso Tool", "Contoso", "1.0", "Contoso.Tool"));
        var candidate = new ApplicationCandidate("Contoso.Tool", "Contoso Tool", "Contoso", "2.0",
            ApplicationInstallerType.Unknown, "unknown", "Contoso.Tool", null, "WinGet", null);

        var result = new ApplicationDecisionEngine().Evaluate(
            new ApplicationMatchingEngine().Match(installed, new[] { candidate }));

        Assert.Equal(ApplicationDecisionState.Update, result.BestDecision?.State);
        Assert.False(result.BestDecision!.EligibleForInstall);
    }

    [Fact]
    public void WinGetUpgradeMatchesRegistryApplicationByExactNameWhenPackageIdIsUnknown()
    {
        var installed = ApplicationIdentityNormalizer.Normalize(
            Raw("Contoso Tool", "Contoso", "1.0", null));
        var candidate = new ApplicationCandidate("Contoso.Tool", "Contoso Tool", "Contoso", "2.0",
            ApplicationInstallerType.Unknown, "unknown", "Contoso.Tool", null, "WinGet", null);

        var result = new ApplicationDecisionEngine().Evaluate(
            new ApplicationMatchingEngine().Match(installed, new[] { candidate }));

        Assert.Equal(ApplicationDecisionState.Update, result.BestDecision?.State);
        Assert.Equal("2.0", result.BestDecision?.Candidate.Version);
        Assert.False(result.BestDecision!.EligibleForInstall);
    }

    [Fact]
    public void WinGetUpgradeMatchesNameWithInstalledVersionAndArchitectureSuffix()
    {
        var installed = ApplicationIdentityNormalizer.Normalize(
            Raw("7-Zip 26.02 (x64 edition)", "Igor Pavlov", "26.02.00.0", null));
        var candidate = new ApplicationCandidate("7zip.7zip", "7-Zip", "Igor Pavlov", "26.04",
            ApplicationInstallerType.Unknown, "unknown", "7zip.7zip", null, "WinGet", null);

        var result = new ApplicationDecisionEngine().Evaluate(
            new ApplicationMatchingEngine().Match(installed, new[] { candidate }));

        Assert.Equal(ApplicationDecisionState.Update, result.BestDecision?.State);
        Assert.Equal("26.04", result.BestDecision?.Candidate.Version);
        Assert.False(result.BestDecision!.EligibleForInstall);
        Assert.Contains("Review only", result.BestDecision.Explanation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExecutableValidationFailsClosed()
    {
        var directory = CreateArtifactDirectory();
        try
        {
            var path = Path.Combine(directory, "tool.exe");
            File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
            var candidate = new ApplicationCandidate("tool", "Tool", "Vendor", "2.0",
                ApplicationInstallerType.Exe, "x64", null, null, "source", null);
            var result = ApplicationPackageValidator.Validate(path, candidate);
            Assert.False(result.IsValid);
            Assert.Equal(ApplicationValidationStatus.Unsupported, result.Status);
            Assert.Contains(result.Errors, error => error.Contains("unsupported", StringComparison.OrdinalIgnoreCase));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void ArchiveTraversalIsRejected()
        {
            var directory = CreateArtifactDirectory();
            try
            {
                var path = Path.Combine(directory, "tool.zip");
                using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
                {
                    var entry = archive.CreateEntry("../outside.txt");
                    using var writer = new StreamWriter(entry.Open());
                    writer.Write("unsafe");
                }
                var candidate = new ApplicationCandidate("tool", "Tool", "Vendor", "2.0",
                    ApplicationInstallerType.Archive, "x64", null, null, "source", null);
                Assert.Equal(ApplicationValidationStatus.Unsupported,
                    ApplicationPackageValidator.Validate(path, candidate).Status);
            }
            finally { Directory.Delete(directory, true); }
        }

    [Fact]
    public async Task AcquisitionRejectsUntrustedHostAndCleansHashFailures()
    {
        var directory = CreateArtifactDirectory();
        try
        {
            var candidate = new ApplicationCandidate("tool", "Tool", "Vendor", "2.0",
                ApplicationInstallerType.Msi, "x64", null, new Uri("https://evil.example/tool.msi"),
                "source", new string('a', 64));
            var engine = new ApplicationPackageAcquisitionEngine(new InMemoryDownloadTransport(new byte[] { 1 }),
                ApplicationPackageAcquisitionOptions.ForDirectory(directory), new[] { "trusted.example" });
            var untrusted = await engine.AcquireAsync(candidate);
            Assert.Equal(ApplicationPackageStatus.InvalidUrl, untrusted.Status);

            var trusted = candidate with { DownloadUri = new Uri("https://trusted.example/tool.msi") };
            var mismatch = await engine.AcquireAsync(trusted);
            Assert.Equal(ApplicationPackageStatus.HashMismatch, mismatch.Status);
            Assert.Null(mismatch.PackagePath);
            Assert.Empty(Directory.GetFiles(directory));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task InstallationRequiresConfirmationAndDoesNotInvokeInstaller()
    {
        var installer = new RecordingInstaller();
        var engine = new ApplicationInstallationEngine(installer, new FakeApplicationInventory(),
            new ExplicitApplicationInstallationAuthorization(),
            new FakeEnvironment(true, true));
        var directory = CreateArtifactDirectory();
        try
        {
            var path = Path.Combine(directory, "tool.msi");
            File.WriteAllBytes(path, Array.Empty<byte>());
            var manifest = new ApplicationInstallManifest("tool", "Tool", "Vendor", "2.0",
                ApplicationInstallerType.Msi, "x64", path, new string('0', 64), "test");
            var result = await engine.InstallAsync(manifest, explicitlyConfirmed: false);
            Assert.Equal(ApplicationInstallOutcome.Blocked, result.Outcome);
            Assert.Equal(0, installer.Calls);
        }
        finally { Directory.Delete(directory, true); }
    }

    private static RawApplication Raw(string name, string publisher, string version, string? packageId) =>
        new(name, publisher, version, null, null, "64-bit", "x64", "MSI", packageId,
            "test", name, name);

    private static string CreateArtifactDirectory()
    {
        var directory = Path.Combine(Environment.CurrentDirectory, "application-test-artifacts-" +
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private sealed class InMemoryDownloadTransport : IApplicationDownloadTransport
    {
        private readonly byte[] _bytes;
        public InMemoryDownloadTransport(byte[] bytes) => _bytes = bytes;
        public Task<ApplicationDownloadResponse> DownloadAsync(Uri uri,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ApplicationDownloadResponse(new MemoryStream(_bytes), _bytes.Length));
    }

    private sealed class RecordingInstaller : IApplicationInstaller
    {
        public int Calls { get; private set; }
        public Task<ApplicationInstallerResult> InstallMsiAsync(string packagePath, TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new ApplicationInstallerResult(ApplicationInstallerStatus.Completed,
                0, false, Array.Empty<string>()));
        }
    }

    private sealed class FakeApplicationInventory : IApplicationInventory
    {
        public Task<NormalizedApplication?> FindAsync(ApplicationIdentity identity,
            CancellationToken cancellationToken = default) => Task.FromResult<NormalizedApplication?>(null);
    }

    private sealed record FakeEnvironment(bool IsWindows, bool IsElevated) :
        IApplicationInstallationEnvironment;
}
