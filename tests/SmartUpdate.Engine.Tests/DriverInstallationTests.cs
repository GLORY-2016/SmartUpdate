using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using SmartUpdate.Cli;
using SmartUpdate.Engine.Acquisition;
using SmartUpdate.Engine.Decision;
using SmartUpdate.Engine.Installation;
using SmartUpdate.Engine.Intelligence;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class DriverInstallationTests
{
    [Theory]
    [InlineData(false, 1, false)]
    [InlineData(true, 0, false)]
    [InlineData(true, -1, false)]
    [InlineData(true, 1, true)]
    public async Task DownloadRejectsMissingApprovalOrIdentityBeforeStartingWorker(
        bool confirmed, int revision, bool missingId)
    {
        var worker = new ProcessWindowsUpdateWorkerClient();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            worker.DownloadAsync(missingId ? Guid.Empty : Guid.NewGuid(), revision, confirmed));
    }

    [Fact]
    public async Task CancelledDriverDownloadDoesNotStartWorker()
    {
        var worker = new ProcessWindowsUpdateWorkerClient();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            worker.DownloadAsync(Guid.NewGuid(), 1, true, new CancellationToken(true)));
    }

    [Fact]
    public async Task PrepareAsyncRejectsUnauthorizedRequestBeforeCallingInstaller()
    {
        var package = CreateValidatedPackage();
        var installer = new RecordingInstaller();
        var engine = CreateEngine(installer, new DeniedInstallationAuthorization());

        var plan = await engine.PrepareAsync(package);

        Assert.Equal(DriverInstallTransactionState.Blocked, plan.State);
        Assert.Equal(0, installer.Calls);
        Assert.Contains(plan.Messages, message => message.Contains("authorized", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PrepareAsyncRejectsMutatedPackageHash()
    {
        var package = CreateValidatedPackage();
        await File.AppendAllTextAsync(package.PackagePath!, "\n; mutated");
        var engine = CreateEngine(new RecordingInstaller(), new AlwaysAuthorized(), new SnapshotDeviceStateProvider(package));

        var plan = await engine.PrepareAsync(package);

        Assert.Equal(DriverInstallTransactionState.Blocked, plan.State);
        Assert.Contains(plan.Messages, message => message.Contains("hash changed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PrepareAsyncRejectsDeviceStateDrift()
    {
        var package = CreateValidatedPackage();
        var provider = new QueueDeviceStateProvider(
            DriverDeviceSnapshot.FromInstalledDriver(
                "different-device",
                package.MatchResult.BestMatch!.Candidate),
            DriverDeviceSnapshot.FromInstalledDriver(package.Device.DeviceInstanceId, package.MatchResult.BestMatch!.Candidate));
        var engine = CreateEngine(new RecordingInstaller(), new AlwaysAuthorized(), provider);

        var plan = await engine.PrepareAsync(package);

        Assert.Equal(DriverInstallTransactionState.Blocked, plan.State);
        Assert.Contains(plan.Messages, message => message.Contains("different device", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task InstallAsyncReportsRebootRequiredWithoutRollback()
    {
        var package = CreateValidatedPackage();
        var installer = new RecordingInstaller(new DriverInstallProcessResult(
            DriverInstallProcessStatus.Completed, 3010, "pnputil output", string.Empty, true,
            new[] { "reboot required" }));
        var provider = new QueueDeviceStateProvider(
            DriverDeviceSnapshot.FromInstalledDriver(package.Device.DeviceInstanceId, package.MatchResult.InstalledDriver.Driver),
            DriverDeviceSnapshot.FromInstalledDriver(package.Device.DeviceInstanceId, package.DecisionEvaluation.BestDecision!.Candidate));
        var verifier = new RecordingVerifier(new DriverInstallVerificationResult(
            true, DriverInstallRebootStatus.Required,
            DriverDeviceSnapshot.FromInstalledDriver(package.Device.DeviceInstanceId, package.DecisionEvaluation.BestDecision.Candidate),
            new[] { "post-install verified" }));
        var engine = CreateEngine(installer, new AlwaysAuthorized(), provider, verifier);

        var result = await engine.InstallAsync(package);

        Assert.Equal(DriverInstallTransactionState.RebootRequired, result.State);
        Assert.Equal(DriverInstallOutcome.RebootRequired, result.Outcome);
        Assert.True(result.Plan?.RollbackBoundaryReached);
        Assert.Equal(1, installer.Calls);
        Assert.NotNull(result.Verification);
    }

    [Fact]
    public async Task InstallAsyncRejectsUnsafeManifestWithoutCallingInstaller()
    {
        var manifestPath = Path.Combine(Path.GetTempPath(), "smartupdate-tests-" + Guid.NewGuid() + ".json");
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(CreateBlockedPackage(), JsonOptions));
        try
        {
            var installer = new RecordingInstaller();
            var cli = new CliApplication(new EmptyCollector(), installer, new AlwaysDeviceStateProvider(), new AlwaysAuthorized());

            var exit = await cli.RunAsync(new[] { "install", "--manifest", manifestPath });

            Assert.Equal(0, exit);
            Assert.Equal(0, installer.Calls);
        }
        finally
        {
            File.Delete(manifestPath);
        }
    }

    [Fact]
    public async Task ScanCommandNeverCallsInstaller()
    {
        var installer = new RecordingInstaller();
        var collector = new EmptyCollector();
        var cli = new CliApplication(collector, installer,
            scanPipeline: new ScanPipeline(collector, driverSources: [], applicationSources: []));

        var exit = await cli.RunAsync(Array.Empty<string>());

        Assert.Equal(0, exit);
        Assert.Equal(0, installer.Calls);
    }

    [Fact]
    public async Task InstallCommandWithoutManifestDoesNotCallInstaller()
    {
        var installer = new RecordingInstaller();
        var cli = new CliApplication(new EmptyCollector(), installer, new AlwaysDeviceStateProvider(), new AlwaysAuthorized());

        var exit = await cli.RunAsync(new[] { "install" });

        Assert.Equal(2, exit);
        Assert.Equal(0, installer.Calls);
    }

    [Fact]
    public async Task WindowsPnPUtilDriverInstallerBuildsSafeArgumentList()
    {
        var launcher = new RecordingProcessLauncher(new SuccessfulProcessHandle("ok", string.Empty, 0));
        var installer = new WindowsPnPUtilDriverInstaller(launcher, new WindowsPnPUtilOptions(TimeSpan.FromSeconds(1)));

        var result = await installer.InstallAsync(@"C:\temp\driver.inf");

        Assert.Equal(DriverInstallProcessStatus.Completed, result.Status);
        Assert.Equal("pnputil.exe", launcher.StartInfo!.FileName);
        Assert.False(launcher.StartInfo.UseShellExecute);
        Assert.True(launcher.StartInfo.CreateNoWindow);
        Assert.Equal(new[] { "/add-driver", @"C:\temp\driver.inf", "/install" }, launcher.StartInfo.ArgumentList.ToArray());
    }

    [Fact]
    public async Task WindowsPnPUtilDriverInstallerHonorsTimeoutAndKillsProcess()
    {
        var handle = new HangingProcessHandle();
        var launcher = new RecordingProcessLauncher(handle);
        var installer = new WindowsPnPUtilDriverInstaller(launcher, new WindowsPnPUtilOptions(TimeSpan.FromMilliseconds(20)));

        var result = await installer.InstallAsync(@"C:\temp\driver.inf");

        Assert.Equal(DriverInstallProcessStatus.TimedOut, result.Status);
        Assert.True(handle.Killed);
    }

    [Fact]
    public async Task OfficialMicrosoftCandidateUsesWuaWorkerAndNeverPnPUtil()
    {
        var package = CreateValidatedPackage();
        package = package with
        {
            Acquisition = package.Acquisition with
            {
                Status = PackageAcquisitionStatus.Blocked,
                Provenance = package.Acquisition.Provenance! with
                {
                    SourceType = "OfficialMicrosoft",
                    SourceIdentifier = "update-123"
                }
            }
        };
        var pnputil = new RecordingInstaller();
        var worker = new RecordingWindowsUpdateInstaller();
        var provider = new QueueDeviceStateProvider(
            DriverDeviceSnapshot.FromInstalledDriver(package.Device.DeviceInstanceId,
                package.MatchResult.InstalledDriver.Driver),
            DriverDeviceSnapshot.FromInstalledDriver(package.Device.DeviceInstanceId,
                package.DecisionEvaluation.BestDecision!.Candidate));
        var engine = CreateEngine(pnputil, new AlwaysAuthorized(), provider,
            new RecordingVerifier(new DriverInstallVerificationResult(
                true, DriverInstallRebootStatus.NotRequired,
                DriverDeviceSnapshot.FromInstalledDriver(package.Device.DeviceInstanceId,
                    package.DecisionEvaluation.BestDecision.Candidate),
                Array.Empty<string>())),
            windowsUpdateInstaller: worker);

        var result = await engine.InstallAsync(package);

        Assert.Equal(DriverInstallOutcome.Succeeded, result.Outcome);
        Assert.Equal(1, worker.Calls);
        Assert.Equal("update-123", worker.LastUpdateId);
        Assert.Equal(0, pnputil.Calls);
    }

    [Fact]
    public async Task BlockedAndUnknownCandidatesNeverInvokeWuaInstaller()
    {
        var worker = new RecordingWindowsUpdateInstaller();
        var blocked = CreateBlockedPackage();
        var engine = CreateEngine(new RecordingInstaller(), new AlwaysAuthorized(),
            new AlwaysDeviceStateProvider(), windowsUpdateInstaller: worker);

        var blockedResult = await engine.InstallAsync(blocked);
        var unknownResult = await engine.InstallAsync(CreateUnknownPackage());

        Assert.Equal(DriverInstallOutcome.Blocked, blockedResult.Outcome);
        Assert.Equal(DriverInstallOutcome.Blocked, unknownResult.Outcome);
        Assert.Equal(0, worker.Calls);
    }

    [Fact]
    public async Task WuaInstallerUsesWorkerRebootRequiredResultWithoutRestarting()
    {
        var installer = new WindowsUpdateDriverInstaller(new FakeWindowsUpdateWorkerClient());

        var result = await installer.InstallAsync("update-456");

        Assert.Equal(DriverInstallProcessStatus.Completed, result.Status);
        Assert.True(result.RebootRequired);
        Assert.Contains("RebootRequired", result.Messages[0], StringComparison.Ordinal);
    }

    private static DriverInstallationEngine CreateEngine(
        IDriverInstaller installer,
        IInstallationAuthorization authorization,
        IDeviceStateProvider? deviceStateProvider = null,
        IPostInstallVerifier? verifier = null,
        IWindowsUpdateDriverInstaller? windowsUpdateInstaller = null) =>
        new(installer, deviceStateProvider ?? new AlwaysDeviceStateProvider(),
            verifier, authorization, new FakeInstallationEnvironment(), windowsUpdateInstaller);

    private static ValidatedDriverPackage CreateValidatedPackage()
    {
        var device = Identity();
        var installed = Candidate("installed", "1.0") with
        {
            PackageDownloadUrl = new Uri("https://drivers.example.test/driver.inf")
        };
        var candidate = Candidate("candidate", "2.0") with
        {
            PackageDownloadUrl = new Uri("https://drivers.example.test/driver.inf")
        };
        var match = new DriverMatch("1.0", candidate.CandidateId, MatchCategory.ExactMatch,
            CompatibilityStatus.Compatible, 80, 0.98,
            new[] { new MatchReason("Test", "Match", 80, "Test evidence.") }, candidate, "Test match");
        var matchResult = new DriverMatchResult("1.0", device, new InstalledDriver(installed),
            new[] { match }, match, null);
        var decision = new DriverUpdateDecisionEngine().Evaluate(matchResult);
        var intelligence = new DriverIntelligenceEngine().Evaluate(decision);
        var path = CreateInfFile(candidate);
        var hash = ComputeHash(path);
        var metadata = new PackageMetadata(Path.GetFileName(path), candidate.Provider, candidate.Version,
            candidate.Architecture, candidate.OsVersion, candidate.OsBuild, candidate.HardwareIds,
            candidate.PackageIdentity, Array.Empty<string>());
        var validation = new PackageValidationResult(PackageValidationStatus.Valid, PackageIdentityKind.Inf,
            PackageSignatureStatus.Signed, hash, new FileInfo(path).Length, path, metadata,
            Array.Empty<string>(), Array.Empty<string>(), match)
        {
            ExpectedSha256 = hash
        };
        var acquisition = new DriverPackageAcquisitionResult(PackageAcquisitionStatus.Downloaded, validation,
            path, new PackageProvenance(candidate.CandidateId, "OEM", null, null, candidate.PackageDownloadUrl!,
                hash, DateTimeOffset.UtcNow), Array.Empty<string>());
        return new ValidatedDriverPackage(acquisition, matchResult, decision, intelligence);
    }

    private static ValidatedDriverPackage CreateBlockedPackage()
    {
        var device = Identity();
        var matchResult = new DriverMatchResult("1.0", device, new InstalledDriver(null), Array.Empty<DriverMatch>(), null, "blocked");
        var decision = new DriverUpdateEvaluation("1.0", matchResult, Array.Empty<DriverUpdateDecision>(), null, "blocked");
        var acquisition = new DriverPackageAcquisitionResult(PackageAcquisitionStatus.Blocked, null, null, null, Array.Empty<string>());
        return new ValidatedDriverPackage(acquisition, matchResult, decision, null);
    }

    private static ValidatedDriverPackage CreateUnknownPackage() =>
        CreateBlockedPackage() with
        {
            Acquisition = CreateBlockedPackage().Acquisition with
            {
                Provenance = new PackageProvenance("unknown", "OfficialMicrosoft", null, null,
                    new Uri("https://windowsupdate.example.test"), null, DateTimeOffset.UtcNow)
            }
        };

    private static string CreateInfFile(DriverCandidate candidate)
    {
        var path = Path.Combine(Path.GetTempPath(), "smartupdate-tests-" + Guid.NewGuid() + ".inf");
        File.WriteAllText(path, $"""
            [Version]
            Provider={candidate.Provider}
            DriverVer=01/01/2025,{candidate.Version}
            CatalogFile={candidate.PackageIdentity ?? "driver.cat"}

            [Manufacturer]
            Test={candidate.HardwareIds[0].Raw}
            """);
        return path;
    }

    private static string ComputeHash(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static DriverCandidate Candidate(string id, string version) =>
        new("1.0", id, "TestProvider", "TestManufacturer", "driver.inf", "driver.cat", version,
            "01/01/2025", DriverDateKind.Valid, SignatureState.Signed, WhqlState.Whql, "Display", null,
            "x64", "10.0", "19045", new[] { InventoryNormalizer.ParseHardwareId(@"PCI\VEN_1002&DEV_15E7") },
            Array.Empty<NormalizedHardwareId>(), "OEM")
        { PackageDownloadUrl = new Uri("https://drivers.example.test/driver.inf") };

    private static DeviceIdentity Identity() =>
        new("PCI\\VEN_1002&DEV_15E7", "GPU", "TestManufacturer", "Display",
            new[] { InventoryNormalizer.ParseHardwareId(@"PCI\VEN_1002&DEV_15E7") },
            Array.Empty<NormalizedHardwareId>(), "x64", "10.0", "19045");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private sealed class EmptyCollector : IInventoryCollector
    {
        public Task<SystemInventory> CollectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new InventoryNormalizer().Normalize(
                new OperatingSystemInfo("Windows", "10.0.19045", "19045", "x64", null, null),
                new HardwareInfo(null, null, null, null, null, null, null),
                Array.Empty<RawDevice>(),
                Array.Empty<RawApplication>(),
                DateTimeOffset.UtcNow));
    }

    private sealed class AlwaysAuthorized : IInstallationAuthorization
    {
        public InstallationAuthorizationResult Authorize(ValidatedDriverPackage package) =>
            new(true, "authorized", DriverInstallTransactionState.Prepared);
    }

    private sealed class FakeInstallationEnvironment : IInstallationEnvironment
    {
        public bool IsWindows => true;
        public bool IsElevated => true;
    }

    private sealed class AlwaysDeviceStateProvider : IDeviceStateProvider
    {
        public Task<DriverDeviceSnapshot> GetCurrentSnapshotAsync(DeviceIdentity device, CancellationToken cancellationToken = default) =>
            Task.FromResult(DriverDeviceSnapshot.FromInstalledDriver(device.DeviceInstanceId, null));
    }

    private sealed class SnapshotDeviceStateProvider : IDeviceStateProvider
    {
        private readonly DriverDeviceSnapshot _snapshot;
        public SnapshotDeviceStateProvider(ValidatedDriverPackage package) =>
            _snapshot = DriverDeviceSnapshot.FromInstalledDriver(package.Device.DeviceInstanceId, package.MatchResult.InstalledDriver.Driver);
        public Task<DriverDeviceSnapshot> GetCurrentSnapshotAsync(DeviceIdentity device, CancellationToken cancellationToken = default) =>
            Task.FromResult(_snapshot);
    }

    private sealed class QueueDeviceStateProvider : IDeviceStateProvider
    {
        private readonly Queue<DriverDeviceSnapshot> _snapshots;
        public QueueDeviceStateProvider(params DriverDeviceSnapshot[] snapshots) =>
            _snapshots = new Queue<DriverDeviceSnapshot>(snapshots);

        public Task<DriverDeviceSnapshot> GetCurrentSnapshotAsync(DeviceIdentity device, CancellationToken cancellationToken = default) =>
            Task.FromResult(_snapshots.Dequeue());
    }

    private sealed class RecordingInstaller : IDriverInstaller
    {
        private readonly DriverInstallProcessResult _result;
        public RecordingInstaller(DriverInstallProcessResult? result = null) =>
            _result = result ?? new DriverInstallProcessResult(
                DriverInstallProcessStatus.Completed, 0, "ok", string.Empty, false, Array.Empty<string>());
        public int Calls { get; private set; }
        public Task<DriverInstallProcessResult> InstallAsync(string packagePath, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(_result);
        }

    }

    private sealed class RecordingWindowsUpdateInstaller : IWindowsUpdateDriverInstaller
    {
        public int Calls { get; private set; }
        public string? LastUpdateId { get; private set; }
        public Task<DriverInstallProcessResult> InstallAsync(string updateId,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            LastUpdateId = updateId;
            return Task.FromResult(new DriverInstallProcessResult(
                DriverInstallProcessStatus.Completed, 0, string.Empty, string.Empty, false,
                new[] { "fake WUA worker completed" }));
        }
    }

    private sealed class FakeWindowsUpdateWorkerClient : IWindowsUpdateWorkerClient
    {
        public Task<WindowsUpdateWorkerInstallResult> InstallAsync(string updateId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new WindowsUpdateWorkerInstallResult(
                true, 2, true, "IInstallationResult.RebootRequired=true"));
    }

    private sealed class RecordingVerifier : IPostInstallVerifier
    {
        private readonly DriverInstallVerificationResult _result;
        public RecordingVerifier(DriverInstallVerificationResult result) => _result = result;
        public Task<DriverInstallVerificationResult> VerifyAsync(
            ValidatedDriverPackage package,
            DriverDeviceSnapshot previousSnapshot,
            DriverDeviceSnapshot postInstallSnapshot,
            DriverInstallProcessResult processResult,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_result);
    }

    private sealed class RecordingProcessLauncher : IProcessLauncher
    {
        private readonly IProcessHandle _handle;
        public RecordingProcessLauncher(IProcessHandle handle) => _handle = handle;
        public ProcessStartInfo? StartInfo { get; private set; }
        public IProcessHandle Start(ProcessStartInfo startInfo)
        {
            StartInfo = startInfo;
            return _handle;
        }
    }

    private sealed class SuccessfulProcessHandle : IProcessHandle
    {
        private readonly MemoryStream _stdout;
        private readonly MemoryStream _stderr;
        public SuccessfulProcessHandle(string stdout, string stderr, int exitCode)
        {
            _stdout = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(stdout));
            _stderr = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(stderr));
            StandardOutput = new StreamReader(_stdout);
            StandardError = new StreamReader(_stderr);
            ExitCode = exitCode;
        }

        public StreamReader StandardOutput { get; }
        public StreamReader StandardError { get; }
        public int ExitCode { get; }
        public bool HasExited => true;
        public Task WaitForExitAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public void KillEntireProcessTree() { }
        public void Dispose()
        {
            StandardOutput.Dispose();
            StandardError.Dispose();
            _stdout.Dispose();
            _stderr.Dispose();
        }
    }

    private sealed class HangingProcessHandle : IProcessHandle
    {
        public bool Killed { get; private set; }
        public StreamReader StandardOutput { get; } = new(new MemoryStream(Array.Empty<byte>()));
        public StreamReader StandardError { get; } = new(new MemoryStream(Array.Empty<byte>()));
        public int ExitCode => 0;
        public bool HasExited => false;
        public async Task WaitForExitAsync(CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        public void KillEntireProcessTree() => Killed = true;
        public void Dispose()
        {
            StandardOutput.Dispose();
            StandardError.Dispose();
        }
    }
}
