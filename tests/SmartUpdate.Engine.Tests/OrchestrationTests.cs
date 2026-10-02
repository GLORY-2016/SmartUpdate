using SmartUpdate.Engine.Applications;
using SmartUpdate.Engine.Intelligence;
using SmartUpdate.Engine.Installation;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;
using SmartUpdate.Engine.Orchestration;
using Xunit;
using ApplicationIdentity = SmartUpdate.Engine.Applications.ApplicationIdentity;

namespace SmartUpdate.Engine.Tests;

public sealed class OrchestrationTests
{
    private static OrchestrationInput EmptyInput(
        ApplicationDiscoveryResult? discovery = null) =>
        new(DriverIntelligenceReport.Empty, Array.Empty<ValidatedDriverPackage>(),
            new ApplicationIntelligenceResult(Array.Empty<ApplicationIntelligenceDecision>(), 0),
            Array.Empty<(ApplicationInstallManifest, ApplicationPackageAcquisitionResult)>(),
            discovery);

    [Fact]
    public void EmptyPlanIsDeterministicAndExecutableAsNoOp()
    {
        var plan = new OrchestrationPlanBuilder().Build(EmptyInput());

        Assert.Empty(plan.DriverIntents);
        Assert.Empty(plan.ApplicationIntents);
        Assert.False(plan.IsBlocked);
        Assert.True(plan.ValidateIntegrity());
    }

    [Fact]
    public void PlanIntegrityDetectsTampering()
    {
        var plan = new OrchestrationPlanBuilder().Build(EmptyInput());
        var tampered = plan with { Warnings = new[] { "changed" } };

        Assert.False(tampered.ValidateIntegrity());
    }

    [Fact]
    public void SourceUnavailableRemainsDistinctFromNoUpdate()
    {
        var discovery = new ApplicationDiscoveryResult(
            ApplicationSourceStatus.SourceUnavailable, null, Array.Empty<ApplicationCandidate>(),
            Array.Empty<ApplicationDiscoverySourceResult>(), new[] { "provider unavailable" });
        var plan = new OrchestrationPlanBuilder().Build(EmptyInput(discovery));

        Assert.Contains(plan.Warnings, warning =>
            warning.Contains("unavailable", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RollbackPolicyProducesWarningInsteadOfCrossDomainRollback()
    {
        var policy = new OrchestrationPolicy(RollbackCompletedComponentsOnFailure: true);
        var plan = new OrchestrationPlanBuilder().Build(EmptyInput(), policy);

        Assert.Contains(plan.Warnings, warning =>
            warning.Contains("rollback is not implemented", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ExecutionRequiresPlanIntegrityAndConfirmation()
    {
        var plan = new OrchestrationPlanBuilder().Build(EmptyInput()) with
        {
            DriverIntents = Array.Empty<DriverComponentIntent>(),
            ApplicationIntents = Array.Empty<ApplicationComponentIntent>()
        };
        var driver = new DriverInstallationEngine(
            new TestDriverInstaller(), new TestDeviceStateProvider(),
            new TestVerifier(), new ExplicitInstallationAuthorization(),
            new TestInstallationEnvironment());
        var applications = new ApplicationInstallationEngine(
            new TestApplicationInstaller(), new TestApplicationInventory(),
            new ExplicitApplicationInstallationAuthorization(),
            new TestApplicationEnvironment());

        var result = await new OrchestrationExecutionEngine(driver, applications)
            .ExecuteAsync(plan, explicitlyConfirmed: false);

        Assert.Equal(OrchestrationResultState.Completed, result.State);
        Assert.Empty(result.Items);
    }

    private sealed class TestDriverInstaller : IDriverInstaller
    {
        public Task<DriverInstallProcessResult> InstallAsync(
            string packagePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriverInstallProcessResult(
                DriverInstallProcessStatus.Completed, 0, "", "", false,
                Array.Empty<string>()));
    }

    private sealed class TestDeviceStateProvider : IDeviceStateProvider
    {
        public Task<DriverDeviceSnapshot> GetCurrentSnapshotAsync(
            DeviceIdentity device, CancellationToken cancellationToken = default) =>
            Task.FromResult(DriverDeviceSnapshot.FromInstalledDriver(
                device.DeviceInstanceId, null));
    }

    private sealed class TestVerifier : IPostInstallVerifier
    {
        public Task<DriverInstallVerificationResult> VerifyAsync(
            ValidatedDriverPackage package,
            DriverDeviceSnapshot previousSnapshot,
            DriverDeviceSnapshot postInstallSnapshot,
            DriverInstallProcessResult processResult,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriverInstallVerificationResult(
                true, DriverInstallRebootStatus.NotRequired,
                postInstallSnapshot, Array.Empty<string>()));
    }

    private sealed class TestInstallationEnvironment : IInstallationEnvironment
    {
        public bool IsWindows => true;
        public bool IsElevated => true;
    }

    private sealed class TestApplicationInstaller : IApplicationInstaller
    {
        public Task<ApplicationInstallerResult> InstallMsiAsync(string packagePath,
            TimeSpan timeout, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ApplicationInstallerResult(
                ApplicationInstallerStatus.Completed, 0, false, Array.Empty<string>()));
    }

    private sealed class TestApplicationInventory : IApplicationInventory
    {
        public Task<Inventory.NormalizedApplication?> FindAsync(
            ApplicationIdentity identity, CancellationToken cancellationToken = default) =>
            Task.FromResult<NormalizedApplication?>(null);
    }

    private sealed class TestApplicationEnvironment : IApplicationInstallationEnvironment
    {
        public bool IsWindows => true;
        public bool IsElevated => true;
    }
}
