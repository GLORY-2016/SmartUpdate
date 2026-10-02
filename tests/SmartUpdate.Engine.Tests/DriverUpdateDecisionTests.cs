using SmartUpdate.Engine.Decision;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class DriverUpdateDecisionTests
{
    [Theory]
    [InlineData("31.0.12027.9001", "31.0.12027.9001", VersionRelationship.SameVersion)]
    [InlineData("31.0.12027.9001", "32.0.13000.1000", VersionRelationship.NewerVersion)]
    [InlineData("32.0.13000.1000", "31.0.12027.9001", VersionRelationship.OlderVersion)]
    [InlineData("31.0.12027.9001", "not-a-version", VersionRelationship.Unknown)]
    public void ComparesVersionsNumerically(string installed, string candidate, VersionRelationship expected) =>
        Assert.Equal(expected, DriverVersionComparer.Compare(installed, candidate));

    [Fact]
    public void ExactSameVersionProducesNoUpdate()
    {
        var result = Evaluate(Match(MatchCategory.ExactMatch, CompatibilityStatus.Compatible, "1.0", "1.0"));
        var decision = Assert.Single(result.Decisions);
        Assert.Equal(DecisionState.NoUpdate, decision.State);
        Assert.Equal(VersionRelationship.SameVersion, decision.VersionRelationship);
        Assert.False(decision.EligibleForUpdateConsideration);
    }

    [Fact]
    public void ExactNewerSignedWhqlVersionIsRecommendedOnlyByPolicy()
    {
        var result = Evaluate(Match(MatchCategory.ExactMatch, CompatibilityStatus.Compatible, "1.0", "2.0",
            SignatureState.Signed, WhqlState.Whql), new DriverUpdatePolicy());
        var decision = Assert.Single(result.Decisions);
        Assert.Equal(DecisionState.RecommendedUpdate, decision.State);
        Assert.Equal(UpdateRisk.Low, decision.Risk);
        Assert.NotEqual(decision.MatchConfidence, decision.DecisionConfidence);
    }

    [Fact]
    public void NewerVersionDoesNotAutomaticallyBecomeRecommended()
    {
        var result = Evaluate(Match(MatchCategory.StrongMatch, CompatibilityStatus.Compatible, "1.0", "2.0"));
        Assert.Equal(DecisionState.UpdateAvailable, Assert.Single(result.Decisions).State);
    }

    [Fact]
    public void OlderCandidateIsDowngrade()
    {
        var decision = Assert.Single(EvaluateWithInstalled(Match(MatchCategory.ExactMatch, CompatibilityStatus.Compatible, "2.0", "1.0"), "2.0").Decisions);
        Assert.Equal(DecisionState.Downgrade, decision.State);
        Assert.False(decision.EligibleForUpdateConsideration);
    }

    [Fact]
    public void CompatibleAndWeakMatchesAreNotRecommended()
    {
        Assert.Equal(DecisionState.UpdateAvailable,
            Assert.Single(Evaluate(Match(MatchCategory.CompatibleMatch, CompatibilityStatus.Compatible, "1.0", "2.0")).Decisions).State);
        Assert.Equal(DecisionState.OptionalUpdate,
            Assert.Single(Evaluate(Match(MatchCategory.WeakMatch, CompatibilityStatus.Compatible, "1.0", "2.0")).Decisions).State);
    }

    [Fact]
    public void HardIncompatibilityBlocksHigherVersion()
    {
        var decision = Assert.Single(Evaluate(Match(MatchCategory.ExactMatch, CompatibilityStatus.Incompatible, "1.0", "9.0")).Decisions);
        Assert.Equal(DecisionState.Incompatible, decision.State);
        Assert.False(decision.EligibleForUpdateConsideration);
        Assert.Equal(UpdateRisk.High, decision.Risk);
    }

    [Fact]
    public void UnknownVersionAndMissingMetadataDoNotGuess()
    {
        var decision = Assert.Single(EvaluateWithInstalled(Match(MatchCategory.ExactMatch, CompatibilityStatus.Compatible, null, "2.0"), null).Decisions);
        Assert.Equal(DecisionState.Unknown, decision.State);
        Assert.Equal(UpdateRisk.Unknown, decision.Risk);
        Assert.Contains(decision.Reasons, reason => reason.Rule == "MissingMetadata");
    }

    [Fact]
    public void UnsignedAndNonWhqlCandidateIsNotRecommended()
    {
        var decision = Assert.Single(Evaluate(Match(MatchCategory.ExactMatch, CompatibilityStatus.Compatible, "1.0", "2.0",
            SignatureState.Unsigned, WhqlState.NotWhql)).Decisions);
        Assert.Equal(DecisionState.UpdateAvailable, decision.State);
        Assert.Equal(UpdateRisk.Medium, decision.Risk);
    }

    [Fact]
    public void LegacyDateIsExplainedButIgnored()
    {
        var candidate = Candidate("2.0") with { DateKind = DriverDateKind.LegacyDefault, DriverDate = "2006-06-21" };
        var decision = Assert.Single(Evaluate(MatchWithCandidate(MatchCategory.ExactMatch, CompatibilityStatus.Compatible, "1.0", candidate)).Decisions);
        Assert.Equal(DecisionState.RecommendedUpdate, decision.State);
        Assert.Contains(decision.Reasons, reason => reason.Rule == "DriverDate" && reason.Result == "Ignored");
    }

    [Fact]
    public void SameAndDifferentPackageIdentityRemainVisible()
    {
        var same = Assert.Single(Evaluate(MatchWithCandidate(MatchCategory.ExactMatch, CompatibilityStatus.Compatible,
            "1.0", Candidate("1.0") with { PackageIdentity = "same" })).Decisions);
        var different = Assert.Single(Evaluate(MatchWithCandidate(MatchCategory.ExactMatch, CompatibilityStatus.Compatible,
            "1.0", Candidate("2.0") with { PackageIdentity = "different" })).Decisions);
        Assert.Equal(DecisionState.NoUpdate, same.State);
        Assert.Equal(DecisionState.RecommendedUpdate, different.State);
    }

    [Fact]
    public void RankingSelectsRecommendedOverOptional()
    {
        var matchResult = MatchResults("1.0",
            Match(MatchCategory.CompatibleMatch, CompatibilityStatus.Compatible, "1.0", "2.0"),
            Match(MatchCategory.ExactMatch, CompatibilityStatus.Compatible, "1.0", "2.0", SignatureState.Signed, WhqlState.Whql));
        var evaluation = new DriverUpdateDecisionEngine().Evaluate(matchResult);
        Assert.Equal(DecisionState.RecommendedUpdate, evaluation.BestDecision?.State);
    }

    [Fact]
    public void NoCandidateAndNoReliableMatchAreExplicit()
    {
        var empty = new DriverMatchResult("1.0", Identity(), new InstalledDriver(null),
            Array.Empty<DriverMatch>(), null, "No sufficiently reliable driver match");
        var evaluation = new DriverUpdateDecisionEngine().Evaluate(empty);
        Assert.Null(evaluation.BestDecision);
        Assert.Equal("No candidate was supplied.", evaluation.Reason);
    }

    [Fact]
    public void LegacyDateNormalizationRemainsLegacyDefault() =>
        Assert.Equal(DriverDateKind.LegacyDefault, InventoryNormalizer.NormalizeDriverDate("2006-06-21").Kind);

    private static DriverUpdateEvaluation Evaluate(DriverMatch match, DriverUpdatePolicy? policy = null) =>
        EvaluateWithInstalled(match, "1.0", policy);

    private static DriverUpdateEvaluation EvaluateWithInstalled(
        DriverMatch match, string? installedVersion, DriverUpdatePolicy? policy = null) =>
        new DriverUpdateDecisionEngine(policy).Evaluate(MatchResult(match, installedVersion));

    private static DriverMatch Match(MatchCategory category, CompatibilityStatus compatibility,
        string? installed, string? candidate, SignatureState signature = SignatureState.Unknown,
        WhqlState whql = WhqlState.Unknown) =>
        MatchWithCandidate(category, compatibility, installed, Candidate(candidate) with { Signature = signature, Whql = whql });

    private static DriverMatch MatchWithCandidate(MatchCategory category, CompatibilityStatus compatibility,
        string? installed, DriverCandidate candidate) =>
        new("1.0", candidate.CandidateId, category, compatibility, 80, 0.98,
            new[] { new MatchReason("Test", "Match", 80, "Test evidence.") }, candidate, "Test match");

    private static DriverMatchResult MatchResult(DriverMatch match, string? installedVersion)
    {
        var installed = installedVersion is null ? null : Candidate(installedVersion, "installed");
        return new DriverMatchResult("1.0", Identity(), new InstalledDriver(installed), new[] { match }, null, null);
    }

    private static DriverMatchResult MatchResults(string installedVersion, params DriverMatch[] matches) =>
        new("1.0", Identity(), new InstalledDriver(Candidate(installedVersion, "installed")),
            matches, null, null);

    private static DriverCandidate Candidate(string? version, string? id = null) =>
        new("1.0", id ?? Guid.NewGuid().ToString("N"), "AMD", "AMD", "test.inf", null, version, "2025-01-01",
            DriverDateKind.Valid, SignatureState.Signed, WhqlState.Whql, "Display", null, "x64", "10.0", "26200",
            new[] { InventoryNormalizer.ParseHardwareId(@"PCI\VEN_1002&DEV_15E7&SUBSYS_50D517AA") },
            Array.Empty<NormalizedHardwareId>(), "Test");

    private static DeviceIdentity Identity() =>
        new("DEVICE", "GPU", "AMD", "Display",
            new[] { InventoryNormalizer.ParseHardwareId(@"PCI\VEN_1002&DEV_15E7&SUBSYS_50D517AA") },
            Array.Empty<NormalizedHardwareId>(), "x64", "10.0", "26200");
}
