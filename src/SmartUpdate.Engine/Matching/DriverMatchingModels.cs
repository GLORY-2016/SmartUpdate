using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Intelligence;

namespace SmartUpdate.Engine.Matching;

public sealed record DeviceIdentity(
    string DeviceInstanceId, string? Name, string? Manufacturer, string? PnpClass,
    IReadOnlyList<NormalizedHardwareId> HardwareIds,
    IReadOnlyList<NormalizedHardwareId> CompatibleIds,
    string Architecture, string? WindowsVersion, string? WindowsBuild)
{
    public DeviceImportance? Importance { get; init; }
}

public sealed record DriverCandidate(
    string ContractVersion, string CandidateId, string? Provider, string? Manufacturer,
    string? InfName, string? PackageIdentity, string? Version, string? DriverDate,
    DriverDateKind DateKind, SignatureState Signature, WhqlState Whql,
    string? PnpClass, string? ClassGuid, string? Architecture, string? OsVersion,
    string? OsBuild, IReadOnlyList<NormalizedHardwareId> HardwareIds,
    IReadOnlyList<NormalizedHardwareId> CompatibleIds, string Source)
{
    public string SourceType { get; init; } = Source;
    public string? SourceIdentifier { get; init; }
    public int? UpdateRevision { get; init; }
    public string? UpdateTitle { get; init; }
    public Uri? SourceUrl { get; init; }
    public DateTimeOffset? PublishedDate { get; init; }
    public string? CatalogVersion { get; init; }
    public Uri? ReleaseNotesUrl { get; init; }
    public Uri? PackageDownloadUrl { get; init; }

    // Phase 5 facts are optional and never participate in compatibility scoring.
    // They are consumed only after the Phase 3 decision gate.
    public DriverIntelligenceMetadata IntelligenceMetadata { get; init; } =
        DriverIntelligenceMetadata.Empty;

    public DriverIntelligenceMetadata Intelligence
    {
        get => IntelligenceMetadata;
        init => IntelligenceMetadata = value;
    }

    // Convenient aliases keep the metadata contract easy for discovery adapters to populate.
    public bool IsSecurityFix
    {
        get => IntelligenceMetadata.IsSecurityFix;
        init => IntelligenceMetadata = IntelligenceMetadata with { IsSecurityFix = value };
    }

    public bool IsSecurityUpdate
    {
        get => IntelligenceMetadata.IsSecurityFix;
        init => IntelligenceMetadata = IntelligenceMetadata with { IsSecurityFix = value };
    }

    public DriverSecuritySeverity SecuritySeverity
    {
        get => IntelligenceMetadata.SecuritySeverity;
        init => IntelligenceMetadata = IntelligenceMetadata with { SecuritySeverity = value };
    }

    public IReadOnlyList<DriverKnownIssue> KnownIssues
    {
        get => IntelligenceMetadata.Issues;
        init => IntelligenceMetadata = IntelligenceMetadata with { KnownIssues = value };
    }

    public DriverReleaseEvidence? ReleaseEvidence
    {
        get => IntelligenceMetadata.ReleaseEvidence;
        init => IntelligenceMetadata = IntelligenceMetadata with { ReleaseEvidence = value };
    }

    public DriverSourceKind SourceKind
    {
        get => IntelligenceMetadata.SourceKind;
        init => IntelligenceMetadata = IntelligenceMetadata with { SourceKind = value };
    }

    public bool IsOem
    {
        get => IntelligenceMetadata.IsOem;
        init => IntelligenceMetadata = IntelligenceMetadata with { IsOem = value };
    }

    public bool IsGeneric
    {
        get => IntelligenceMetadata.IsGeneric;
        init => IntelligenceMetadata = IntelligenceMetadata with { IsGeneric = value };
    }
}

public static class DriverCandidateMetadata
{
    public static readonly string SourceType = "SourceType";
    public static readonly string SourceName = "SourceName";
    public static readonly string SourceIdentifier = "SourceIdentifier";
    public static readonly string SourceUrl = "SourceUrl";
    public static readonly string PublishedDate = "PublishedDate";
    public static readonly string CatalogVersion = "CatalogVersion";
    public static readonly string ReleaseNotesUrl = "ReleaseNotesUrl";
    public static readonly string PackageDownloadUrl = "PackageDownloadUrl";
}

public sealed record MatchReason(string Rule, string Result, int Weight, string Explanation);

public sealed record DriverMatch(
    string ContractVersion, string CandidateId, MatchCategory Category,
    CompatibilityStatus Compatibility, int Score, double Confidence,
    IReadOnlyList<MatchReason> Reasons, DriverCandidate Candidate,
    string Explanation);

public sealed record InstalledDriver(DriverCandidate? Driver);

public sealed record DriverMatchResult(
    string ContractVersion, DeviceIdentity Device, InstalledDriver InstalledDriver,
    IReadOnlyList<DriverMatch> Candidates, DriverMatch? BestMatch,
    string? Reason);

public enum MatchCategory { ExactMatch, StrongMatch, CompatibleMatch, WeakMatch, Incompatible, Unknown }
public enum CompatibilityStatus { Compatible, Incompatible, Unknown }

public sealed record DriverMatchingReport(
    int DevicesEvaluated, int CandidatesEvaluated, int ExactMatches,
    int StrongMatches, int CompatibleMatches, int WeakMatches,
    int Incompatible, int Unresolved, IReadOnlyList<DriverMatchResult> Results);
