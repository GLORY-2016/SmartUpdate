using SmartUpdate.Engine.Installation;

namespace SmartUpdate.Engine.Recovery;

public sealed class DriverRecoveryDecisionEngine
{
    public DriverRecoveryDecision Evaluate(DriverRecoveryRequest request)
    {
        if (request.Device is null || string.IsNullOrWhiteSpace(request.Device.DeviceInstanceId))
            return Block(request, DriverRecoveryFailureReason.InvalidRequest,
                "A device identity is required.");

        if (request.Method != DriverRecoveryMethod.Rollback)
            return Block(request, DriverRecoveryFailureReason.MethodNotSupported,
                $"{request.Method} is not rollback and is not a supported recovery method.");

        if (request.PreviousState is null)
            return Block(request, DriverRecoveryFailureReason.PreviousStateUnavailable,
                "A preserved previous driver state is required for rollback.");

        if (!string.Equals(request.Device.DeviceInstanceId,
                request.PreviousState.DeviceInstanceId, StringComparison.OrdinalIgnoreCase))
            return Block(request, DriverRecoveryFailureReason.InvalidRequest,
                "The previous state belongs to a different device.");

        if (request.ExpectedCurrentState is not null &&
            !string.Equals(request.Device.DeviceInstanceId,
                request.ExpectedCurrentState.DeviceInstanceId, StringComparison.OrdinalIgnoreCase))
            return Block(request, DriverRecoveryFailureReason.InvalidRequest,
                "The expected current state belongs to a different device.");

        if (request.PreviousState.Driver == DriverSnapshot.Unknown)
            return Block(request, DriverRecoveryFailureReason.PreviousStateUnavailable,
                "The preserved previous driver state is not sufficient for rollback.");

        return new DriverRecoveryDecision(
            DriverRecoveryDecisionStatus.Allowed, DriverRecoveryFailureReason.None,
            "Rollback is eligible for deterministic preflight.", request.Method);
    }

    public DriverRecoveryDecision Evaluate(
        DriverRecoveryRequest request,
        DriverRecoveryAdapterCapabilities capabilities)
    {
        var decision = Evaluate(request);
        if (!decision.CanProceed)
            return decision;
        return capabilities.RollbackSupported
            ? decision
            : Block(request, DriverRecoveryFailureReason.RollbackUnavailable,
                "No reliable supported Windows rollback mechanism is available.");
    }

    private static DriverRecoveryDecision Block(
        DriverRecoveryRequest request, DriverRecoveryFailureReason failure, string message) =>
        new(DriverRecoveryDecisionStatus.Blocked, failure, message, request.Method);
}
