using SmartUpdate.Engine.Decision;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;

namespace SmartUpdate.Engine.Intelligence;

/// <summary>
/// Conservative, deterministic Phase 5 policy. It ranks eligible decisions but never
/// replaces Matching compatibility or Decision eligibility.
/// </summary>
public sealed record DriverIntelligencePolicyOptions(
    int SecurityFixWeight = 100,
    int CriticalSecurityWeight = 25,
    int HighSecurityWeight = 15,
    int StableReleaseWeight = 10,
    int PreviewReleaseWeight = -15,
    int OemWeight = 5,
    int GenericWeight = -5);

public sealed class DriverIntelligencePolicy : IDriverIntelligencePolicy
{
    public const string ContractVersion = "1.0";
    private readonly DriverIntelligencePolicyOptions _options;

    public DriverIntelligencePolicy(DriverIntelligencePolicyOptions? options = null) =>
        _options = options ?? new DriverIntelligencePolicyOptions();

    public DriverIntelligenceDecision Evaluate(
        DriverUpdateDecision decision, DriverIntelligenceMetadata metadata,
        DeviceImportance? importance = null, DriverCandidate? installed = null)
    {
        var reasons = new List<DriverIntelligenceReason>();
        var score = 0;
        var deviceImportance = importance ?? DeviceImportance.Informational;
        reasons.Add(new("DeviceImportance", deviceImportance.ToString(), ImportanceWeight(deviceImportance),
            importance is null
                ? "Device importance was not available; no importance uplift was applied."
                : $"Device importance is {deviceImportance}."));

        // These are hard safety gates. Intelligence cannot make an incompatible or
        // ineligible Phase 3 decision actionable.
        if (decision.Compatibility != CompatibilityStatus.Compatible)
        {
            reasons.Add(new("CompatibilityGate", "Blocked", 0,
                "Matching compatibility is authoritative; intelligence cannot override it."));
            return Create(decision, DriverIntelligenceState.NotEligible, 0, false, metadata, deviceImportance, reasons,
                "Candidate is not compatible. Phase 5 did not override the matching gate.");
        }

        if (!decision.EligibleForUpdateConsideration)
        {
            reasons.Add(new("DecisionEligibilityGate", "Blocked", 0,
                "Decision eligibility is authoritative; intelligence cannot make this candidate eligible."));
            return Create(decision, DriverIntelligenceState.NotEligible, 0, false, metadata, deviceImportance, reasons,
                "Phase 3 did not mark this candidate eligible for update consideration.");
        }

        var relationship = decision.VersionRelationship;
        reasons.Add(new("VersionRelationship", relationship.ToString(), relationship == VersionRelationship.NewerVersion ? 10 : 0,
            $"Candidate version relationship is {relationship}; unknown versions are not inferred."));
        AddDriverAgeEvidence(installed, reasons);
        AddTrustEvidence(decision.Candidate, reasons);
        if (decision.Candidate.PublishedDate is { } published)
            reasons.Add(new("ReleaseDate", "Known", 0, $"Candidate release date is {published:yyyy-MM-dd}."));
        else
            reasons.Add(new("ReleaseDate", "Unknown", 0, "Candidate release date is unavailable."));
        if (metadata.StabilityIndicators.Count > 0)
            reasons.Add(new("Stability", "Positive", 10,
                $"Structured stability evidence: {string.Join(", ", metadata.StabilityIndicators)}."));
        else
            reasons.Add(new("Stability", "Unknown", 0, "No structured stability evidence was supplied."));

        if (metadata.IsSecurityFix)
        {
            score += _options.SecurityFixWeight;
            reasons.Add(new("SecurityFix", "Positive", _options.SecurityFixWeight,
                $"Candidate is identified as a {metadata.SecuritySeverity} security fix and is prioritized."));
            if (metadata.SecuritySeverity is DriverSecuritySeverity.Critical)
            {
                score += _options.CriticalSecurityWeight;
                reasons.Add(new("SecuritySeverity", "Critical", _options.CriticalSecurityWeight,
                    "Critical security severity increases priority only; it does not bypass safety gates."));
            }
            else if (metadata.SecuritySeverity is DriverSecuritySeverity.High)
            {
                score += _options.HighSecurityWeight;
                reasons.Add(new("SecuritySeverity", "High", _options.HighSecurityWeight,
                    "High security severity increases priority only; it does not bypass safety gates."));
            }
        }
        else
        {
            reasons.Add(new("SecurityFix", "None", 0,
                "No security-fix evidence was supplied."));
        }

        if (metadata.Issues.Count > 0)
        {
            foreach (var issue in metadata.Issues.OrderBy(issue => issue.Id, StringComparer.Ordinal))
                reasons.Add(new("KnownIssue", "Blocked", 0,
                    $"Known issue {issue.Id}: {issue.Description}"));
            if (metadata.Issues.Any(issue => issue.BlocksRecommendation))
                return Create(decision, DriverIntelligenceState.HeldForKnownIssue, score, false,
                    metadata, deviceImportance, reasons,
                    "Candidate is held because trusted metadata reports a known issue.");
        }

        if (metadata.ReleaseEvidence is { } release)
        {
            if (release.IsStable || release.Channel == DriverReleaseChannel.Stable ||
                release.StabilityScore is >= 0.75 and <= 1.0)
            {
                score += _options.StableReleaseWeight;
                reasons.Add(new("ReleaseStability", "Positive", _options.StableReleaseWeight,
                    "Release evidence identifies this candidate as stable."));
            }
            else if (release.Channel is DriverReleaseChannel.Preview or DriverReleaseChannel.Beta
                     or DriverReleaseChannel.Experimental ||
                     release.StabilityScore is >= 0 and < 0.4)
            {
                score += _options.PreviewReleaseWeight;
                reasons.Add(new("ReleaseStability", "Risk", _options.PreviewReleaseWeight,
                    "Release evidence identifies this candidate as preview or experimental."));
            }
            else
            {
                reasons.Add(new("ReleaseStability", "Unknown", 0,
                    "Release channel is not known to be stable."));
            }
        }
        else
        {
            reasons.Add(new("ReleaseStability", "Unknown", 0,
                "No release or stability evidence was supplied."));
        }

        if (metadata.IsOem || metadata.SourceKind == DriverSourceKind.Oem)
        {
            score += _options.OemWeight;
            reasons.Add(new("PublisherKind", "OEM", _options.OemWeight,
                "Candidate is identified as an OEM driver for this device."));
        }
        else if (metadata.IsGeneric || metadata.SourceKind == DriverSourceKind.Generic)
        {
            score += _options.GenericWeight;
            reasons.Add(new("PublisherKind", "Generic", _options.GenericWeight,
                "Candidate is identified as generic; OEM evidence is preferred when otherwise equal."));
        }
        else
        {
            reasons.Add(new("PublisherKind", "Unknown", 0,
                "OEM or generic publisher classification is unavailable."));
        }

        score += ImportanceWeight(deviceImportance);
        if (relationship == VersionRelationship.NewerVersion) score += 10;
        var state = score > 0 ? DriverIntelligenceState.Prioritized : DriverIntelligenceState.Eligible;
        var action = true;
        return Create(decision, state, score, action, metadata, deviceImportance, reasons,
            state == DriverIntelligenceState.Prioritized
                ? "Candidate passed Phase 3 gates and was prioritized using deterministic evidence."
                : "Candidate passed Phase 3 gates; no additional intelligence preference was established.");
    }

