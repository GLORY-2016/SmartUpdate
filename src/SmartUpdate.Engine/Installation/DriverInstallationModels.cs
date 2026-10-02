using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using SmartUpdate.Engine.Acquisition;
using SmartUpdate.Engine.Decision;
using SmartUpdate.Engine.Intelligence;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;

namespace SmartUpdate.Engine.Installation;

public enum DriverInstallTransactionState
{
    Blocked,
    Prepared,
    Installing,
    Verifying,
    Succeeded,
    RebootRequired,
    Cancelled,
    TimedOut,
    Failed
}

public enum DriverInstallOutcome
{
    Blocked,
    Succeeded,
    RebootRequired,
    Cancelled,
    TimedOut,
    Failed
}

public enum DriverInstallRebootStatus
{
    NotRequired,
    Required,
    Unknown
}

public enum DriverInstallProcessStatus
{
    Completed,
    Cancelled,
    TimedOut,
    Failed
}

public sealed record DriverSnapshot(
    string? Provider,
    string? Version,
    string? InfName,
    string? PackageIdentity,
    SignatureState Signature,
    WhqlState Whql,
    string? DriverDate)
{
    public static DriverSnapshot Unknown { get; } = new(
        null, null, null, null, SignatureState.Unknown, WhqlState.Unknown, null);
}

