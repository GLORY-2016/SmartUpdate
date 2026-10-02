using SmartUpdate.Engine.Decision;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;

namespace SmartUpdate.Engine.Intelligence;

/// <summary>Security significance supplied by an official, trusted metadata source.</summary>
public enum DriverSecuritySeverity { None, Low, Moderate, High, Critical, Unknown }

/// <summary>Release channel evidence. Unknown is intentionally not treated as stable.</summary>
public enum DriverReleaseChannel { Unknown, Stable, Preview, Beta, Experimental }

/// <summary>How a candidate is identified by its publisher/source.</summary>
public enum DriverSourceKind { Unknown, Oem, Generic, Microsoft, WindowsUpdate, Installed }

public enum DriverIntelligenceState
{
    NotEligible,
    Unresolved,
    HeldForKnownIssue,
    Prioritized,
    Deprioritized,
    Eligible
}

public enum DriverUpdateValue { None, Low, Medium, High, Critical, Unknown }
public enum DriverIntelligenceRisk { Low, Medium, High, Unknown }
public enum RecommendationPriority { None, Low, Medium, High, Critical }
public enum IntelligenceConfidence { Low, Medium, High, Unknown }

public sealed record DriverKnownIssue(
    string Id,
    string Description,
    bool BlocksRecommendation = true);

public sealed record DriverReleaseEvidence(
    DriverReleaseChannel Channel = DriverReleaseChannel.Unknown,
    bool IsStable = false,
    DateTimeOffset? ReleasedAtUtc = null,
    double? StabilityScore = null,
    string? Evidence = null);

/// <summary>
/// Small, provider-neutral metadata contract. It contains facts only; policy remains in
/// <see cref="DriverIntelligencePolicy"/>.
/// </summary>
public sealed record DriverIntelligenceMetadata(
    bool IsSecurityFix = false,
    DriverSecuritySeverity SecuritySeverity = DriverSecuritySeverity.Unknown,
    IReadOnlyList<DriverKnownIssue>? KnownIssues = null,
    DriverReleaseEvidence? ReleaseEvidence = null,
    DriverSourceKind SourceKind = DriverSourceKind.Unknown,
    bool IsOem = false,
    bool IsGeneric = false)
{
    public static DriverIntelligenceMetadata Empty { get; } = new();

    public IReadOnlyList<DriverKnownIssue> Issues =>
        KnownIssues ?? Array.Empty<DriverKnownIssue>();

    public bool IsSecurityUpdate => IsSecurityFix;

    public IReadOnlyList<string> KnownIssueIds =>
        Issues.Select(issue => issue.Id).ToArray();

    public IReadOnlyList<string> StabilityIndicators { get; init; } = Array.Empty<string>();
    public string? ReleaseNotes { get; init; }
}

public sealed record DriverIntelligenceReason(
    string Rule,
    string Result,
    int Weight,
    string Explanation);

public sealed record DriverIntelligenceProviderResult(
    string ProviderName,
    DriverIntelligenceMetadata Metadata,
    IReadOnlyList<string> Warnings)
{
    public static DriverIntelligenceProviderResult Empty(string providerName) =>
        new(providerName, DriverIntelligenceMetadata.Empty, Array.Empty<string>());
}

public sealed record DriverIntelligenceDecision(
    string ContractVersion,
    DriverUpdateDecision Decision,
    DriverIntelligenceState State,
    int PriorityScore,
    bool DecisionEligible,
    bool Actionable,
    DriverUpdateValue UpdateValue,
    DriverIntelligenceRisk RiskLevel,
    DeviceImportance Importance,
    RecommendationPriority RecommendationPriority,
    IntelligenceConfidence Confidence,
    DriverIntelligenceMetadata Metadata,
    IReadOnlyList<DriverIntelligenceReason> Reasons,
    string Explanation)
{
    public IReadOnlyList<DriverIntelligenceReason> Evidence => Reasons;
}

public sealed record DriverIntelligenceEvaluation(
    DriverUpdateEvaluation DecisionEvaluation,
    IReadOnlyList<DriverIntelligenceDecision> Decisions,
    DriverIntelligenceDecision? BestDecision,
    IReadOnlyList<string> Warnings,
    string? Reason);

public sealed record DriverIntelligenceReport(
    string ContractVersion,
    int DevicesEvaluated,
    int CandidatesEvaluated,
    IReadOnlyDictionary<DriverIntelligenceState, int> DecisionsByState,
    int SecurityFixes,
    int HeldForKnownIssues,
    IReadOnlyList<DriverIntelligenceEvaluation> Evaluations)
{
    public static DriverIntelligenceReport Empty { get; } = new(
        DriverIntelligenceEngine.ContractVersion, 0, 0,
        new Dictionary<DriverIntelligenceState, int>(), 0, 0,
        Array.Empty<DriverIntelligenceEvaluation>());
}

public interface IDriverIntelligenceProvider
{
    string ProviderName { get; }

    Task<DriverIntelligenceProviderResult> GetMetadataAsync(
        DriverCandidate candidate, CancellationToken cancellationToken = default);
}

public interface IDriverIntelligencePolicy
{
    DriverIntelligenceDecision Evaluate(
        DriverUpdateDecision decision, DriverIntelligenceMetadata metadata,
        DeviceImportance? importance = null, DriverCandidate? installed = null);
}
