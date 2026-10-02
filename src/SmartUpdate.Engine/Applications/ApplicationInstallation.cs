using System.Diagnostics;
using System.Security.Cryptography;
using SmartUpdate.Engine.Inventory;

namespace SmartUpdate.Engine.Applications;

public sealed class WindowsMsiApplicationInstaller : IApplicationInstaller
{
    public async Task<ApplicationInstallerResult> InstallMsiAsync(
        string packagePath, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
            return new(ApplicationInstallerStatus.Failed, null, false,
                new[] { "MSI installation is supported only on Windows." });
        if (!File.Exists(packagePath))
            return new(ApplicationInstallerStatus.Failed, null, false,
                new[] { "The MSI package does not exist." });
        var info = new ProcessStartInfo
        {
            FileName = "msiexec.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.ArgumentList.Add("/i");
        info.ArgumentList.Add(Path.GetFullPath(packagePath));
        info.ArgumentList.Add("/qn");
        info.ArgumentList.Add("/norestart");
        using var process = Process.Start(info);
        if (process is null)
            return new(ApplicationInstallerStatus.Failed, null, false,
                new[] { "msiexec could not be started." });
        using var timeoutSource = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, timeoutSource.Token);
        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            return new(cancellationToken.IsCancellationRequested
                ? ApplicationInstallerStatus.Cancelled : ApplicationInstallerStatus.TimedOut,
                null, false, new[] { "msiexec was stopped before completion." });
        }
        var reboot = process.ExitCode is 1641 or 3010;
        return process.ExitCode == 0 || reboot
            ? new(ApplicationInstallerStatus.Completed, process.ExitCode, reboot,
                new[] { "msiexec completed through the safe ArgumentList API." })
            : new(ApplicationInstallerStatus.Failed, process.ExitCode, false,
                new[] { $"msiexec returned exit code {process.ExitCode}." });
    }
}

public sealed class ApplicationInstallationEngine
{
    private readonly IApplicationInstaller _installer;
    private readonly IApplicationInventory _inventory;
    private readonly IApplicationInstallationAuthorization _authorization;
    private readonly IApplicationInstallationEnvironment _environment;
    private readonly IApplicationTransactionGuard _guard;
    private readonly TimeSpan _timeout;

    public ApplicationInstallationEngine(
        IApplicationInstaller installer,
        IApplicationInventory inventory,
        IApplicationInstallationAuthorization? authorization = null,
        IApplicationInstallationEnvironment? environment = null,
        IApplicationTransactionGuard? guard = null,
        TimeSpan? timeout = null)
    {
        _installer = installer;
        _inventory = inventory;
        _authorization = authorization ?? new DeniedApplicationInstallationAuthorization();
        _environment = environment ?? new WindowsApplicationInstallationEnvironment();
        _guard = guard ?? new InMemoryApplicationTransactionGuard();
        _timeout = timeout ?? TimeSpan.FromMinutes(5);
    }

