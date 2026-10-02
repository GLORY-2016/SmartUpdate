using System.Security.Cryptography;
using SmartUpdate.Engine.Acquisition;
using SmartUpdate.Engine.Decision;
using SmartUpdate.Engine.Intelligence;
using SmartUpdate.Engine.Matching;

namespace SmartUpdate.Engine.Installation;

public sealed class DriverInstallationEngine
{
    private readonly IDriverInstaller _installer;
    private readonly IWindowsUpdateDriverInstaller _windowsUpdateInstaller;
    private readonly IDeviceStateProvider _deviceStateProvider;
    private readonly IPostInstallVerifier _verifier;
    private readonly IInstallationAuthorization _authorization;
    private readonly IInstallationEnvironment _environment;
    private readonly IDriverInstallationTransactionGuard _guard;

    public DriverInstallationEngine(
        IDriverInstaller installer,
        IDeviceStateProvider deviceStateProvider,
        IPostInstallVerifier? verifier = null,
        IInstallationAuthorization? authorization = null,
        IInstallationEnvironment? environment = null,
        IWindowsUpdateDriverInstaller? windowsUpdateInstaller = null,
        IDriverInstallationTransactionGuard? guard = null)
    {
        _installer = installer;
        _windowsUpdateInstaller = windowsUpdateInstaller ?? new WindowsUpdateDriverInstaller();
        _deviceStateProvider = deviceStateProvider;
        _verifier = verifier ?? new SnapshotPostInstallVerifier();
        _authorization = authorization ?? new DeniedInstallationAuthorization();
        _environment = environment ?? new WindowsInstallationEnvironment();
        _guard = guard ?? InMemoryDriverInstallationTransactionGuard.Shared;
    }