    private static DriverIntelligenceDecision Create(
        DriverUpdateDecision decision, DriverIntelligenceState state, int score,
        bool actionable, DriverIntelligenceMetadata metadata,
        DeviceImportance deviceImportance,
        IReadOnlyList<DriverIntelligenceReason> reasons, string explanation)
    {
        var value = DetermineValue(decision, metadata, actionable);
        var risk = DetermineRisk(decision, metadata);
        var priority = DeterminePriority(decision, value, risk, deviceImportance, actionable);
        return new(ContractVersion, decision, state, score, decision.EligibleForUpdateConsideration,
            actionable, value, risk, deviceImportance, priority, DetermineConfidence(decision, metadata),
            metadata, reasons, explanation);
    }

    private static int ImportanceWeight(DeviceImportance importance) => importance switch
    {
        DeviceImportance.Critical => 30,
        DeviceImportance.High => 20,
        DeviceImportance.Normal => 10,
        DeviceImportance.Low => 2,
        _ => 0
    };

    private static DriverUpdateValue DetermineValue(DriverUpdateDecision decision,
        DriverIntelligenceMetadata metadata, bool actionable)
    {
        if (!actionable) return decision.Compatibility == CompatibilityStatus.Unknown
            ? DriverUpdateValue.Unknown : DriverUpdateValue.None;
        if (metadata.IsSecurityFix && metadata.SecuritySeverity == DriverSecuritySeverity.Critical)
            return DriverUpdateValue.Critical;
        if (metadata.IsSecurityFix || decision.VersionRelationship == VersionRelationship.NewerVersion)
            return DriverUpdateValue.High;
        return DriverUpdateValue.Medium;
    }