public sealed record DriverDeviceSnapshot(
    string DeviceInstanceId,
    DriverSnapshot Driver,
    IReadOnlyList<string> Warnings,
    DateTimeOffset CapturedAtUtc)
{
    public static DriverDeviceSnapshot FromInstalledDriver(
        string deviceInstanceId,
        DriverCandidate? driver,
        IReadOnlyList<string>? warnings = null,
        DateTimeOffset? capturedAtUtc = null)
    {
        var snapshot = driver is null
            ? DriverSnapshot.Unknown
            : new DriverSnapshot(driver.Provider, driver.Version, driver.InfName,
                driver.PackageIdentity, driver.Signature, driver.Whql, driver.DriverDate);
        return new DriverDeviceSnapshot(deviceInstanceId, snapshot,
            warnings ?? Array.Empty<string>(), capturedAtUtc ?? DateTimeOffset.UtcNow);
    }

    public bool MatchesCandidate(DriverCandidate candidate)
    {
        if (!string.IsNullOrWhiteSpace(Driver.Provider) &&
            !string.Equals(Driver.Provider, candidate.Provider, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(Driver.Version) &&
            !string.Equals(Driver.Version, candidate.Version, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(Driver.InfName) &&
            !string.Equals(Path.GetFileName(Driver.InfName), Path.GetFileName(candidate.InfName),
                StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(Driver.PackageIdentity) &&
            !string.Equals(Driver.PackageIdentity, candidate.PackageIdentity, StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }
}

public sealed record InstallationAuthorizationResult(
    bool Authorized,
    string Message,
    DriverInstallTransactionState State);

public interface IInstallationAuthorization
{
    InstallationAuthorizationResult Authorize(ValidatedDriverPackage package);
}

public sealed class ExplicitInstallationAuthorization : IInstallationAuthorization
{
    public InstallationAuthorizationResult Authorize(ValidatedDriverPackage package) =>
        new(true, "Explicit install authorization granted.", DriverInstallTransactionState.Prepared);
}

public sealed class DeniedInstallationAuthorization : IInstallationAuthorization
{
    public InstallationAuthorizationResult Authorize(ValidatedDriverPackage package) =>
        new(false, "Install authorization was not granted.", DriverInstallTransactionState.Blocked);
}

public interface IInstallationEnvironment
{
    bool IsWindows { get; }
    bool IsElevated { get; }
}

public sealed class WindowsInstallationEnvironment : IInstallationEnvironment
{
    public bool IsWindows => OperatingSystem.IsWindows();

    public bool IsElevated
    {
        get
        {
            if (!OperatingSystem.IsWindows())
                return false;
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return identity is not null && new WindowsPrincipal(identity)
                    .IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch (PlatformNotSupportedException)
            {
                return false;
            }
            catch (SecurityException)
            {
                return false;
            }
        }
    }
}

public interface IDeviceStateProvider
{
    Task<DriverDeviceSnapshot> GetCurrentSnapshotAsync(
        DeviceIdentity device, CancellationToken cancellationToken = default);
}

public sealed record DriverInstallProcessResult(
    DriverInstallProcessStatus Status,
    int? ExitCode,
    string StandardOutput,
    string StandardError,
    bool RebootRequired,
    IReadOnlyList<string> Messages)
{
    public bool CompletedSuccessfully => Status == DriverInstallProcessStatus.Completed && ExitCode == 0;
}

public interface IDriverInstaller
{
    Task<DriverInstallProcessResult> InstallAsync(
        string packagePath, CancellationToken cancellationToken = default);
}

public interface IWindowsUpdateDriverInstaller
{
    Task<DriverInstallProcessResult> InstallAsync(
        string updateId, CancellationToken cancellationToken = default);
}

public interface IDriverInstallationTransactionGuard
{
    bool TryAcquire(string deviceInstanceId, out IDisposable lease);
}

public sealed class InMemoryDriverInstallationTransactionGuard : IDriverInstallationTransactionGuard
{
    public static InMemoryDriverInstallationTransactionGuard Shared { get; } = new();
    private readonly HashSet<string> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public bool TryAcquire(string deviceInstanceId, out IDisposable lease)
    {
        lock (_gate)
        {
            if (!_active.Add(deviceInstanceId))
            {
                lease = NoopLease.Instance;
                return false;
            }
        }
        lease = new Lease(_active, _gate, deviceInstanceId);
        return true;
    }

    private sealed class Lease : IDisposable
    {
        private readonly HashSet<string> _active;
        private readonly object _gate;
        private readonly string _deviceInstanceId;
        public Lease(HashSet<string> active, object gate, string deviceInstanceId) =>
            (_active, _gate, _deviceInstanceId) = (active, gate, deviceInstanceId);
        public void Dispose() { lock (_gate) _active.Remove(_deviceInstanceId); }
    }

    private sealed class NoopLease : IDisposable
    {
        public static readonly NoopLease Instance = new();
        public void Dispose() { }
    }
}

public interface IPostInstallVerifier
{
    Task<DriverInstallVerificationResult> VerifyAsync(
        ValidatedDriverPackage package,
        DriverDeviceSnapshot previousSnapshot,
        DriverDeviceSnapshot postInstallSnapshot,
        DriverInstallProcessResult processResult,
        CancellationToken cancellationToken = default);
}

public sealed record DriverInstallVerificationResult(
    bool Verified,
    DriverInstallRebootStatus RebootStatus,
    DriverDeviceSnapshot PostInstallSnapshot,
    IReadOnlyList<string> Messages);

public sealed record DriverInstallPlan(
    DriverInstallTransactionState State,
    ValidatedDriverPackage Package,
    DriverDeviceSnapshot PreviousSnapshot,
    DriverDeviceSnapshot CurrentSnapshot,
    IReadOnlyList<string> Messages)
{
    public bool RollbackBoundaryReached => State == DriverInstallTransactionState.Prepared;
    public bool CanProceed => State == DriverInstallTransactionState.Prepared;
}

public sealed record DriverInstallResult(
    DriverInstallTransactionState State,
    DriverInstallOutcome Outcome,
    DriverInstallRebootStatus RebootStatus,
    DriverInstallPlan? Plan,
    DriverInstallProcessResult? ProcessResult,
    DriverInstallVerificationResult? Verification,
    IReadOnlyList<string> Messages)
{
    public bool InstalledSuccessfully => Outcome is DriverInstallOutcome.Succeeded or DriverInstallOutcome.RebootRequired;
}

public sealed record ValidatedDriverPackage(
    DriverPackageAcquisitionResult Acquisition,
    DriverMatchResult MatchResult,
    DriverUpdateEvaluation DecisionEvaluation,
    DriverIntelligenceEvaluation? IntelligenceEvaluation = null)
{
    public DeviceIdentity Device => MatchResult.Device;
    public DriverMatch? Match => MatchResult.BestMatch;
    public DriverUpdateDecision? Decision => DecisionEvaluation.BestDecision;
    public DriverIntelligenceDecision? IntelligenceDecision => IntelligenceEvaluation?.BestDecision;
    public PackageValidationResult? Validation => Acquisition.Validation;
    public string? PackagePath => Acquisition.PackagePath;
    public string CandidateId => Acquisition.Provenance?.CandidateId
        ?? DecisionEvaluation.BestDecision?.CandidateId
        ?? MatchResult.BestMatch?.CandidateId
        ?? string.Empty;
    public bool HasPackage => !string.IsNullOrWhiteSpace(PackagePath);

    public bool IsInstallable =>
        IsOfficialMicrosoft
            ? HasMicrosoftInstallIdentity && HasSafeDecisionGates
            : Validation?.IsValid == true && HasSafeDecisionGates;

    public bool IsOfficialMicrosoft =>
        string.Equals(Acquisition.Provenance?.SourceType ?? Match?.Candidate.SourceType,
            "OfficialMicrosoft", StringComparison.OrdinalIgnoreCase);

    private bool HasMicrosoftInstallIdentity =>
        IsOfficialMicrosoft && !string.IsNullOrWhiteSpace(MicrosoftUpdateId);

    public string? MicrosoftUpdateId =>
        Acquisition.Provenance?.SourceIdentifier ?? Match?.Candidate.SourceIdentifier;

    private bool HasSafeDecisionGates =>
        Match is not null &&
        Decision is not null &&
        Match.Compatibility == CompatibilityStatus.Compatible &&
        Decision.EligibleForUpdateConsideration &&
        (IntelligenceEvaluation is null || IntelligenceDecision?.Actionable == true);

    public IReadOnlyList<string> GetGateFailures()
    {
        var failures = new List<string>();
        if (!IsOfficialMicrosoft && Acquisition.IsUsable is false)
            failures.Add(IsOfficialMicrosoft
                ? "Microsoft Update candidate acquisition identity is not usable."
                : "Validated package acquisition result is not usable.");
        if (!IsOfficialMicrosoft && Validation?.IsValid != true)
            failures.Add("Validated package is not valid.");
        if (Match is null)
            failures.Add("No matching candidate is available.");
        else if (Match.Compatibility != CompatibilityStatus.Compatible)
            failures.Add("Matching rejected the candidate.");
        if (Decision is null)
            failures.Add("No update decision is available.");
        else if (!Decision.EligibleForUpdateConsideration)
            failures.Add("Decision phase did not mark the candidate eligible for installation.");
        if (IntelligenceEvaluation is not null && IntelligenceDecision is null)
            failures.Add("Intelligence phase did not produce an actionable candidate.");
        else if (IntelligenceDecision is not null && !IntelligenceDecision.Actionable)
            failures.Add("Intelligence phase did not produce an actionable candidate.");
        if (IsOfficialMicrosoft && string.IsNullOrWhiteSpace(MicrosoftUpdateId))
            failures.Add("Microsoft Update candidate has no update identity.");
        if (MatchResult.BestMatch is null || DecisionEvaluation.BestDecision is null)
            return failures;
        if (!string.Equals(MatchResult.BestMatch.CandidateId, DecisionEvaluation.BestDecision.CandidateId,
            StringComparison.OrdinalIgnoreCase))
            failures.Add("Match and decision phases do not refer to the same candidate.");
        if (IntelligenceDecision is not null &&
            !string.Equals(IntelligenceDecision.Decision.CandidateId, DecisionEvaluation.BestDecision.CandidateId,
                StringComparison.OrdinalIgnoreCase))
            failures.Add("Decision and intelligence phases do not refer to the same candidate.");
        return failures;
    }
}

public sealed record WindowsPnPUtilOptions(TimeSpan Timeout)
{
    public static WindowsPnPUtilOptions Default { get; } = new(TimeSpan.FromMinutes(5));
}

public sealed record WindowsUpdateDriverInstallerOptions(string WorkerPath, TimeSpan Timeout)
{
    public static WindowsUpdateDriverInstallerOptions Default { get; } = new(
        Path.Combine(AppContext.BaseDirectory, "SmartUpdate.WuaWorker.exe"),
        TimeSpan.FromMinutes(5));
}

public interface IProcessHandle : IDisposable
{
    StreamReader StandardOutput { get; }
    StreamReader StandardError { get; }
    Task WaitForExitAsync(CancellationToken cancellationToken = default);
    void KillEntireProcessTree();
    int ExitCode { get; }
    bool HasExited { get; }
}

public interface IProcessLauncher
{
    IProcessHandle Start(ProcessStartInfo startInfo);
}

public sealed class DefaultProcessLauncher : IProcessLauncher
{
    public IProcessHandle Start(ProcessStartInfo startInfo)
    {
        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("The process could not be started.");
        return new ProcessHandle(process);
    }

    private sealed class ProcessHandle : IProcessHandle
    {
        private readonly Process _process;

        public ProcessHandle(Process process) => _process = process;

        public StreamReader StandardOutput => _process.StandardOutput;
        public StreamReader StandardError => _process.StandardError;
        public int ExitCode => _process.ExitCode;
        public bool HasExited => _process.HasExited;

        public Task WaitForExitAsync(CancellationToken cancellationToken = default) =>
            _process.WaitForExitAsync(cancellationToken);

        public void KillEntireProcessTree()
        {
            if (_process.HasExited)
                return;
            try { _process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        }

        public void Dispose() => _process.Dispose();
    }
}

public sealed record DriverInstallPackageHash(
    string Sha256,
    string? ExpectedSha256,
    string? ProvenanceCandidateId);

internal static class DriverInstallHashHelpers
{
    public static string ComputeSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
