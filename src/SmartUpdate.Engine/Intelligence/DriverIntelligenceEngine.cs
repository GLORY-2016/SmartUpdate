using SmartUpdate.Engine.Decision;
using SmartUpdate.Engine.Matching;

namespace SmartUpdate.Engine.Intelligence;

public sealed class DriverIntelligenceEngine
{
    public const string ContractVersion = "1.0";
    private readonly IDriverIntelligenceProvider _provider;
    private readonly IDriverIntelligencePolicy _policy;

    public DriverIntelligenceEngine(
        IDriverIntelligenceProvider? provider = null,
        IDriverIntelligencePolicy? policy = null)
    {
        _provider = provider ?? new EmptyDriverIntelligenceProvider();
        _policy = policy ?? new DriverIntelligencePolicy();
    }

    public DriverIntelligenceReport Evaluate(DriverUpdateReport report) =>
        EvaluateAsync(report).GetAwaiter().GetResult();

    public async Task<DriverIntelligenceReport> EvaluateAsync(
        DriverUpdateReport report, CancellationToken cancellationToken = default)
    {
        var evaluations = new List<DriverIntelligenceEvaluation>();
        foreach (var evaluation in report.Evaluations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            evaluations.Add(await EvaluateAsync(evaluation, cancellationToken).ConfigureAwait(false));
        }

        var decisions = evaluations.SelectMany(evaluation => evaluation.Decisions).ToArray();
        return new DriverIntelligenceReport(ContractVersion, evaluations.Count, decisions.Length,
            decisions.GroupBy(decision => decision.State)
                .ToDictionary(group => group.Key, group => group.Count()),
            decisions.Count(decision => decision.Metadata.IsSecurityFix),
            decisions.Count(decision => decision.State == DriverIntelligenceState.HeldForKnownIssue),
            evaluations);
    }

    public DriverIntelligenceEvaluation Evaluate(DriverUpdateEvaluation evaluation) =>
        EvaluateAsync(evaluation).GetAwaiter().GetResult();

    public async Task<DriverIntelligenceEvaluation> EvaluateAsync(
        DriverUpdateEvaluation evaluation, CancellationToken cancellationToken = default)
    {
        var intelligence = new List<DriverIntelligenceDecision>();
        var warnings = new List<string>();
        foreach (var decision in evaluation.Decisions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DriverIntelligenceProviderResult providerResult;
            try
            {
                providerResult = await _provider.GetMetadataAsync(
                    decision.Candidate, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // Intelligence is advisory. A provider failure must never turn into a
                // recommendation or stop the compatibility/decision pipeline.
                providerResult = new DriverIntelligenceProviderResult(
                    _provider.ProviderName, DriverIntelligenceMetadata.Empty,
                    new[] { $"Provider failed for {decision.CandidateId}: {exception.GetType().Name}." });
            }
            warnings.AddRange(providerResult.Warnings);
            var assessed = _policy.Evaluate(decision, Merge(decision.Candidate, providerResult.Metadata),
                evaluation.MatchResult.Device.Importance,
                evaluation.MatchResult.InstalledDriver.Driver);
            if (providerResult.Warnings.Count > 0 && assessed.Actionable)
            {
                var providerReasons = assessed.Reasons
                    .Append(new DriverIntelligenceReason("ProviderGate", "Unresolved", 0,
                        "Intelligence provider warnings prevent an actionable Phase 5 result."))
                    .ToArray();
                assessed = assessed with
                {
                    State = DriverIntelligenceState.Unresolved,
                    Actionable = false,
                    Reasons = providerReasons,
                    Explanation = "Intelligence evidence was not reliable; no Phase 5 action was produced."
                };
            }
            intelligence.Add(assessed);
        }

        var ordered = intelligence
            .OrderByDescending(decision => decision.Actionable)
            .ThenByDescending(decision => decision.DecisionEligible)
            .ThenByDescending(decision => decision.PriorityScore)
            .ThenBy(decision => decision.Decision.CandidateId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var best = ordered.FirstOrDefault(decision => decision.Actionable);
        return new DriverIntelligenceEvaluation(evaluation, ordered, best,
            warnings.Distinct(StringComparer.Ordinal).ToArray(),
            best is null && ordered.Length == 0 ? "No candidate was supplied." : null);
    }

    private static DriverIntelligenceMetadata Merge(
        DriverCandidate candidate, DriverIntelligenceMetadata provider)
    {
        var candidateMetadata = candidate.IntelligenceMetadata;
        var issues = candidateMetadata.Issues.Count > 0
            ? candidateMetadata.Issues
            : provider.Issues;
        return new DriverIntelligenceMetadata(
            candidateMetadata.IsSecurityFix || provider.IsSecurityFix,
            candidateMetadata.SecuritySeverity != DriverSecuritySeverity.Unknown
                ? candidateMetadata.SecuritySeverity : provider.SecuritySeverity,
            issues,
            candidateMetadata.ReleaseEvidence ?? provider.ReleaseEvidence,
            candidateMetadata.SourceKind != DriverSourceKind.Unknown
                ? candidateMetadata.SourceKind : provider.SourceKind,
            candidateMetadata.IsOem || provider.IsOem,
            candidateMetadata.IsGeneric || provider.IsGeneric)
        {
            StabilityIndicators = candidateMetadata.StabilityIndicators.Count > 0
                ? candidateMetadata.StabilityIndicators : provider.StabilityIndicators,
            ReleaseNotes = candidateMetadata.ReleaseNotes ?? provider.ReleaseNotes
        };
    }
}

public sealed class EmptyDriverIntelligenceProvider : IDriverIntelligenceProvider
{
    public string ProviderName => "None";

    public Task<DriverIntelligenceProviderResult> GetMetadataAsync(
        DriverCandidate candidate, CancellationToken cancellationToken = default) =>
        Task.FromResult(DriverIntelligenceProviderResult.Empty(ProviderName));
}

/// <summary>Deterministic fixture/provider for trusted, pre-collected metadata.</summary>
public sealed class InMemoryDriverIntelligenceProvider : IDriverIntelligenceProvider
{
    private readonly IReadOnlyDictionary<string, DriverIntelligenceMetadata> _metadata;

    public InMemoryDriverIntelligenceProvider(
        IEnumerable<KeyValuePair<string, DriverIntelligenceMetadata>> metadata)
    {
        _metadata = metadata.ToDictionary(pair => pair.Key,
            pair => pair.Value, StringComparer.OrdinalIgnoreCase);
    }

    public string ProviderName => "InMemory";

    public Task<DriverIntelligenceProviderResult> GetMetadataAsync(
        DriverCandidate candidate, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_metadata.TryGetValue(candidate.CandidateId, out var metadata)
            ? new DriverIntelligenceProviderResult(ProviderName, metadata, Array.Empty<string>())
            : DriverIntelligenceProviderResult.Empty(ProviderName));
    }
}
