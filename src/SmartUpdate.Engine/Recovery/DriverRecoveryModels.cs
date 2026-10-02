using System.Security;
using System.Security.Principal;
using SmartUpdate.Engine.Installation;
using SmartUpdate.Engine.Matching;

namespace SmartUpdate.Engine.Recovery;

public enum DriverRecoveryMethod
{
    Rollback,
    Reinstall,
    DisableEnable
}

public enum DriverRecoveryStatus
{
    Blocked,
    Prepared,
    Recovering,
    Verifying,
    Succeeded,
    RebootRequired,
    RollbackUnavailable,
    Cancelled,
    TimedOut,
    Failed
}

public enum DriverRecoveryOutcome
{
    Blocked,
    Succeeded,
    RebootRequired,
    RollbackUnavailable,
    Cancelled,
    TimedOut,
    Failed
}

public enum DriverRecoveryFailureReason
{
    None,
    InvalidRequest,
    NotAuthorized,
    UnsupportedPlatform,
    NotElevated,
    MethodNotSupported,
    RollbackUnavailable,
    PreviousStateUnavailable,
    DeviceNotFound,
    StateChanged,
    Busy,
    AdapterFailed,
    VerificationFailed,
    Cancelled,
    TimedOut
}

public enum DriverRecoveryRebootStatus
{
    NotRequired,
    Required,
    Unknown
}

public enum DriverRecoveryAdapterStatus
{
    Completed,
    RebootRequired,
    Unavailable,
    Cancelled,
    TimedOut,
    Failed
}

public enum DriverRecoveryDecisionStatus
{
    Allowed,
    Blocked
}

public sealed record DriverRecoveryRequest
{
    public DeviceIdentity Device { get; init; } = null!;
    public DriverRecoveryMethod Method { get; init; } = DriverRecoveryMethod.Rollback;
    public DriverDeviceSnapshot? PreviousState { get; init; }
    public DriverDeviceSnapshot? ExpectedCurrentState { get; init; }
    public string? SourceTransactionId { get; init; }
    public bool ExplicitlyAuthorized { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(5);

    public DriverRecoveryRequest() { }

    public DriverRecoveryRequest(
        DeviceIdentity device,
        DriverDeviceSnapshot previousState,
        bool explicitlyAuthorized = false,
        DriverDeviceSnapshot? expectedCurrentState = null,
        string? sourceTransactionId = null,
        TimeSpan? timeout = null)
    {
        Device = device;
        PreviousState = previousState;
        ExplicitlyAuthorized = explicitlyAuthorized;
        ExpectedCurrentState = expectedCurrentState;
        SourceTransactionId = sourceTransactionId;
        Timeout = timeout ?? TimeSpan.FromMinutes(5);
    }

    public DriverRecoveryRequest(
        DeviceIdentity device,
        DriverRecoveryMethod method,
        DriverDeviceSnapshot? previousState,
        DriverDeviceSnapshot? expectedCurrentState = null,
        string? sourceTransactionId = null,
        bool explicitlyAuthorized = false,
        TimeSpan? timeout = null)
    {
        Device = device;
        Method = method;
        PreviousState = previousState;
        ExpectedCurrentState = expectedCurrentState;
        SourceTransactionId = sourceTransactionId;
        ExplicitlyAuthorized = explicitlyAuthorized;
        Timeout = timeout ?? TimeSpan.FromMinutes(5);
    }

    public DriverRecoveryRequest(
        DeviceIdentity device,
        DriverRecoveryMethod method,
        DriverDeviceSnapshot? previousState,
        DriverDeviceSnapshot? expectedCurrentState,
        bool explicitlyAuthorized,
        string? sourceTransactionId = null,
        TimeSpan? timeout = null)
        : this(device, method, previousState, expectedCurrentState, sourceTransactionId,
            explicitlyAuthorized, timeout) { }

    public DriverDeviceSnapshot? PreviousSnapshot => PreviousState;
    public DriverDeviceSnapshot? ExpectedCurrentSnapshot => ExpectedCurrentState;

    public static DriverRecoveryRequest FromInstallResult(
        DriverInstallResult installation,
        bool explicitlyAuthorized = false,
        TimeSpan? timeout = null)
    {
        if (installation.Plan is null)
            throw new ArgumentException("The installation result does not contain a preserved plan.",
                nameof(installation));

        return new DriverRecoveryRequest(
            installation.Plan.Package.Device,
            DriverRecoveryMethod.Rollback,
            installation.Plan.PreviousSnapshot,
            installation.Verification?.PostInstallSnapshot,
            null,
            explicitlyAuthorized,
            timeout);
    }
}

public sealed record DriverRecoveryAuthorizationResult(
    bool Authorized,
    string Message);

public interface IRecoveryAuthorization
{
    DriverRecoveryAuthorizationResult Authorize(DriverRecoveryRequest request);
}

public sealed class ExplicitRecoveryAuthorization : IRecoveryAuthorization
{
    public DriverRecoveryAuthorizationResult Authorize(DriverRecoveryRequest request) =>
        request.ExplicitlyAuthorized
            ? new(true, "Explicit recovery authorization granted.")
            : new(false, "Recovery requires explicit authorization.");
}

public sealed class DeniedRecoveryAuthorization : IRecoveryAuthorization
{
    public DriverRecoveryAuthorizationResult Authorize(DriverRecoveryRequest request) =>
        new(false, "Recovery authorization was not granted.");
}

public interface IRecoveryEnvironment
{
    bool IsWindows { get; }
    bool IsElevated { get; }
}

public sealed class WindowsRecoveryEnvironment : IRecoveryEnvironment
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
            catch (PlatformNotSupportedException) { return false; }
            catch (SecurityException) { return false; }
        }
    }
}

