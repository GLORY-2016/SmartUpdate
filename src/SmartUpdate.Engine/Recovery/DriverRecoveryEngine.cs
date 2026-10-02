using SmartUpdate.Engine.Installation;
using SmartUpdate.Engine.Matching;

namespace SmartUpdate.Engine.Recovery;

public sealed class DriverRecoveryEngine
{
    private readonly IWindowsDriverRecoveryAdapter _adapter;
    private readonly IDeviceStateProvider _deviceStateProvider;
    private readonly IRecoveryAuthorization _authorization;
    private readonly IRecoveryEnvironment _environment;
    private readonly IRecoveryTransactionGuard _guard;
    private readonly DriverRecoveryDecisionEngine _decisionEngine;
    private readonly TimeSpan _defaultTimeout;

    public DriverRecoveryEngine(
        IWindowsDriverRecoveryAdapter adapter,
        IDeviceStateProvider deviceStateProvider,
        IRecoveryAuthorization? authorization = null,
        IRecoveryEnvironment? environment = null,
        IRecoveryTransactionGuard? guard = null,
        DriverRecoveryDecisionEngine? decisionEngine = null,
        TimeSpan? defaultTimeout = null)
    {
        _adapter = adapter;
        _deviceStateProvider = deviceStateProvider;
        _authorization = authorization ?? new ExplicitRecoveryAuthorization();
        _environment = environment ?? new WindowsRecoveryEnvironment();
        _guard = guard ?? InMemoryRecoveryTransactionGuard.Shared;
        _decisionEngine = decisionEngine ?? new DriverRecoveryDecisionEngine();
        _defaultTimeout = defaultTimeout ?? TimeSpan.FromMinutes(5);
    }

    public DriverRecoveryEngine(
        IDeviceStateProvider deviceStateProvider,
        IWindowsDriverRecoveryAdapter adapter,
        IRecoveryAuthorization? authorization = null,
        IRecoveryEnvironment? environment = null,
        IRecoveryTransactionGuard? guard = null)
        : this(adapter, deviceStateProvider, authorization, environment, guard) { }

    public DriverRecoveryEngine(
        IWindowsDriverRecoveryAdapter adapter,
        IDeviceStateProvider deviceStateProvider,
        IRecoveryAuthorization? authorization,
        IInstallationEnvironment installationEnvironment,
        IRecoveryTransactionGuard? guard = null)
        : this(adapter, deviceStateProvider, authorization,
            new InstallationEnvironmentAdapter(installationEnvironment), guard) { }