    public async Task<DriverInstallPlan> PrepareAsync(
        ValidatedDriverPackage package, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var messages = new List<string>();
        var device = package.Device;
        var baseline = DriverDeviceSnapshot.FromInstalledDriver(
            device.DeviceInstanceId, package.MatchResult.InstalledDriver.Driver);
        if (!_authorization.Authorize(package).Authorized)
        {
            messages.Add("Installation was not explicitly authorized.");
            return Blocked(package, baseline, baseline, messages);
        }

        if (!_environment.IsWindows)
        {
            messages.Add("Driver installation is only supported on Windows.");
            return Blocked(package, baseline, baseline, messages);
        }

        if (!_environment.IsElevated)
        {
            messages.Add("Driver installation requires elevated privileges.");
            return Blocked(package, baseline, baseline, messages);
        }

        if (!package.IsInstallable)
        {
            messages.AddRange(package.GetGateFailures());
            return Blocked(package, baseline, baseline, messages);
        }

        if (!package.IsOfficialMicrosoft && package.Validation?.Identity != PackageIdentityKind.Inf)
        {
            messages.Add("Only validated INF packages are installable through pnputil.");
            return Blocked(package, baseline, baseline, messages);
        }

        if (package.MatchResult.InstalledDriver.Driver is null)
        {
            messages.Add("A previous driver snapshot is required before installation.");
            return Blocked(package, baseline, baseline, messages);
        }

        if (!package.IsOfficialMicrosoft &&
            (string.IsNullOrWhiteSpace(package.PackagePath) || !File.Exists(package.PackagePath)))
        {
            messages.Add("Validated package path is unavailable.");
            return Blocked(package, baseline, baseline, messages);
        }

        if (!package.IsOfficialMicrosoft)
        {
            var currentHash = ComputeHash(package.PackagePath!);
            if (!string.Equals(currentHash, package.Validation!.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                messages.Add("Validated package hash changed after acquisition.");
                return Blocked(package, baseline, baseline, messages);
            }
        }

        var currentSnapshot = await _deviceStateProvider.GetCurrentSnapshotAsync(device, cancellationToken)
            .ConfigureAwait(false);
        if (!string.Equals(currentSnapshot.DeviceInstanceId, baseline.DeviceInstanceId, StringComparison.OrdinalIgnoreCase))
        {
            messages.Add("Device state recheck returned a different device.");
            return Blocked(package, baseline, currentSnapshot, messages);
        }

        if (!SnapshotsMatch(baseline, currentSnapshot))
        {
            messages.Add("Device state changed after the candidate was validated.");
            return Blocked(package, baseline, currentSnapshot, messages);
        }

        messages.Add("Rollback boundary reached after state preparation only.");
        return new DriverInstallPlan(DriverInstallTransactionState.Prepared, package, baseline, currentSnapshot, messages);
    }

    public async Task<DriverInstallResult> InstallAsync(
        ValidatedDriverPackage package, CancellationToken cancellationToken = default)
    {
        var plan = await PrepareAsync(package, cancellationToken).ConfigureAwait(false);
        if (!plan.CanProceed)
            return new DriverInstallResult(
                DriverInstallTransactionState.Blocked,
                DriverInstallOutcome.Blocked,
                DriverInstallRebootStatus.Unknown,
                plan,
                null,
                null,
                plan.Messages);

        if (!_guard.TryAcquire(package.Device.DeviceInstanceId, out var lease))
            return new DriverInstallResult(
                DriverInstallTransactionState.Blocked,
                DriverInstallOutcome.Blocked,
                DriverInstallRebootStatus.Unknown,
                plan,
                null,
                null,
                plan.Messages.Append("Another driver transaction is active for this device.").ToArray());

        using (lease)
        {
            return await InstallPreparedAsync(plan, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<DriverInstallResult> InstallPreparedAsync(
        DriverInstallPlan plan, CancellationToken cancellationToken)
    {
        var package = plan.Package;
        var messages = plan.Messages.ToList();
        DriverInstallProcessResult processResult;
        try
        {
            if (package.IsOfficialMicrosoft)
            {
                var updateId = package.MicrosoftUpdateId!;
                messages.Add("Installing the official Microsoft Update candidate through the isolated WUA worker.");
                processResult = await _windowsUpdateInstaller.InstallAsync(updateId, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                messages.Add("Installing validated driver package via pnputil.");
                processResult = await _installer.InstallAsync(package.PackagePath!, cancellationToken)
                .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new DriverInstallResult(
                DriverInstallTransactionState.Cancelled,
                DriverInstallOutcome.Cancelled,
                DriverInstallRebootStatus.Unknown,
                plan,
                null,
                null,
                messages.Append("Driver installation was cancelled.").ToArray());
        }

        messages.AddRange(processResult.Messages);
        if (processResult.Status == DriverInstallProcessStatus.TimedOut)
        {
            return new DriverInstallResult(
                DriverInstallTransactionState.TimedOut,
                DriverInstallOutcome.TimedOut,
                DriverInstallRebootStatus.Unknown,
                plan,
                processResult,
                null,
                messages.Append("Driver installation timed out.").ToArray());
        }

        if (processResult.Status == DriverInstallProcessStatus.Cancelled)
        {
            return new DriverInstallResult(
                DriverInstallTransactionState.Cancelled,
                DriverInstallOutcome.Cancelled,
                DriverInstallRebootStatus.Unknown,
                plan,
                processResult,
                null,
                messages.Append("Driver installation was cancelled.").ToArray());
        }

        if (processResult.Status != DriverInstallProcessStatus.Completed)
        {
            return new DriverInstallResult(
                DriverInstallTransactionState.Failed,
                DriverInstallOutcome.Failed,
                DriverInstallRebootStatus.Unknown,
                plan,
                processResult,
                null,
                messages.Append("Driver installation failed before verification.").ToArray());
        }

        var postSnapshot = await _deviceStateProvider.GetCurrentSnapshotAsync(package.Device, cancellationToken)
            .ConfigureAwait(false);
        messages.Add(postSnapshot.DeviceInstanceId.Equals(plan.PreviousSnapshot.DeviceInstanceId,
            StringComparison.OrdinalIgnoreCase)
            ? "Device state was rechecked after installation."
            : "Device state recheck returned a different device after installation.");

        var verification = await _verifier.VerifyAsync(package, plan.PreviousSnapshot, postSnapshot, processResult,
            cancellationToken).ConfigureAwait(false);
        messages.AddRange(verification.Messages);

        if (!verification.Verified)
        {
            return new DriverInstallResult(
                DriverInstallTransactionState.Failed,
                DriverInstallOutcome.Failed,
                verification.RebootStatus,
                plan,
                processResult,
                verification,
                messages.Append("Post-install verification failed.").ToArray());
        }

        if (verification.RebootStatus == DriverInstallRebootStatus.Required || processResult.RebootRequired)
        {
            return new DriverInstallResult(
                DriverInstallTransactionState.RebootRequired,
                DriverInstallOutcome.RebootRequired,
                DriverInstallRebootStatus.Required,
                plan,
                processResult,
                verification,
                messages.Append("A reboot is required to complete the driver installation.").ToArray());
        }

        return new DriverInstallResult(
            DriverInstallTransactionState.Succeeded,
            DriverInstallOutcome.Succeeded,
            DriverInstallRebootStatus.NotRequired,
            plan,
            processResult,
            verification,
            messages.Append("Driver installation completed successfully.").ToArray());
    }

    private static DriverInstallPlan Blocked(
        ValidatedDriverPackage package,
        DriverDeviceSnapshot previousSnapshot,
        DriverDeviceSnapshot currentSnapshot,
        IReadOnlyList<string> messages) =>
        new(DriverInstallTransactionState.Blocked, package, previousSnapshot, currentSnapshot, messages);

    private static bool SnapshotsMatch(DriverDeviceSnapshot baseline, DriverDeviceSnapshot current) =>
        string.Equals(baseline.Driver.Provider, current.Driver.Provider, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(baseline.Driver.Version, current.Driver.Version, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(baseline.Driver.InfName, current.Driver.InfName, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(baseline.Driver.PackageIdentity, current.Driver.PackageIdentity, StringComparison.OrdinalIgnoreCase) &&
        baseline.Driver.Signature == current.Driver.Signature &&
        baseline.Driver.Whql == current.Driver.Whql;

    private static string ComputeHash(string path) =>
        DriverInstallHashHelpers.ComputeSha256(path);
}

public sealed class SnapshotPostInstallVerifier : IPostInstallVerifier
{
    public Task<DriverInstallVerificationResult> VerifyAsync(
        ValidatedDriverPackage package,
        DriverDeviceSnapshot previousSnapshot,
        DriverDeviceSnapshot postInstallSnapshot,
        DriverInstallProcessResult processResult,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var messages = new List<string>();
        if (postInstallSnapshot.DeviceInstanceId != previousSnapshot.DeviceInstanceId)
        {
            messages.Add("Device state changed to a different device during verification.");
            return Task.FromResult(new DriverInstallVerificationResult(
                false, DriverInstallRebootStatus.Unknown, postInstallSnapshot, messages));
        }

        if (!postInstallSnapshot.MatchesCandidate(package.DecisionEvaluation.BestDecision!.Candidate))
        {
            messages.Add("Post-install snapshot does not match the validated candidate.");
            return Task.FromResult(new DriverInstallVerificationResult(
                false, processResult.RebootRequired ? DriverInstallRebootStatus.Required : DriverInstallRebootStatus.Unknown,
                postInstallSnapshot, messages));
        }

        if (processResult.RebootRequired)
        {
            messages.Add("The installer reported that a reboot is required.");
            return Task.FromResult(new DriverInstallVerificationResult(
                true, DriverInstallRebootStatus.Required, postInstallSnapshot, messages));
        }

        messages.Add("Post-install snapshot matches the validated candidate.");
        return Task.FromResult(new DriverInstallVerificationResult(
            true, DriverInstallRebootStatus.NotRequired, postInstallSnapshot, messages));
    }
}
