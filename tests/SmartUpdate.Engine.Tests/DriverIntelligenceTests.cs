using SmartUpdate.Engine.Decision;
using SmartUpdate.Engine.Intelligence;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class DriverIntelligenceTests
{
    [Fact]
    public void SecurityFixPrioritizesOnlyAfterDecisionEligibility()
    {
        var eligible = Evaluate(Match(CompatibilityStatus.Compatible, "1.0", "2.0")
            with { Candidate = Candidate("eligible", "2.0") with { IsSecurityFix = true, SecuritySeverity = DriverSecuritySeverity.Critical } });
        var ineligible = Evaluate(Match(CompatibilityStatus.Compatible, "1.0", "1.0")
            with { Candidate = Candidate("same", "1.0") with { IsSecurityFix = true } });

        Assert.True(eligible.Decisions.Single().DecisionEligible,
            $"{eligible.Decisions.Single().Decision.Explanation}; installed={eligible.DecisionEvaluation.MatchResult.InstalledDriver.Driver?.Version}; candidate={eligible.Decisions.Single().Decision.Candidate.Version}");
        Assert.NotNull(eligible.BestDecision);
        Assert.Equal(DriverIntelligenceState.Prioritized, eligible.BestDecision!.State);
        Assert.True(eligible.BestDecision?.Actionable == true);
        Assert.Equal(DriverIntelligenceState.NotEligible, ineligible.Decisions.Single().State);
        Assert.False(ineligible.Decisions.Single().Actionable);
    }

    [Fact]
    public void CompatibilityGateCannotBeOverriddenByCriticalSecurityFix()
    {
        var evaluation = Evaluate(Match(CompatibilityStatus.Incompatible, "1.0", "9.0")
            with { Candidate = Candidate("bad", "9.0") with { IsSecurityFix = true, SecuritySeverity = DriverSecuritySeverity.Critical } });

        var decision = Assert.Single(evaluation.Decisions);
        Assert.Equal(DriverIntelligenceState.NotEligible, decision.State);
        Assert.False(decision.Actionable);
        Assert.Contains(decision.Reasons, reason => reason.Rule == "CompatibilityGate");
    }

    [Fact]
    public void SecurityEvidenceCannotResolveUnknownVersion()
    {
        var evaluation = Evaluate(MatchWithCandidate(CompatibilityStatus.Compatible,
            Candidate("unknown-version", "not-a-version") with { IsSecurityFix = true }));

        var decision = Assert.Single(evaluation.Decisions);
        Assert.Equal(DecisionState.Unknown, decision.Decision.State);
        Assert.Equal(DriverIntelligenceState.NotEligible, decision.State);
        Assert.False(decision.Actionable);
    }

    [Fact]
    public void UnknownCompatibilityCannotBecomePositiveRecommendation()
    {
        var evaluation = Evaluate(MatchWithCandidate(CompatibilityStatus.Unknown,
            Candidate("unknown-match", "2.0")));

        var decision = Assert.Single(evaluation.Decisions);
        Assert.Equal(DriverIntelligenceState.NotEligible, decision.State);
        Assert.Equal(DriverUpdateValue.Unknown, decision.UpdateValue);
        Assert.Equal(RecommendationPriority.None, decision.RecommendationPriority);
        Assert.Equal(IntelligenceConfidence.Unknown, decision.Confidence);
        Assert.False(decision.Actionable);
    }

    [Fact]
    public void LegacyDefaultDateIsExplicitlyIgnored()
    {
        var installed = Candidate("installed", "1.0") with
        {
            DateKind = DriverDateKind.LegacyDefault,
            DriverDate = "2006-06-21"
        };
        var result = new DriverMatchResult("1.0", Identity(), new InstalledDriver(installed),
            new[] { MatchWithCandidate(CompatibilityStatus.Compatible, Candidate("candidate", "2.0")) },
            null, null);
        var evaluation = new DriverIntelligenceEngine().Evaluate(
            new DriverUpdateDecisionEngine().Evaluate(result));

        var decision = Assert.Single(evaluation.Decisions);
        Assert.Contains(decision.Reasons, reason =>
            reason.Rule == "DriverAge" && reason.Result == "Ignored");
        Assert.NotEqual(DriverUpdateValue.None, decision.UpdateValue);
    }

    [Fact]
    public void UnsignedCandidateRaisesRiskWithoutChangingCompatibility()
    {
        var candidate = Candidate("unsigned", "2.0") with { Signature = SignatureState.Unsigned };
        var evaluation = Evaluate(MatchWithCandidate(CompatibilityStatus.Compatible, candidate));

        var decision = Assert.Single(evaluation.Decisions);
        Assert.Equal(DriverIntelligenceRisk.High, decision.RiskLevel);
        Assert.Equal(RecommendationPriority.Low, decision.RecommendationPriority);
        Assert.True(decision.Actionable);
    }

    [Fact]
    public void UnknownSignatureIsNotClassifiedAsUnsigned()
    {
        var candidate = Candidate("unknown-signature", "2.0") with { Signature = SignatureState.Unknown };
        var evaluation = Evaluate(MatchWithCandidate(CompatibilityStatus.Compatible, candidate));

        var decision = Assert.Single(evaluation.Decisions);
        Assert.NotEqual(DriverIntelligenceRisk.High, decision.RiskLevel);
        Assert.Contains(decision.Reasons, reason =>
            reason.Rule == "Signature" && reason.Explanation.Contains("not treated as unsigned"));
    }

    [Fact]
    public void KnownIssueHoldsOtherwiseEligibleCandidate()
    {
        var candidate = Candidate("known-issue", "2.0") with
        {
            IntelligenceMetadata = new DriverIntelligenceMetadata(
                ReleaseEvidence: new DriverReleaseEvidence(DriverReleaseChannel.Stable, true),
                KnownIssues: new[] { new DriverKnownIssue("KB-1", "Display corruption") })
        };
        var evaluation = Evaluate(MatchWithCandidate(CompatibilityStatus.Compatible, candidate));

        var decision = Assert.Single(evaluation.Decisions);
        Assert.Equal(DriverIntelligenceState.HeldForKnownIssue, decision.State);
        Assert.False(decision.Actionable);
        Assert.Contains(decision.Reasons, reason => reason.Rule == "KnownIssue");
    }

    [Fact]
    public void StableOemAndGenericEvidenceIsDeterministic()
    {
        var stableOem = Candidate("a-oem", "2.0") with
        {
            IsOem = true,
            ReleaseEvidence = new DriverReleaseEvidence(DriverReleaseChannel.Stable, true)
        };
        var previewGeneric = Candidate("b-generic", "2.0") with
        {
            IsGeneric = true,
            ReleaseEvidence = new DriverReleaseEvidence(DriverReleaseChannel.Preview)
        };
        var matchResult = new DriverMatchResult("1.0", Identity(),
            new InstalledDriver(Candidate("installed", "1.0")),
            new[]
            {
                MatchWithCandidate(CompatibilityStatus.Compatible, previewGeneric),
                MatchWithCandidate(CompatibilityStatus.Compatible, stableOem)
            }, null, null);

        var report = new DriverUpdateDecisionEngine().Evaluate(matchResult);
        var intelligence = new DriverIntelligenceEngine().Evaluate(report);

        Assert.Equal("a-oem", intelligence.BestDecision?.Decision.CandidateId);
        Assert.Equal(new[] { "a-oem", "b-generic" },
            intelligence.Decisions.Select(item => item.Decision.CandidateId));
    }

    [Fact]
    public void ProviderFailureIsWarningAndDoesNotCreateActionableCandidate()
    {
        var provider = new ThrowingProvider();
        var report = new DriverUpdateDecisionEngine().Evaluate(
            new DriverMatchResult("1.0", Identity(),
                new InstalledDriver(Candidate("installed", "1.0")),
                new[] { MatchWithCandidate(CompatibilityStatus.Compatible, Candidate("candidate", "2.0")) },
                null, null));

        var evaluation = new DriverIntelligenceEngine(provider).Evaluate(report);

        Assert.False(evaluation.Warnings.Count == 0);
        Assert.False(evaluation.Decisions.Single().Actionable);
        Assert.Equal(DriverIntelligenceState.Unresolved, evaluation.Decisions.Single().State);
    }

    private static DriverIntelligenceEvaluation Evaluate(DriverMatch match) =>
        new DriverIntelligenceEngine().Evaluate(
            new DriverUpdateDecisionEngine().Evaluate(MatchResult(match)));

    private static DriverMatch Match(CompatibilityStatus compatibility, string installed, string candidate) =>
        MatchWithCandidate(compatibility, Candidate("candidate", candidate));

    private static DriverMatch MatchWithCandidate(
        CompatibilityStatus compatibility, DriverCandidate candidate) =>
        new("1.0", candidate.CandidateId, MatchCategory.ExactMatch, compatibility, 80, 0.98,
            new[] { new MatchReason("Test", "Match", 80, "Test evidence.") },
            candidate, "Test match");

    private static DriverMatchResult MatchResult(DriverMatch match) =>
        new("1.0", Identity(), new InstalledDriver(Candidate("installed", "1.0")),
            new[] { match }, null, null);

    private static DriverCandidate Candidate(string id, string version) =>
        new("1.0", id, "AMD", "AMD", "test.inf", null, version, "2025-01-01",
            DriverDateKind.Valid, SignatureState.Signed, WhqlState.Whql, "Display", null,
            "x64", "10.0", "26200",
            new[] { InventoryNormalizer.ParseHardwareId(@"PCI\VEN_1002&DEV_15E7&SUBSYS_50D517AA") },
            Array.Empty<NormalizedHardwareId>(), "Test");

    private static DeviceIdentity Identity() =>
        new("DEVICE", "GPU", "AMD", "Display",
            new[] { InventoryNormalizer.ParseHardwareId(@"PCI\VEN_1002&DEV_15E7&SUBSYS_50D517AA") },
            Array.Empty<NormalizedHardwareId>(), "x64", "10.0", "26200");

    private sealed class ThrowingProvider : IDriverIntelligenceProvider
    {
        public string ProviderName => "throwing";

        public Task<DriverIntelligenceProviderResult> GetMetadataAsync(
            DriverCandidate candidate, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("fixture failure");
    }
}