    public async Task<DriverRecoveryPlan> PrepareAsync(
        DriverRecoveryRequest request, CancellationToken cancellationToken = default)
    {
        var transaction = CreateTransaction(request);
        var messages = new List<string>();
        var authorization = _authorization.Authorize(request);
        if (!authorization.Authorized)
            return BlockedPlan(request, transaction, DriverRecoveryFailureReason.NotAuthorized,
                authorization.Message, messages);

        var decision = _decisionEngine.Evaluate(request);
        if (!decision.CanProceed)
            return BlockedPlan(request, transaction, decision.Failure, decision.Message, messages);

        if (!_environment.IsWindows)
            return BlockedPlan(request, transaction, DriverRecoveryFailureReason.UnsupportedPlatform,
                "Driver recovery is only supported on Windows.", messages);
        if (!_environment.IsElevated)
            return BlockedPlan(request, transaction, DriverRecoveryFailureReason.NotElevated,
                "Driver recovery requires elevated privileges.", messages);

        if (request.Timeout <= TimeSpan.Zero && request.Timeout != Timeout.InfiniteTimeSpan)
            return BlockedPlan(request, transaction, DriverRecoveryFailureReason.InvalidRequest,
                "Recovery timeout must be positive or infinite.", messages);

        using var preflightTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (request.Timeout != Timeout.InfiniteTimeSpan)
            preflightTimeout.CancelAfter(request.Timeout > TimeSpan.Zero
                ? request.Timeout : _defaultTimeout);
        var preflightToken = preflightTimeout.Token;

        DriverRecoveryAdapterCapabilities capabilities;
        try
        {
            capabilities = await _adapter.GetCapabilitiesAsync(request.Device!, preflightToken)
                .ConfigureAwait(false);
        }
        catch (PlatformNotSupportedException exception)
        {
            return BlockedPlan(request, transaction, DriverRecoveryFailureReason.RollbackUnavailable,
                exception.Message, messages, DriverRecoveryStatus.RollbackUnavailable);
        }
        catch (OperationCanceledException)
        {
            var timedOut = !cancellationToken.IsCancellationRequested;
            return BlockedPlan(request, transaction,
                timedOut ? DriverRecoveryFailureReason.TimedOut : DriverRecoveryFailureReason.Cancelled,
                timedOut ? "Recovery preflight timed out." : "Recovery preflight was cancelled.",
                messages, timedOut ? DriverRecoveryStatus.TimedOut : DriverRecoveryStatus.Cancelled);
        }

        if (!capabilities.RollbackSupported)
            return BlockedPlan(request, transaction, DriverRecoveryFailureReason.RollbackUnavailable,
                capabilities.Messages.FirstOrDefault() ??
                "No reliable supported Windows rollback mechanism is available.", messages,
                DriverRecoveryStatus.RollbackUnavailable, capabilities);

        DriverDeviceSnapshot current;
        try
        {
            current = await _deviceStateProvider.GetCurrentSnapshotAsync(
                request.Device!, preflightToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var timedOut = !cancellationToken.IsCancellationRequested;
            return BlockedPlan(request, transaction,
                timedOut ? DriverRecoveryFailureReason.TimedOut : DriverRecoveryFailureReason.Cancelled,
                timedOut ? "Recovery preflight timed out." : "Recovery preflight was cancelled.",
                messages, timedOut ? DriverRecoveryStatus.TimedOut : DriverRecoveryStatus.Cancelled,
                capabilities);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException)
        {
            return BlockedPlan(request, transaction, DriverRecoveryFailureReason.DeviceNotFound,
                $"The device could not be read during recovery preflight: {exception.Message}",
                messages, DriverRecoveryStatus.Blocked, capabilities);
        }
        messages.Add("Captured the real device state before recovery.");
        if (!string.Equals(current.DeviceInstanceId, request.Device.DeviceInstanceId,
                StringComparison.OrdinalIgnoreCase))
            return BlockedPlan(request, transaction, DriverRecoveryFailureReason.DeviceNotFound,
                "Device state recheck returned a different device.", messages,
                DriverRecoveryStatus.Blocked, capabilities, current);

        if (request.ExpectedCurrentState is not null &&
            !RecoverySnapshotComparer.Equals(request.ExpectedCurrentState, current))
            return BlockedPlan(request, transaction, DriverRecoveryFailureReason.StateChanged,
                "Device state changed after the recovery request was created.", messages,
                DriverRecoveryStatus.Blocked, capabilities, current);

        messages.AddRange(capabilities.Messages);
        messages.Add("Recovery preflight completed; the previous state is preserved in the transaction.");
        return new DriverRecoveryPlan(DriverRecoveryStatus.Prepared, DriverRecoveryFailureReason.None,
            request, current, capabilities, transaction with
            {
                PreRecoveryState = current,
                Status = DriverRecoveryStatus.Prepared,
                Messages = messages.ToArray()
            }, messages);
    }

    public async Task<DriverRecoveryResult> RecoverAsync(
        DriverRecoveryRequest request, CancellationToken cancellationToken = default)
    {
        var transactionId = string.IsNullOrWhiteSpace(request.SourceTransactionId)
            ? Guid.NewGuid().ToString("N")
            : request.SourceTransactionId!;
        if (!_guard.TryAcquire(request.Device?.DeviceInstanceId ?? string.Empty, transactionId, out var lease))
        {
            var transaction = CreateTransaction(request, transactionId);
            return Result(null, transaction, DriverRecoveryStatus.Blocked,
                DriverRecoveryOutcome.Blocked, DriverRecoveryFailureReason.Busy,
                DriverRecoveryRebootStatus.Unknown, null, null,
                "Another recovery transaction is active for this device.");
        }

        using (lease)
        {
            DriverRecoveryPlan plan;
            try
            {
                plan = await PrepareAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                var cancelled = CreateTransaction(request, transactionId);
                return Result(null, cancelled, DriverRecoveryStatus.Cancelled,
                    DriverRecoveryOutcome.Cancelled, DriverRecoveryFailureReason.Cancelled,
                    DriverRecoveryRebootStatus.Unknown, null, null,
                    "Recovery preflight was cancelled.");
            }
            if (!plan.CanProceed)
                return Result(plan, plan.Transaction, plan.Status, ToOutcome(plan.Status),
                    plan.Failure, DriverRecoveryRebootStatus.Unknown, null, null,
                    plan.Messages.ToArray());

            var messages = plan.Messages.ToList();
            var transaction = plan.Transaction with
            {
                Status = DriverRecoveryStatus.Recovering,
                Messages = messages.ToArray()
            };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (request.Timeout != Timeout.InfiniteTimeSpan)
                timeout.CancelAfter(request.Timeout > TimeSpan.Zero ? request.Timeout : _defaultTimeout);

            DriverRecoveryAdapterResult adapterResult;
            try
            {
                messages.Add("Invoking the supported rollback adapter; no reinstall fallback is permitted.");
                adapterResult = await _adapter.RecoverAsync(request.Device!, request.Method,
                    plan.CurrentSnapshot!, request.PreviousState!, timeout.Token).ConfigureAwait(false);
                messages.AddRange(adapterResult.Messages);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return Result(plan, transaction with { Status = DriverRecoveryStatus.Cancelled },
                    DriverRecoveryStatus.Cancelled, DriverRecoveryOutcome.Cancelled,
                    DriverRecoveryFailureReason.Cancelled, DriverRecoveryRebootStatus.Unknown,
                    null, null, "Driver rollback was cancelled.");
            }
            catch (OperationCanceledException)
            {
                return Result(plan, transaction with { Status = DriverRecoveryStatus.TimedOut },
                    DriverRecoveryStatus.TimedOut, DriverRecoveryOutcome.TimedOut,
                    DriverRecoveryFailureReason.TimedOut, DriverRecoveryRebootStatus.Unknown,
                    null, null, "Driver rollback timed out.");
            }
            catch (PlatformNotSupportedException exception)
            {
                return Result(plan, transaction with { Status = DriverRecoveryStatus.RollbackUnavailable },
                    DriverRecoveryStatus.RollbackUnavailable, DriverRecoveryOutcome.RollbackUnavailable,
                    DriverRecoveryFailureReason.RollbackUnavailable, DriverRecoveryRebootStatus.Unknown,
                    null, null, exception.Message);
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException)
            {
                return Result(plan, transaction with { Status = DriverRecoveryStatus.Failed },
                    DriverRecoveryStatus.Failed, DriverRecoveryOutcome.Failed,
                    DriverRecoveryFailureReason.AdapterFailed, DriverRecoveryRebootStatus.Unknown,
                    null, null, $"Rollback adapter failed: {exception.Message}");
            }

            if (adapterResult.Status == DriverRecoveryAdapterStatus.Unavailable)
                return Result(plan, transaction with { Status = DriverRecoveryStatus.RollbackUnavailable },
                    DriverRecoveryStatus.RollbackUnavailable, DriverRecoveryOutcome.RollbackUnavailable,
                    DriverRecoveryFailureReason.RollbackUnavailable, DriverRecoveryRebootStatus.Unknown,
                    adapterResult, null, messages.ToArray());
            if (adapterResult.Status == DriverRecoveryAdapterStatus.Cancelled)
                return Result(plan, transaction with { Status = DriverRecoveryStatus.Cancelled },
                    DriverRecoveryStatus.Cancelled, DriverRecoveryOutcome.Cancelled,
                    DriverRecoveryFailureReason.Cancelled, DriverRecoveryRebootStatus.Unknown,
                    adapterResult, null, messages.ToArray());
            if (adapterResult.Status == DriverRecoveryAdapterStatus.TimedOut)
                return Result(plan, transaction with { Status = DriverRecoveryStatus.TimedOut },
                    DriverRecoveryStatus.TimedOut, DriverRecoveryOutcome.TimedOut,
                    DriverRecoveryFailureReason.TimedOut, DriverRecoveryRebootStatus.Unknown,
                    adapterResult, null, messages.ToArray());
            if (adapterResult.Status == DriverRecoveryAdapterStatus.Failed)
                return Result(plan, transaction with { Status = DriverRecoveryStatus.Failed },
                    DriverRecoveryStatus.Failed, DriverRecoveryOutcome.Failed,
                    adapterResult.Failure == DriverRecoveryFailureReason.None
                        ? DriverRecoveryFailureReason.AdapterFailed : adapterResult.Failure,
                    DriverRecoveryRebootStatus.Unknown, adapterResult, null, messages.ToArray());

            DriverDeviceSnapshot postSnapshot;
            try
            {
                messages.Add("Rechecking the real device after rollback.");
                postSnapshot = await _deviceStateProvider.GetCurrentSnapshotAsync(
                    request.Device!, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return Result(plan, transaction with { Status = DriverRecoveryStatus.Cancelled },
                    DriverRecoveryStatus.Cancelled, DriverRecoveryOutcome.Cancelled,
                    DriverRecoveryFailureReason.Cancelled, DriverRecoveryRebootStatus.Unknown,
                    adapterResult, null, "Post-recovery verification was cancelled.");
            }
            catch (OperationCanceledException)
            {
                return Result(plan, transaction with { Status = DriverRecoveryStatus.TimedOut },
                    DriverRecoveryStatus.TimedOut, DriverRecoveryOutcome.TimedOut,
                    DriverRecoveryFailureReason.TimedOut, DriverRecoveryRebootStatus.Unknown,
                    adapterResult, null, "Post-recovery verification timed out.");
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException)
            {
                return Result(plan, transaction with { Status = DriverRecoveryStatus.Failed },
                    DriverRecoveryStatus.Failed, DriverRecoveryOutcome.Failed,
                    DriverRecoveryFailureReason.VerificationFailed,
                    DriverRecoveryRebootStatus.Unknown, adapterResult, null,
                    $"Post-recovery device verification failed: {exception.Message}");
            }

            var reboot = adapterResult.RebootRequired
                ? DriverRecoveryRebootStatus.Required
                : DriverRecoveryRebootStatus.NotRequired;
            var verificationMessages = new List<string>();
            DriverRecoveryVerificationResult verification;
            if (!string.Equals(postSnapshot.DeviceInstanceId, request.Device!.DeviceInstanceId,
                    StringComparison.OrdinalIgnoreCase))
            {
                verificationMessages.Add("Post-recovery state belongs to a different device.");
                verification = new(false, DriverRecoveryRebootStatus.Unknown, postSnapshot,
                    DriverRecoveryFailureReason.DeviceNotFound, verificationMessages);
            }
            else if (!RecoverySnapshotComparer.Equals(request.PreviousState!, postSnapshot))
            {
                verificationMessages.Add("Post-recovery device state does not match the preserved previous state.");
                verification = new(false, reboot, postSnapshot,
                    DriverRecoveryFailureReason.VerificationFailed, verificationMessages);
            }
            else
            {
                verificationMessages.Add("Post-recovery real-device state matches the preserved previous state.");
                verification = new(true, reboot, postSnapshot, DriverRecoveryFailureReason.None,
                    verificationMessages);
            }
            messages.AddRange(verificationMessages);
            var finalStatus = verification.Verified && reboot == DriverRecoveryRebootStatus.Required
                ? DriverRecoveryStatus.RebootRequired
                : verification.Verified ? DriverRecoveryStatus.Succeeded : DriverRecoveryStatus.Failed;
            var finalOutcome = finalStatus == DriverRecoveryStatus.RebootRequired
                ? DriverRecoveryOutcome.RebootRequired
                : finalStatus == DriverRecoveryStatus.Succeeded
                    ? DriverRecoveryOutcome.Succeeded : DriverRecoveryOutcome.Failed;
            var failure = verification.Verified ? DriverRecoveryFailureReason.None :
                verification.Failure;
            return Result(plan, transaction with { Status = finalStatus },
                finalStatus, finalOutcome, failure, reboot, adapterResult, verification,
                messages.ToArray(), postSnapshot);
        }
    }

    public Task<DriverRecoveryResult> RollbackAsync(
        DriverRecoveryRequest request, CancellationToken cancellationToken = default) =>
        RecoverAsync(request, cancellationToken);

    private static DriverRecoveryTransactionData CreateTransaction(
        DriverRecoveryRequest request, string? transactionId = null) =>
        new(transactionId ?? Guid.NewGuid().ToString("N"), request.Device?.DeviceInstanceId ?? string.Empty,
            request.Method, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null,
            request.PreviousState, null, null, DriverRecoveryStatus.Blocked,
            DriverRecoveryFailureReason.None, Array.Empty<string>());

    private static DriverRecoveryPlan BlockedPlan(
        DriverRecoveryRequest request, DriverRecoveryTransactionData transaction,
        DriverRecoveryFailureReason failure, string message, List<string> messages,
        DriverRecoveryStatus status = DriverRecoveryStatus.Blocked,
        DriverRecoveryAdapterCapabilities? capabilities = null,
        DriverDeviceSnapshot? current = null)
    {
        messages.Add(message);
        return new DriverRecoveryPlan(status, failure, request, current, capabilities,
            transaction with { Status = status, Failure = failure, CompletedAtUtc = DateTimeOffset.UtcNow,
                Messages = messages.ToArray() }, messages);
    }

    private static DriverRecoveryResult Result(
        DriverRecoveryPlan? plan,
        DriverRecoveryTransactionData transaction,
        DriverRecoveryStatus status,
        DriverRecoveryOutcome outcome,
        DriverRecoveryFailureReason failure,
        DriverRecoveryRebootStatus reboot,
        DriverRecoveryAdapterResult? adapter,
        DriverRecoveryVerificationResult? verification,
        params object[] messageParts)
    {
        var messages = messageParts.SelectMany(part => part switch
        {
            string text => new[] { text },
            IEnumerable<string> many => many,
            _ => Array.Empty<string>()
        }).ToArray();
        var completed = transaction with
        {
            Status = status,
            Failure = failure,
            CompletedAtUtc = DateTimeOffset.UtcNow,
            PostRecoveryState = verification?.ObservedSnapshot,
            Messages = transaction.Messages.Concat(messages).ToArray()
        };
        return new DriverRecoveryResult(status, outcome, failure, reboot,
            plan?.Request.Method ?? DriverRecoveryMethod.Rollback, plan, adapter, verification,
            completed, completed.Messages);
    }

    private static DriverRecoveryOutcome ToOutcome(DriverRecoveryStatus status) => status switch
    {
        DriverRecoveryStatus.Succeeded => DriverRecoveryOutcome.Succeeded,
        DriverRecoveryStatus.RebootRequired => DriverRecoveryOutcome.RebootRequired,
        DriverRecoveryStatus.RollbackUnavailable => DriverRecoveryOutcome.RollbackUnavailable,
        DriverRecoveryStatus.Cancelled => DriverRecoveryOutcome.Cancelled,
        DriverRecoveryStatus.TimedOut => DriverRecoveryOutcome.TimedOut,
        DriverRecoveryStatus.Failed => DriverRecoveryOutcome.Failed,
        _ => DriverRecoveryOutcome.Blocked
    };
}

public static class RecoverySnapshotComparer
{
    public static bool Equals(DriverDeviceSnapshot expected, DriverDeviceSnapshot actual) =>
        string.Equals(expected.DeviceInstanceId, actual.DeviceInstanceId, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(expected.Driver.Provider, actual.Driver.Provider, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(expected.Driver.Version, actual.Driver.Version, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(expected.Driver.InfName, actual.Driver.InfName, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(expected.Driver.PackageIdentity, actual.Driver.PackageIdentity, StringComparison.OrdinalIgnoreCase) &&
        expected.Driver.Signature == actual.Driver.Signature &&
        expected.Driver.Whql == actual.Driver.Whql;
}
