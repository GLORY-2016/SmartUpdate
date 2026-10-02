using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SmartUpdate.Engine.Applications;
using SmartUpdate.Engine.Installation;
using SmartUpdate.Engine.Intelligence;

namespace SmartUpdate.Engine.Orchestration;

public enum OrchestrationOrder { DriversFirst, ApplicationsFirst }
public enum OrchestrationResultState
{
    Completed, PartiallyCompleted, Failed, Blocked, WaitingForReboot,
    RequiresReboot, Cancelled, TimedOut, Unknown
}

public sealed record OrchestrationPolicy(
    bool AllowConcurrentDriverAndApplicationUpdates = true,
    bool RequireSingleRebootForMultipleUpdates = true,
    TimeSpan? MaxTotalExecutionTime = null,
    bool BlockIfAnyComponentIncompatible = true,
    bool BlockIfAnyComponentUnknown = true,
    bool BlockOnDriverDowngrade = true,
    bool BlockOnApplicationDowngrade = true,
    bool RequireExplicitConfirmForMultiComponentPlan = true,
    OrchestrationOrder PreferredOrder = OrchestrationOrder.DriversFirst,
    bool StopOnFirstFailure = false,
    bool RollbackCompletedComponentsOnFailure = false)
{
    public TimeSpan ExecutionLimit => MaxTotalExecutionTime ?? TimeSpan.FromMinutes(60);
}

public sealed record DriverComponentIntent(
    string IntentId,
    ValidatedDriverPackage Package,
    int Order,
    string Explanation);

public sealed record ApplicationComponentIntent(
    string IntentId,
    ApplicationInstallManifest Manifest,
    ApplicationPackageAcquisitionResult Package,
    ApplicationIntelligenceDecision Intelligence,
    int Order,
    string Explanation);

public sealed record OrchestrationPlan(
    string PlanVersion,
    string PlanId,
    DateTimeOffset CreatedAtUtc,
    OrchestrationPolicy Policy,
    IReadOnlyList<DriverComponentIntent> DriverIntents,
    IReadOnlyList<ApplicationComponentIntent> ApplicationIntents,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> BlockingReasons,
    IReadOnlyList<string> Ordering,
    IReadOnlyDictionary<string, string> EstimatedExecution,
    IReadOnlyDictionary<string, string> Audit,
    string IntegrityHash)
{
    public bool IsBlocked => BlockingReasons.Count > 0;
    public int ComponentCount => DriverIntents.Count + ApplicationIntents.Count;
    public bool RequiresConfirmation => ComponentCount > 1 || ComponentCount > 0;

    public bool ValidateIntegrity()
    {
        var expected = ComputeIntegrityHash(this with { IntegrityHash = string.Empty });
        return string.Equals(expected, IntegrityHash, StringComparison.OrdinalIgnoreCase);
    }

    public static string ComputeIntegrityHash(OrchestrationPlan plan)
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() }
        };
        var json = JsonSerializer.Serialize(plan, options);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
    }
}

public sealed record OrchestrationInput(
    DriverIntelligenceReport DriverReport,
    IReadOnlyList<ValidatedDriverPackage> DriverPackages,
    ApplicationIntelligenceResult ApplicationReport,
    IReadOnlyList<(ApplicationInstallManifest Manifest, ApplicationPackageAcquisitionResult Package)> ApplicationPackages,
    ApplicationDiscoveryResult? ApplicationDiscovery = null);

public sealed record OrchestrationExecutionItem(
    string IntentId,
    bool IsDriver,
    OrchestrationResultState State,
    string? CandidateId,
    IReadOnlyList<string> Messages);

public sealed record OrchestrationResult(
    OrchestrationResultState State,
    string TransactionId,
    IReadOnlyList<OrchestrationExecutionItem> Items,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Audit);

public interface IOrchestrationTransactionGuard
{
    bool TryAcquire(string planId, out IDisposable lease);
}

public sealed class InMemoryOrchestrationTransactionGuard : IOrchestrationTransactionGuard
{
    private readonly HashSet<string> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public bool TryAcquire(string planId, out IDisposable lease)
    {
        lock (_gate)
        {
            if (!_active.Add(planId))
            {
                lease = NoopLease.Instance;
                return false;
            }
        }
        lease = new Lease(_active, _gate, planId);
        return true;
    }

    private sealed class Lease : IDisposable
    {
        private readonly HashSet<string> _active;
        private readonly object _gate;
        private readonly string _planId;
        public Lease(HashSet<string> active, object gate, string planId) =>
            (_active, _gate, _planId) = (active, gate, planId);
        public void Dispose() { lock (_gate) _active.Remove(_planId); }
    }

    private sealed class NoopLease : IDisposable
    {
        public static readonly NoopLease Instance = new();
        public void Dispose() { }
    }
}