public sealed class InstallationEnvironmentAdapter : IRecoveryEnvironment
{
    private readonly IInstallationEnvironment _environment;

    public InstallationEnvironmentAdapter(IInstallationEnvironment environment) =>
        _environment = environment;

    public bool IsWindows => _environment.IsWindows;
    public bool IsElevated => _environment.IsElevated;
}

public sealed record DriverRecoveryAdapterCapabilities(
    bool RollbackSupported,
    string Mechanism,
    IReadOnlyList<string> Messages)
{
    public static DriverRecoveryAdapterCapabilities Unavailable { get; } =
        new(false, "None", new[] { "No supported Windows driver rollback mechanism is available." });
}

public sealed record DriverRecoveryAdapterResult(
    DriverRecoveryAdapterStatus Status,
    DriverRecoveryFailureReason Failure,
    bool RebootRequired,
    string StandardOutput,
    string StandardError,
    IReadOnlyList<string> Messages)
{
    public static DriverRecoveryAdapterResult Unavailable(string message) =>
        new(DriverRecoveryAdapterStatus.Unavailable, DriverRecoveryFailureReason.RollbackUnavailable,
            false, string.Empty, string.Empty, new[] { message });
}

public interface IWindowsDriverRecoveryAdapter
{
    Task<DriverRecoveryAdapterCapabilities> GetCapabilitiesAsync(
        DeviceIdentity device, CancellationToken cancellationToken = default);

    Task<DriverRecoveryAdapterResult> RecoverAsync(
        DeviceIdentity device,
        DriverRecoveryMethod method,
        DriverDeviceSnapshot currentState,
        DriverDeviceSnapshot previousState,
        CancellationToken cancellationToken = default);
}

public sealed record DriverRecoveryDecision(
    DriverRecoveryDecisionStatus Status,
    DriverRecoveryFailureReason Failure,
    string Message,
    DriverRecoveryMethod Method)
{
    public bool CanProceed => Status == DriverRecoveryDecisionStatus.Allowed;
}

public sealed record DriverRecoveryPreflightResult(
    DriverRecoveryStatus Status,
    DriverRecoveryFailureReason Failure,
    DriverDeviceSnapshot? CurrentSnapshot,
    DriverRecoveryAdapterCapabilities? Capabilities,
    IReadOnlyList<string> Messages)
{
    public bool CanProceed => Status == DriverRecoveryStatus.Prepared;
}

public sealed record DriverRecoveryTransactionData(
    string TransactionId,
    string DeviceInstanceId,
    DriverRecoveryMethod Method,
    DateTimeOffset RequestedAtUtc,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    DriverDeviceSnapshot? PreviousState,
    DriverDeviceSnapshot? PreRecoveryState,
    DriverDeviceSnapshot? PostRecoveryState,
    DriverRecoveryStatus Status,
    DriverRecoveryFailureReason Failure,
    IReadOnlyList<string> Messages);

public sealed record DriverRecoveryPlan(
    DriverRecoveryStatus Status,
    DriverRecoveryFailureReason Failure,
    DriverRecoveryRequest Request,
    DriverDeviceSnapshot? CurrentSnapshot,
    DriverRecoveryAdapterCapabilities? Capabilities,
    DriverRecoveryTransactionData Transaction,
    IReadOnlyList<string> Messages)
{
    public bool CanProceed => Status == DriverRecoveryStatus.Prepared;
}

public sealed record DriverRecoveryVerificationResult(
    bool Verified,
    DriverRecoveryRebootStatus RebootStatus,
    DriverDeviceSnapshot ObservedSnapshot,
    DriverRecoveryFailureReason Failure,
    IReadOnlyList<string> Messages);

public sealed record DriverRecoveryResult(
    DriverRecoveryStatus Status,
    DriverRecoveryOutcome Outcome,
    DriverRecoveryFailureReason Failure,
    DriverRecoveryRebootStatus RebootStatus,
    DriverRecoveryMethod Method,
    DriverRecoveryPlan? Plan,
    DriverRecoveryAdapterResult? AdapterResult,
    DriverRecoveryVerificationResult? Verification,
    DriverRecoveryTransactionData Transaction,
    IReadOnlyList<string> Messages)
{
    public bool RecoveredSuccessfully =>
        Outcome is DriverRecoveryOutcome.Succeeded or DriverRecoveryOutcome.RebootRequired;
}

public interface IRecoveryTransactionGuard
{
    bool TryAcquire(string deviceInstanceId, string transactionId, out IDisposable lease);
}

public sealed class InMemoryRecoveryTransactionGuard : IRecoveryTransactionGuard
{
    public static InMemoryRecoveryTransactionGuard Shared { get; } = new();

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _active =
        new(StringComparer.OrdinalIgnoreCase);

    public bool TryAcquire(string deviceInstanceId, string transactionId, out IDisposable lease)
    {
        if (!_active.TryAdd(deviceInstanceId, transactionId))
        {
            lease = NoopLease.Instance;
            return false;
        }

        lease = new Lease(() => _active.TryRemove(
            new KeyValuePair<string, string>(deviceInstanceId, transactionId)));
        return true;
    }

    private sealed class Lease : IDisposable
    {
        private readonly Action _release;
        private int _disposed;
        public Lease(Action release) => _release = release;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _release();
        }
    }

    private sealed class NoopLease : IDisposable
    {
        public static NoopLease Instance { get; } = new();
        public void Dispose() { }
    }
}
