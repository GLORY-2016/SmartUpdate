using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;

namespace SmartUpdate.Engine.Decision;

public sealed class DriverUpdateDecisionEngine
{
    public const string ContractVersion = "1.0";
    private readonly DriverUpdatePolicy _policy;

    public DriverUpdateDecisionEngine(DriverUpdatePolicy? policy = null) =>
        _policy = policy ?? new DriverUpdatePolicy();

    public DriverUpdateReport Evaluate(DriverMatchingReport matchingReport)
    {
        var evaluations = matchingReport.Results.Select(Evaluate).ToArray();
        var decisions = evaluations.SelectMany(evaluation => evaluation.Decisions).ToArray();
        return new DriverUpdateReport(
            evaluations.Length,
            decisions.Length,
            decisions.GroupBy(decision => decision.State)
                .ToDictionary(group => group.Key, group => group.Count()),
            decisions.Count(decision => decision.Reasons.Any(reason => reason.Rule == "MissingMetadata")),
            evaluations);
    }

    public DriverUpdateEvaluation Evaluate(DriverMatchResult result)
    {
        var installed = result.InstalledDriver.Driver;
        var decisions = result.Candidates
            .Select(match => EvaluateMatch(match, installed))
            .OrderByDescending(decision => Rank(decision))
            .ThenBy(decision => decision.CandidateId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var best = decisions.FirstOrDefault(decision =>
            decision.Compatibility == CompatibilityStatus.Compatible &&
            decision.State is DecisionState.RecommendedUpdate or DecisionState.UpdateAvailable or DecisionState.OptionalUpdate);
        return new DriverUpdateEvaluation(ContractVersion, result, decisions, best,
            best is null && decisions.Length == 0 ? "No candidate was supplied." : null);
    }

    private DriverUpdateDecision EvaluateMatch(DriverMatch match, DriverCandidate? installed)
    {
        var reasons = new List<DriverUpdateReason>();
        if (match.Compatibility == CompatibilityStatus.Incompatible)
        {
            reasons.Add(new("CompatibilityGate", "Blocked", "Candidate is incompatible; version and score cannot override the hard compatibility gate."));
            return Create(match, VersionRelationship.Unknown, DecisionState.Incompatible, UpdateRisk.High, 0, false, reasons,
                "Candidate is incompatible with the current device. Update blocked.");
        }
        if (match.Compatibility == CompatibilityStatus.Unknown)
        {
            reasons.Add(new("CompatibilityGate", "Unknown", "Candidate compatibility cannot be established from the available metadata."));
            return Create(match, VersionRelationship.Unknown, DecisionState.Unknown, UpdateRisk.Unknown, 0, false, reasons,
                "Candidate metadata is insufficient to establish compatibility. No update decision was made.");
        }

        var relationship = DriverVersionComparer.Compare(installed?.Version, match.Candidate.Version);
        var missingMetadata = installed is null || string.IsNullOrWhiteSpace(installed.Version) ||
                              string.IsNullOrWhiteSpace(match.Candidate.Version);
        if (missingMetadata)
            reasons.Add(new("MissingMetadata", "Uncertain", "Installed or candidate version metadata is missing or unparseable."));
        else
            reasons.Add(new("Version", relationship.ToString(), $"Candidate version is {relationship switch
            {
                VersionRelationship.SameVersion => "the same as",
                VersionRelationship.NewerVersion => "newer than",
                VersionRelationship.OlderVersion => "older than",
                _ => "not reliably comparable to"
            }} the installed driver."));

        if (match.Candidate.DateKind == DriverDateKind.LegacyDefault)
            reasons.Add(new("DriverDate", "Ignored", "The legacy Windows date 2006-06-21 is not evidence of age."));
        AddTrustReasons(match.Candidate, reasons);
        if (!string.IsNullOrWhiteSpace(installed?.PackageIdentity) &&
            !string.IsNullOrWhiteSpace(match.Candidate.PackageIdentity))
        {
            reasons.Add(string.Equals(installed.PackageIdentity, match.Candidate.PackageIdentity, StringComparison.OrdinalIgnoreCase)
                ? new("PackageIdentity", "Same", "Candidate and installed driver share the same package identity.")
                : new("PackageIdentity", "Different", "Candidate package identity differs from the installed package."));
        }
        var state = DetermineState(match, relationship, missingMetadata, reasons);
        var risk = DetermineRisk(match, relationship, missingMetadata);
        var eligible = state is DecisionState.UpdateAvailable or DecisionState.RecommendedUpdate or DecisionState.OptionalUpdate;
        var confidence = Math.Clamp(match.Confidence - 0.01 - (missingMetadata ? 0.25 : 0) -
                                    (match.Candidate.Signature == SignatureState.Unknown ? 0.05 : 0), 0, 1);
        return Create(match, relationship, state, risk, confidence, eligible, reasons,
            BuildExplanation(match, relationship, state, reasons));
    }

    private DecisionState DetermineState(DriverMatch match, VersionRelationship relationship,
        bool missingMetadata, IReadOnlyList<DriverUpdateReason> reasons)
    {
        if (missingMetadata || relationship == VersionRelationship.Unknown)
            return DecisionState.Unknown;
        if (relationship == VersionRelationship.SameVersion)
            return DecisionState.NoUpdate;
        if (relationship == VersionRelationship.OlderVersion)
            return DecisionState.Downgrade;
        if (match.Category == MatchCategory.WeakMatch)
            return _policy.AllowWeakMatchRecommendations ? DecisionState.OptionalUpdate : DecisionState.OptionalUpdate;
        var trusted = match.Candidate.Signature == SignatureState.Signed &&
                      (match.Candidate.Whql is WhqlState.Whql or WhqlState.Unknown);
        var recommend = match.Category == MatchCategory.ExactMatch &&
                        match.Score >= _policy.MinimumRecommendationScore &&
                        (!_policy.RecommendExactSignedWhqlUpdates || trusted) &&
                        (match.Candidate.Signature != SignatureState.Unsigned || _policy.AllowUnsignedRecommendations);
        return recommend ? DecisionState.RecommendedUpdate : DecisionState.UpdateAvailable;
    }

    private static UpdateRisk DetermineRisk(DriverMatch match, VersionRelationship relationship, bool missingMetadata)
    {
        if (match.Compatibility != CompatibilityStatus.Compatible) return UpdateRisk.High;
        if (missingMetadata || relationship == VersionRelationship.Unknown) return UpdateRisk.Unknown;
        if (match.Category is MatchCategory.WeakMatch or MatchCategory.CompatibleMatch ||
            match.Candidate.Signature == SignatureState.Unsigned)
            return UpdateRisk.Medium;
        return UpdateRisk.Low;
    }

    private static void AddTrustReasons(DriverCandidate candidate, ICollection<DriverUpdateReason> reasons)
    {
        reasons.Add(candidate.Signature switch
        {
            SignatureState.Signed => new("Signature", "Positive", "Candidate is digitally signed."),
            SignatureState.Unsigned => new("Signature", "Risk", "Candidate is unsigned; recommendation is restricted by policy."),
            _ => new("Signature", "Unknown", "Candidate signature state is unavailable.")
        });
        reasons.Add(candidate.Whql switch
        {
            WhqlState.Whql => new("WHQL", "Positive", "Candidate is WHQL."),
            WhqlState.NotWhql => new("WHQL", "Neutral", "Candidate is not marked WHQL."),
            _ => new("WHQL", "Unknown", "Candidate WHQL state is unavailable.")
        });
    }

    private static DriverUpdateDecision Create(DriverMatch match, VersionRelationship relationship,
        DecisionState state, UpdateRisk risk, double confidence, bool eligible,
        IReadOnlyList<DriverUpdateReason> reasons, string explanation) =>
        new(ContractVersion, match.CandidateId, match.Category, match.Compatibility, relationship, state,
            risk, match.Confidence, confidence, eligible, match.Candidate, reasons, explanation);

    private static string BuildExplanation(DriverMatch match, VersionRelationship relationship,
        DecisionState state, IReadOnlyList<DriverUpdateReason> reasons)
    {
        if (state == DecisionState.NoUpdate)
            return "Exact hardware match, but the candidate version is the same as the installed driver. No update is required.";
        if (state == DecisionState.Downgrade)
            return "Candidate is older than the installed driver. Downgrade is not an update recommendation.";
        if (state == DecisionState.Unknown)
            return "The candidate is compatible, but version metadata is insufficient for a reliable update decision.";
        if (state == DecisionState.RecommendedUpdate)
            return "Exact hardware match. Candidate version is newer. Trust metadata and policy criteria are satisfied.";
        return relationship == VersionRelationship.NewerVersion
            ? "Candidate is newer, but policy does not promote it to a recommended update."
            : "Candidate is compatible, but policy does not promote it to a recommended update.";
    }

    private static int Rank(DriverUpdateDecision decision) => decision.State switch
    {
        DecisionState.RecommendedUpdate => 5,
        DecisionState.UpdateAvailable => 4,
        DecisionState.OptionalUpdate => 3,
        DecisionState.NoUpdate => 2,
        DecisionState.SameVersion => 2,
        _ => 0
    };
}
