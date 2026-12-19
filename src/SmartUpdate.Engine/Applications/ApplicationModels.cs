using System.Collections.ObjectModel;
using SmartUpdate.Engine.Inventory;

namespace SmartUpdate.Engine.Applications;

/// <summary>Installer kinds understood by the application pipeline.</summary>
public enum ApplicationInstallerType { Unknown, Msi, Msix, Archive, Exe }
public enum ApplicationSourceStatus { Found, NotFound, SourceUnavailable, Failed, Cancelled }
public enum ApplicationMatchCategory { Exact, Strong, Compatible, Weak, Incompatible, Unresolved }
public enum ApplicationVersionRelationship { Newer, Same, Older, Unknown }
public enum ApplicationDecisionState { Update, NoUpdate, Downgrade, Blocked, Unknown }
public enum ApplicationRisk { Low, Medium, High, Unknown }
public enum ApplicationPackageStatus
{
    Blocked, InvalidRequest, Downloaded, Staged, Failed, NetworkError, HttpError,
    InvalidUrl, HashMismatch, SizeLimitExceeded, Cancelled, TimedOut
}
public enum ApplicationValidationStatus
{
    Valid, Missing, HashMismatch, Unsupported, UnsafeArchive, Corrupt, InvalidMetadata,
    Cancelled, TimedOut
}
public enum ApplicationSignatureStatus { NotChecked, Valid, Invalid, Unknown }
public enum ApplicationInstallTransactionState
{
    Blocked, Prepared, Installing, Verifying, Succeeded, RebootRequired,
    Cancelled, TimedOut, Failed
}
public enum ApplicationInstallOutcome
{
    Blocked, Succeeded, RebootRequired, Cancelled, TimedOut, Failed
}
public enum ApplicationRebootStatus { NotRequired, Required, Unknown }
public enum ApplicationInstallerStatus { Completed, Cancelled, TimedOut, Failed }

public sealed record ApplicationIdentity(
    string CanonicalId,
    string Name,
    string? Publisher,
    string? PackageManagerId,
    string Architecture)
{
    public static ApplicationIdentity FromNormalized(NormalizedApplication application) =>
        ApplicationIdentityNormalizer.FromNormalized(application);
}

public sealed record ApplicationCandidate(
    string CandidateId,
    string Name,
    string? Publisher,
    string Version,
    ApplicationInstallerType InstallerType,
    string Architecture,
    string? PackageManagerId,
    Uri? DownloadUri,
    string Source,
    string? ExpectedSha256,
    string? ReleaseNotesUri = null,
    IReadOnlyList<string>? Warnings = null)
{
    public IReadOnlyList<string> Warnings { get; init; } = Warnings ?? Array.Empty<string>();
    public ApplicationIdentity Identity => ApplicationIdentityNormalizer.FromCandidate(this);
    public string? ReportedInstalledVersion { get; init; }
}

public sealed record ApplicationDiscoveryRequest(
    ApplicationIdentity? InstalledApplication = null,
    string? Query = null,
    string? Architecture = null);

public sealed record ApplicationDiscoverySourceResult(
    string SourceName,
    ApplicationSourceStatus Status,
    IReadOnlyList<ApplicationCandidate> Candidates,
    IReadOnlyList<string> Warnings,
    DateTimeOffset CompletedAtUtc)
{
    public static ApplicationDiscoverySourceResult Unavailable(string source, string warning) =>
        new(source, ApplicationSourceStatus.SourceUnavailable, Array.Empty<ApplicationCandidate>(),
            new[] { warning }, DateTimeOffset.UtcNow);
}

public sealed record ApplicationDiscoveryResult(
    ApplicationSourceStatus Status,
    ApplicationIdentity? Application,
    IReadOnlyList<ApplicationCandidate> Candidates,
    IReadOnlyList<ApplicationDiscoverySourceResult> Sources,
    IReadOnlyList<string> Warnings)
{
    public bool HasCandidates => Candidates.Count != 0;
}