    public async Task<ApplicationInstallResult> InstallAsync(
        ApplicationInstallManifest manifest, bool explicitlyConfirmed,
        CancellationToken cancellationToken = default)
    {
        var transactionId = Guid.NewGuid().ToString("N");
        var started = DateTimeOffset.UtcNow;
        var audit = new List<string>
        {
            $"Transaction {transactionId} started at {started:O}.",
            $"Candidate {manifest.CandidateId}; source {manifest.Source}; package {manifest.PackagePath}."
        };
        var transaction = new ApplicationInstallTransaction(transactionId,
            ApplicationInstallTransactionState.Blocked, started, null, manifest, audit);
        var provenance = new ApplicationProvenance(manifest.CandidateId, manifest.Source,
            manifest.DownloadUri, manifest.Sha256, started);
        if (!explicitlyConfirmed || !_authorization.Authorize(manifest).Authorized)
            return Blocked(transaction, provenance, audit.Append(
                "Explicit --confirm authorization is required.").ToArray());
        if (!_environment.IsWindows || !_environment.IsElevated)
            return Blocked(transaction, provenance, audit.Append(
                "Installation requires elevated Windows privileges.").ToArray());
        if (manifest.InstallerType != ApplicationInstallerType.Msi)
            return Blocked(transaction, provenance, audit.Append(
                "Only MSI is supported for installation; MSIX and archives are validation-only.").ToArray());
        if (!File.Exists(manifest.PackagePath))
            return Blocked(transaction, provenance, audit.Append("Package path does not exist.").ToArray());
        var hash = await ComputeHashAsync(manifest.PackagePath, cancellationToken).ConfigureAwait(false);
        if (!hash.Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase))
            return Blocked(transaction, provenance, audit.Append(
                "Package hash changed after validation.").ToArray());
        var packageCandidate = new ApplicationCandidate(
            manifest.CandidateId, manifest.Name, manifest.Publisher, manifest.Version,
            manifest.InstallerType, manifest.Architecture, null, manifest.DownloadUri,
            manifest.Source, manifest.Sha256);
        var packageValidation = ApplicationPackageValidator.Validate(
            manifest.PackagePath, packageCandidate, manifest.Sha256);
        if (!packageValidation.IsValid || packageValidation.InstallerType != ApplicationInstallerType.Msi)
            return Blocked(transaction, provenance, audit.Append(
                $"Package validation failed: {string.Join(" ", packageValidation.Errors)}").ToArray());
        var identity = ApplicationIdentityNormalizer.FromNormalized(new NormalizedApplication(
            string.Empty, manifest.Name, manifest.Publisher, manifest.Version,
            manifest.Architecture, string.Empty, null, null, "MSI", null,
            manifest.Source, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()));
        if (!_guard.TryAcquire(identity.CanonicalId, out var lease))
            return Blocked(transaction, provenance, audit.Append(
                "Another transaction for this application is active.").ToArray());
        using (lease)
        {
            transaction = transaction with { State = ApplicationInstallTransactionState.Installing };
            audit.Add("Single-application transaction acquired; no bulk operation is possible.");
            ApplicationInstallerResult installerResult;
            try
            {
                installerResult = await _installer.InstallMsiAsync(manifest.PackagePath, _timeout,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return Final(transaction, ApplicationInstallTransactionState.Cancelled,
                    ApplicationInstallOutcome.Cancelled, ApplicationRebootStatus.Unknown, provenance,
                    null, null, audit.Append("Installation cancelled.").ToArray());
            }
            if (installerResult.Status == ApplicationInstallerStatus.TimedOut)
                return Final(transaction, ApplicationInstallTransactionState.TimedOut,
                    ApplicationInstallOutcome.TimedOut, ApplicationRebootStatus.Unknown, provenance,
                    installerResult, null, audit.Append("Installation timed out.").ToArray());
            if (installerResult.Status == ApplicationInstallerStatus.Cancelled)
                return Final(transaction, ApplicationInstallTransactionState.Cancelled,
                    ApplicationInstallOutcome.Cancelled, ApplicationRebootStatus.Unknown, provenance,
                    installerResult, null, audit.Append("Installation cancelled.").ToArray());
            if (installerResult.Status != ApplicationInstallerStatus.Completed)
                return Final(transaction, ApplicationInstallTransactionState.Failed,
                    ApplicationInstallOutcome.Failed, ApplicationRebootStatus.Unknown, provenance,
                    installerResult, null, audit.Append("msiexec failed.").ToArray());

            transaction = transaction with { State = ApplicationInstallTransactionState.Verifying };
            var current = await _inventory.FindAsync(identity, cancellationToken).ConfigureAwait(false);
            var verified = current is not null &&
                string.Equals(ApplicationIdentityNormalizer.FromNormalized(current).CanonicalId,
                    identity.CanonicalId, StringComparison.OrdinalIgnoreCase) &&
                ApplicationVersionComparer.Compare(manifest.Version, current.Version)
                    is ApplicationVersionRelationship.Same or ApplicationVersionRelationship.Newer;
            var verification = new ApplicationInstallVerification(verified,
                installerResult.RebootRequired ? ApplicationRebootStatus.Required :
                    ApplicationRebootStatus.NotRequired, current,
                verified ? new[] { "Post-install inventory verification succeeded." } :
                    new[] { "Post-install inventory verification did not find the expected application." });
            audit.AddRange(verification.Messages);
            if (!verified)
                return Final(transaction, ApplicationInstallTransactionState.Failed,
                    ApplicationInstallOutcome.Failed, verification.RebootStatus, provenance,
                    installerResult, verification, audit.ToArray());
            return Final(transaction,
                installerResult.RebootRequired ? ApplicationInstallTransactionState.RebootRequired :
                    ApplicationInstallTransactionState.Succeeded,
                installerResult.RebootRequired ? ApplicationInstallOutcome.RebootRequired :
                    ApplicationInstallOutcome.Succeeded,
                verification.RebootStatus, provenance, installerResult, verification, audit.ToArray());
        }
    }

    private static ApplicationInstallResult Blocked(ApplicationInstallTransaction transaction,
        ApplicationProvenance provenance, IReadOnlyList<string> audit) =>
        Final(transaction, ApplicationInstallTransactionState.Blocked, ApplicationInstallOutcome.Blocked,
            ApplicationRebootStatus.Unknown, provenance, null, null, audit);

    private static ApplicationInstallResult Final(ApplicationInstallTransaction transaction,
        ApplicationInstallTransactionState state, ApplicationInstallOutcome outcome,
        ApplicationRebootStatus reboot, ApplicationProvenance provenance,
        ApplicationInstallerResult? installer, ApplicationInstallVerification? verification,
        IReadOnlyList<string> audit) =>
        new(state, outcome, reboot, transaction with
        {
            State = state, CompletedAtUtc = DateTimeOffset.UtcNow, Messages = audit
        }, installer, verification, provenance, audit);

    private static async Task<string> ComputeHashAsync(string path, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).ToLowerInvariant();
    }
}
