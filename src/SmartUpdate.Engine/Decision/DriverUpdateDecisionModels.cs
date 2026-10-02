using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;

namespace SmartUpdate.Engine.Decision;

public enum VersionRelationship { SameVersion, NewerVersion, OlderVersion, Unknown }
public enum DecisionState { NoUpdate, SameVersion, OlderVersion, NewerVersion, UpdateAvailable, RecommendedUpdate, OptionalUpdate, Downgrade, Incompatible, Unknown }
public enum UpdateRisk { Low, Medium, High, Unknown }

public sealed record DriverUpdatePolicy(
    bool RecommendExactSignedWhqlUpdates = true,
    bool AllowWeakMatchRecommendations = false,
    bool AllowUnsignedRecommendations = false,
    bool AllowDowngrade = false,
    bool RequireVersionForRecommendation = true,
    int MinimumRecommendationScore = 50);

public sealed record DriverUpdateReason(string Rule, string Result, string Explanation);

public sealed record DriverUpdateDecision(
    string ContractVersion,
    string CandidateId,
    MatchCategory MatchCategory,
    CompatibilityStatus Compatibility,
    VersionRelationship VersionRelationship,
    DecisionState State,
    UpdateRisk Risk,
    double MatchConfidence,
    double DecisionConfidence,
    bool EligibleForUpdateConsideration,
    DriverCandidate Candidate,
    IReadOnlyList<DriverUpdateReason> Reasons,
    string Explanation);

public sealed record DriverUpdateEvaluation(
    string ContractVersion,
    DriverMatchResult MatchResult,
    IReadOnlyList<DriverUpdateDecision> Decisions,
    DriverUpdateDecision? BestDecision,
    string? Reason);

public sealed record DriverUpdateReport(
    int DevicesEvaluated,
    int CandidatesEvaluated,
    IReadOnlyDictionary<DecisionState, int> DecisionsByState,
    int DecisionsAffectedByMissingMetadata,
    IReadOnlyList<DriverUpdateEvaluation> Evaluations);