public interface IApplicationDiscoverySource
{
    string Name { get; }
    Task<ApplicationDiscoverySourceResult> DiscoverAsync(
        ApplicationDiscoveryRequest request, CancellationToken cancellationToken = default);
}

public interface IWinGetProvider
{
    bool IsAvailable { get; }
    Task<IReadOnlyList<ApplicationCandidate>> SearchAsync(
        ApplicationDiscoveryRequest request, CancellationToken cancellationToken = default);
}

public sealed class UnavailableWinGetProvider : IWinGetProvider
{
    public bool IsAvailable => false;
    public Task<IReadOnlyList<ApplicationCandidate>> SearchAsync(
        ApplicationDiscoveryRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ApplicationCandidate>>(Array.Empty<ApplicationCandidate>());
}

/// <summary>
/// WinGet integration is injected at the application composition boundary.
/// An unavailable source never turns into a guessed candidate.
/// </summary>
public sealed class WinGetApplicationDiscoverySource : IApplicationDiscoverySource
{
    private readonly IWinGetProvider _provider;
    public WinGetApplicationDiscoverySource() : this(new UnavailableWinGetProvider()) { }
    public WinGetApplicationDiscoverySource(IWinGetProvider provider) => _provider = provider;
    public string Name => "WinGet";

    public async Task<ApplicationDiscoverySourceResult> DiscoverAsync(
        ApplicationDiscoveryRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_provider.IsAvailable)
            return ApplicationDiscoverySourceResult.Unavailable(Name,
                "WinGet is unavailable; no application candidates were fabricated.");
        try
        {
            var candidates = (await _provider.SearchAsync(request, cancellationToken)
                .ConfigureAwait(false))
                .Where(candidate => candidate is not null)
                .OrderBy(candidate => candidate.CandidateId, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return new ApplicationDiscoverySourceResult(Name,
                candidates.Length == 0 ? ApplicationSourceStatus.NotFound : ApplicationSourceStatus.Found,
                candidates, Array.Empty<string>(), DateTimeOffset.UtcNow);
        }

        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ApplicationDiscoverySourceResult(Name, ApplicationSourceStatus.Cancelled,
                Array.Empty<ApplicationCandidate>(), new[] { "WinGet discovery was cancelled." },
                DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException
            or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            return ApplicationDiscoverySourceResult.Unavailable(Name,
                $"WinGet source is unavailable: {ex.Message}");
        }
    }
}

/// Compatibility-friendly provider name for callers that use "provider" for
/// the source boundary. It has the same fail-closed behavior as the source.
public sealed class WinGetApplicationDiscoveryProvider : IApplicationDiscoverySource
{
    private readonly WinGetApplicationDiscoverySource _source;
    public WinGetApplicationDiscoveryProvider() : this(new UnavailableWinGetProvider()) { }
    public WinGetApplicationDiscoveryProvider(IWinGetProvider provider) =>
        _source = new WinGetApplicationDiscoverySource(provider);
    public string Name => _source.Name;
    public Task<ApplicationDiscoverySourceResult> DiscoverAsync(
        ApplicationDiscoveryRequest request, CancellationToken cancellationToken = default) =>
        _source.DiscoverAsync(request, cancellationToken);
}

public sealed class ApplicationDiscoveryEngine
{
    private readonly IReadOnlyList<IApplicationDiscoverySource> _sources;
    public ApplicationDiscoveryEngine(IEnumerable<IApplicationDiscoverySource> sources) =>
        _sources = sources.OrderBy(source => source.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    public async Task<ApplicationDiscoveryResult> DiscoverAsync(
        ApplicationDiscoveryRequest request, CancellationToken cancellationToken = default)
    {
        var results = await Task.WhenAll(_sources.Select(async source =>
        {
            try { return await source.DiscoverAsync(request, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException ||
                ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                return ApplicationDiscoverySourceResult.Unavailable(source.Name, ex.Message);
            }
        })).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var candidates = results.SelectMany(result => result.Candidates)
            .GroupBy(candidate => candidate.CandidateId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderBy(candidate => candidate.Source,
                StringComparer.OrdinalIgnoreCase).First())
            .OrderBy(candidate => candidate.CandidateId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var status = candidates.Length > 0 ? ApplicationSourceStatus.Found :
            results.Length == 0 || results.Any(result => result.Status != ApplicationSourceStatus.NotFound)
                ? ApplicationSourceStatus.SourceUnavailable : ApplicationSourceStatus.NotFound;
        return new ApplicationDiscoveryResult(status, request.InstalledApplication, candidates, results,
            results.SelectMany(result => result.Warnings).ToArray());
    }
}

public sealed record ApplicationMatch(
    string CandidateId,
    ApplicationMatchCategory Category,
    int Score,
    double Confidence,
    string Explanation,
    ApplicationCandidate Candidate);

public sealed record ApplicationMatchResult(
    NormalizedApplication Installed,
    IReadOnlyList<ApplicationMatch> Matches,
    ApplicationMatch? BestMatch,
    string? Reason)
{
    public bool IsResolved => BestMatch is not null &&
        BestMatch.Category is not ApplicationMatchCategory.Incompatible and not ApplicationMatchCategory.Unresolved;
}

public sealed class ApplicationMatchingEngine
{
    public ApplicationMatchResult Match(
        NormalizedApplication installed, IEnumerable<ApplicationCandidate> candidates)
    {
        var matches = candidates.Select(candidate => MatchOne(installed, candidate))
            .OrderByDescending(match => match.Score)
            .ThenBy(match => match.CandidateId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var best = matches.FirstOrDefault(match =>
            match.Category is not ApplicationMatchCategory.Incompatible and not ApplicationMatchCategory.Unresolved);
        return new ApplicationMatchResult(installed, matches, best,
            best is null ? "No compatible application candidate was found." : null);
    }

    private static ApplicationMatch MatchOne(NormalizedApplication installed, ApplicationCandidate candidate)
    {
        var installedIdentity = ApplicationIdentityNormalizer.FromNormalized(installed);
        var candidateIdentity = candidate.Identity;
        var identityMatches = string.Equals(installedIdentity.CanonicalId, candidateIdentity.CanonicalId,
            StringComparison.OrdinalIgnoreCase);
        // Registry inventory does not expose WinGet's package ID. When it is
        // absent, use an exact normalized display-name match, then still enforce
        // publisher and architecture checks below.
        if (!identityMatches && string.IsNullOrWhiteSpace(installedIdentity.PackageManagerId))
            identityMatches = ApplicationIdentityNormalizer.HasMatchingDisplayName(installed, candidate);
        if (!identityMatches)
            return new(candidate.CandidateId, ApplicationMatchCategory.Incompatible, 0, 0,
                "Application identity does not match.", candidate);
        var score = 60;
        var explanation = "Deterministic application identity match.";
        var unverifiedPublisher = string.IsNullOrWhiteSpace(candidate.Publisher) &&
            candidate.Source.Equals("WinGet", StringComparison.OrdinalIgnoreCase);
        if (!unverifiedPublisher && !string.IsNullOrWhiteSpace(installed.Publisher) &&
            !string.Equals(installed.Publisher, candidate.Publisher, StringComparison.OrdinalIgnoreCase))
            return new(candidate.CandidateId, ApplicationMatchCategory.Incompatible, 0, 0,
                "Publisher does not match.", candidate);
        if (string.Equals(installed.Architecture, candidate.Architecture, StringComparison.OrdinalIgnoreCase))
            score += 20;
        else if (!string.IsNullOrWhiteSpace(installed.Architecture) &&
                 !string.IsNullOrWhiteSpace(candidate.Architecture) &&
                 !string.Equals(candidate.Architecture, "unknown", StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(installed.Architecture, "unknown", StringComparison.OrdinalIgnoreCase))
            return new(candidate.CandidateId, ApplicationMatchCategory.Incompatible, 0, 0,
                "Architecture does not match.", candidate);
        if (!string.IsNullOrWhiteSpace(installed.PackageManagerIdentity) &&
            string.Equals(installed.PackageManagerIdentity, candidate.PackageManagerId,
                StringComparison.OrdinalIgnoreCase))
            score += 15;
        if (unverifiedPublisher)
            return new(candidate.CandidateId, ApplicationMatchCategory.Weak, 50, 0.5,
                "WinGet did not report a publisher. Review only.", candidate);
        var category = score >= 90 ? ApplicationMatchCategory.Exact :
            score >= 75 ? ApplicationMatchCategory.Strong : ApplicationMatchCategory.Weak;
        return new(candidate.CandidateId, category, score, score / 100d, explanation, candidate);
    }
}

public static class ApplicationVersionComparer
{
    public static ApplicationVersionRelationship Compare(string? installed, string? candidate)
    {
        if (!TryParse(installed, out var left) || !TryParse(candidate, out var right))
            return ApplicationVersionRelationship.Unknown;
        var result = left.CompareTo(right);
        return result < 0 ? ApplicationVersionRelationship.Newer :
            result > 0 ? ApplicationVersionRelationship.Older : ApplicationVersionRelationship.Same;
    }

    public static bool TryCompare(string? installed, string? candidate, out int comparison)
    {
        if (!TryParse(installed, out var left) || !TryParse(candidate, out var right))
        {
            comparison = 0;
            return false;
        }
        comparison = left.CompareTo(right);
        return true;
    }

    public static int CompareVersions(string? left, string? right)
    {
        if (!TryParse(left, out var leftVersion) || !TryParse(right, out var rightVersion))
            throw new FormatException("Application version is not a safe numeric version.");
        return leftVersion.CompareTo(rightVersion);
    }

    private static bool TryParse(string? value, out Version version)
    {
        version = new Version();
        if (string.IsNullOrWhiteSpace(value)) return false;
        var text = value.Trim();
        var parts = text.Split('.', StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 4 || parts.Any(part => part.Length == 0 || !part.All(char.IsDigit)))
            return false;
        if (!Version.TryParse(string.Join('.', parts), out var parsed) || parsed is null)
            return false;
        version = parsed;
        return true;
    }
}

public sealed record ApplicationDecision(
    string CandidateId,
    ApplicationDecisionState State,
    ApplicationVersionRelationship VersionRelationship,
    ApplicationRisk Risk,
    bool EligibleForInstall,
    string Explanation,
    ApplicationCandidate Candidate);

public sealed record ApplicationDecisionResult(
    ApplicationMatchResult MatchResult,
    IReadOnlyList<ApplicationDecision> Decisions,
    ApplicationDecision? BestDecision);

public sealed class ApplicationDecisionEngine
{
    public ApplicationDecisionResult Evaluate(ApplicationMatchResult result)
    {
        var decisions = result.Matches.Select(match =>
        {
            var relationship = ApplicationVersionComparer.Compare(result.Installed.Version, match.Candidate.Version);
            var eligible = match.Category is ApplicationMatchCategory.Exact or ApplicationMatchCategory.Strong
                && relationship == ApplicationVersionRelationship.Newer
                && match.Candidate.InstallerType is ApplicationInstallerType.Msi or ApplicationInstallerType.Msix or ApplicationInstallerType.Archive
                && !string.IsNullOrWhiteSpace(match.Candidate.ExpectedSha256);
            var state = match.Category == ApplicationMatchCategory.Incompatible
                ? ApplicationDecisionState.Blocked
                : relationship switch
                {
                    ApplicationVersionRelationship.Newer => ApplicationDecisionState.Update,
                    ApplicationVersionRelationship.Same => ApplicationDecisionState.NoUpdate,
                    ApplicationVersionRelationship.Older => ApplicationDecisionState.Downgrade,
                    _ => ApplicationDecisionState.Unknown
                };
            var explanation = state == ApplicationDecisionState.Update
                ? eligible
                    ? "A newer candidate matched this application and passed package verification gates."
                    : "A newer candidate matched this application, but its installer package is not sufficiently verified for automatic installation. Review only."
                : "Candidate did not pass deterministic update gates.";
            return new ApplicationDecision(match.CandidateId, state, relationship,
                state == ApplicationDecisionState.Update && eligible
                    ? ApplicationRisk.Low : ApplicationRisk.Unknown,
                eligible, explanation, match.Candidate);
        }).ToArray();
        return new ApplicationDecisionResult(result, decisions,
            decisions.FirstOrDefault(decision => decision.State == ApplicationDecisionState.Update));
    }
}

public sealed record ApplicationIntelligenceDecision(
    ApplicationDecision Decision, bool Actionable, int Priority, IReadOnlyList<string> Reasons);

public sealed record ApplicationIntelligenceResult(
    IReadOnlyList<ApplicationIntelligenceDecision> Decisions,
    int CandidatesEvaluated);

/// <summary>Metadata-only, deterministic intelligence. It never calls an AI service.</summary>
public sealed class ApplicationIntelligenceEngine
{
    public ApplicationIntelligenceResult Evaluate(ApplicationDecisionResult result)
    {
        var decisions = result.Decisions.Select(decision =>
        {
            var reasons = new List<string>();
            if (decision.State == ApplicationDecisionState.Update) reasons.Add("Newer version.");
            if (decision.Candidate.Source.Equals("WinGet", StringComparison.OrdinalIgnoreCase))
                reasons.Add("Official package-manager provenance.");
            if (decision.Candidate.ExpectedSha256 is not null) reasons.Add("Expected SHA-256 is present.");
            var actionable = decision.EligibleForInstall && reasons.Count >= 2;
            return new ApplicationIntelligenceDecision(decision, actionable,
                actionable ? 100 : 0, reasons);
        }).ToArray();
        return new ApplicationIntelligenceResult(decisions, decisions.Length);
    }
}

public sealed record ApplicationPackageAcquisitionOptions(
    string StagingDirectory,
    long MaximumPackageSizeBytes = 512L * 1024 * 1024,
    TimeSpan? Timeout = null,
    bool RequireSignature = true)
{
    public static ApplicationPackageAcquisitionOptions ForDirectory(string directory) =>
        new(directory);
}

public sealed record ApplicationDownloadResponse(Stream Content, long? ContentLength = null);
public interface IApplicationDownloadTransport
{
    Task<ApplicationDownloadResponse> DownloadAsync(Uri uri, CancellationToken cancellationToken = default);
}

public sealed record ApplicationPackageValidation(
    ApplicationValidationStatus Status,
    ApplicationInstallerType InstallerType,
    ApplicationSignatureStatus Signature,
    string Sha256,
    long SizeBytes,
    string? StagedPath,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings)
{
    public bool IsValid => Status == ApplicationValidationStatus.Valid;
}

public sealed record ApplicationProvenance(
    string CandidateId, string Source, Uri? DownloadUri, string? ExpectedSha256,
    DateTimeOffset AcquiredAtUtc);

public sealed record ApplicationPackageAcquisitionResult(
    ApplicationPackageStatus Status,
    ApplicationPackageValidation? Validation,
    string? PackagePath,
    ApplicationProvenance? Provenance,
    IReadOnlyList<string> Messages)
{
    public bool IsUsable => Status is ApplicationPackageStatus.Downloaded or ApplicationPackageStatus.Staged
        && Validation?.IsValid == true;
}

public sealed record ApplicationInstallManifest(
    string CandidateId,
    string Name,
    string? Publisher,
    string Version,
    ApplicationInstallerType InstallerType,
    string Architecture,
    string PackagePath,
    string Sha256,
    string Source,
    Uri? DownloadUri = null);

public sealed record ApplicationAuthorizationResult(
    bool Authorized, string Message, ApplicationInstallTransactionState State);
public interface IApplicationInstallationAuthorization
{
    ApplicationAuthorizationResult Authorize(ApplicationInstallManifest manifest);
}
public sealed class ExplicitApplicationInstallationAuthorization : IApplicationInstallationAuthorization
{
    public ApplicationAuthorizationResult Authorize(ApplicationInstallManifest manifest) =>
        new(true, "Explicit application installation authorization granted.",
            ApplicationInstallTransactionState.Prepared);
}
public sealed class DeniedApplicationInstallationAuthorization : IApplicationInstallationAuthorization
{
    public ApplicationAuthorizationResult Authorize(ApplicationInstallManifest manifest) =>
        new(false, "Application installation was not explicitly authorized.",
            ApplicationInstallTransactionState.Blocked);
}

public interface IApplicationInstallationEnvironment
{
    bool IsWindows { get; }
    bool IsElevated { get; }
}
public sealed class WindowsApplicationInstallationEnvironment : IApplicationInstallationEnvironment
{
    public bool IsWindows => OperatingSystem.IsWindows();
    public bool IsElevated => IsWindows && new SmartUpdate.Engine.Installation.WindowsInstallationEnvironment().IsElevated;
}

public sealed record ApplicationInstallerResult(
    ApplicationInstallerStatus Status, int? ExitCode, bool RebootRequired,
    IReadOnlyList<string> Messages);
public interface IApplicationInstaller
{
    Task<ApplicationInstallerResult> InstallMsiAsync(string packagePath, TimeSpan timeout,
        CancellationToken cancellationToken = default);
}

public interface IApplicationInventory
{
    Task<NormalizedApplication?> FindAsync(ApplicationIdentity identity,
        CancellationToken cancellationToken = default);
}

public sealed record ApplicationInstallVerification(
    bool Verified, ApplicationRebootStatus RebootStatus, NormalizedApplication? Application,
    IReadOnlyList<string> Messages);
public sealed record ApplicationInstallTransaction(
    string TransactionId, ApplicationInstallTransactionState State,
    DateTimeOffset StartedAtUtc, DateTimeOffset? CompletedAtUtc,
    ApplicationInstallManifest Manifest, IReadOnlyList<string> Messages);
public sealed record ApplicationInstallResult(
    ApplicationInstallTransactionState State, ApplicationInstallOutcome Outcome,
    ApplicationRebootStatus RebootStatus, ApplicationInstallTransaction Transaction,
    ApplicationInstallerResult? InstallerResult, ApplicationInstallVerification? Verification,
    ApplicationProvenance Provenance, IReadOnlyList<string> Audit);

public interface IApplicationTransactionGuard : IDisposable
{
    bool TryAcquire(string applicationId, out IDisposable lease);
}

public sealed class InMemoryApplicationTransactionGuard : IApplicationTransactionGuard
{
    private static readonly HashSet<string> Active = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();
    public bool TryAcquire(string applicationId, out IDisposable lease)
    {
        lock (Gate)
        {
            if (!Active.Add(applicationId)) { lease = NoopLease.Instance; return false; }
        }
        lease = new Lease(applicationId);
        return true;
    }
    public void Dispose() { }
    private sealed class Lease : IDisposable
    {
        private readonly string _id;
        public Lease(string id) => _id = id;
        public void Dispose() { lock (Gate) Active.Remove(_id); }
    }
    private sealed class NoopLease : IDisposable
    {
        public static readonly NoopLease Instance = new();
        public void Dispose() { }
    }
}