    private static DriverIntelligenceRisk DetermineRisk(DriverUpdateDecision decision,
        DriverIntelligenceMetadata metadata)
    {
        if (metadata.Issues.Any(issue => issue.BlocksRecommendation) ||
            decision.Candidate.Signature == SignatureState.Unsigned)
            return DriverIntelligenceRisk.High;
        if (decision.Candidate.Signature == SignatureState.Unknown ||
            decision.Candidate.Whql == WhqlState.NotWhql ||
            metadata.ReleaseEvidence?.Channel is DriverReleaseChannel.Preview or DriverReleaseChannel.Beta
                or DriverReleaseChannel.Experimental)
            return DriverIntelligenceRisk.Medium;
        if (decision.Compatibility == CompatibilityStatus.Unknown) return DriverIntelligenceRisk.Unknown;
        return DriverIntelligenceRisk.Low;
    }

    private static RecommendationPriority DeterminePriority(DriverUpdateDecision decision,
        DriverUpdateValue value, DriverIntelligenceRisk risk, DeviceImportance importance, bool actionable)
    {
        if (!actionable) return RecommendationPriority.None;
        if (risk == DriverIntelligenceRisk.High) return RecommendationPriority.Low;
        if (value == DriverUpdateValue.Critical || (value == DriverUpdateValue.High &&
            importance is DeviceImportance.Critical or DeviceImportance.High))
            return RecommendationPriority.Critical;
        return value == DriverUpdateValue.High ? RecommendationPriority.High : RecommendationPriority.Medium;
    }

    private static IntelligenceConfidence DetermineConfidence(DriverUpdateDecision decision,
        DriverIntelligenceMetadata metadata)
    {
        if (decision.Compatibility == CompatibilityStatus.Unknown) return IntelligenceConfidence.Unknown;
        if (decision.DecisionConfidence >= 0.9 && decision.Candidate.Signature == SignatureState.Signed)
            return IntelligenceConfidence.High;
        if (decision.DecisionConfidence >= 0.6) return IntelligenceConfidence.Medium;
        return IntelligenceConfidence.Low;
    }

    private static void AddTrustEvidence(DriverCandidate candidate,
        ICollection<DriverIntelligenceReason> reasons)
    {
        reasons.Add(new("Signature", candidate.Signature.ToString(), 0,
            candidate.Signature == SignatureState.Unknown
                ? "Candidate signature is unknown; it is not treated as unsigned."
                : $"Candidate signature is {candidate.Signature}."));
        reasons.Add(new("WHQL", candidate.Whql.ToString(), 0,
            candidate.Whql == WhqlState.Unknown
                ? "Candidate WHQL state is unknown; no WHQL claim was inferred."
                : $"Candidate WHQL state is {candidate.Whql}."));
    }

    private static void AddDriverAgeEvidence(DriverCandidate? installed,
        ICollection<DriverIntelligenceReason> reasons)
    {
        if (installed?.DateKind == DriverDateKind.LegacyDefault)
            reasons.Add(new("DriverAge", "Ignored", 0,
                "The legacy Windows date 2006-06-21 is not evidence that the installed driver is old."));
        else if (installed?.DateKind == DriverDateKind.Valid &&
                 DateTime.TryParse(installed.DriverDate, out var date))
            reasons.Add(new("DriverAge", "Known", 0,
                $"Installed driver date is {date:yyyy-MM-dd}; age is contextual only."));
        else
            reasons.Add(new("DriverAge", "Unknown", 0,
                "Installed driver age cannot be determined from the available metadata."));
    }
}
