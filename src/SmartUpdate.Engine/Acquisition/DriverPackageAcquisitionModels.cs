using SmartUpdate.Engine.Decision;
using SmartUpdate.Engine.Intelligence;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;

namespace SmartUpdate.Engine.Acquisition;

public enum PackageIdentityKind { Unknown, Inf, Archive, Executable }
public enum PackageSignatureStatus
{
    NotChecked,
    Signed,
    Unsigned,
    Unknown,
    [Obsolete("Use Signed.")]
    Valid = Signed,
    [Obsolete("Use Unsigned.")]
    Invalid = Unsigned
}
public enum PackageValidationStatus
{
    Valid, HashMismatch, InvalidSignature, MetadataMismatch, HardwareMismatch,
    ArchitectureMismatch, OsMismatch, CorruptPackage, UnsupportedPackage,
    Unknown, Invalid, Cancelled, TimedOut
}
public enum PackageAcquisitionStatus
{
    Blocked, InvalidRequest, InvalidUrl, Downloaded, Cached, Failed, NetworkError,
    HttpError, SizeLimitExceeded, WriteError, Cancelled, TimedOut
}

public sealed record TrustedSource(
    string Name,
    IReadOnlySet<string> Hosts,
    bool AllowSubdomains = false)
{
    public static TrustedSource Exact(string name, params string[] hosts) =>
        new(name, new HashSet<string>(hosts, StringComparer.OrdinalIgnoreCase));
}

public sealed record TrustedSourcePolicy(
    IReadOnlyList<TrustedSource> Sources,
    bool RequireHttps = true)
{
    public static TrustedSourcePolicy Empty { get; } = new(Array.Empty<TrustedSource>());
}

public sealed record PackageAcquisitionOptions(
    string? StagingDirectory = null,
    long MaximumPackageSizeBytes = 512L * 1024 * 1024,
    TimeSpan? Timeout = null,
    bool RequirePackageSignature = true,
    bool AllowUnknownPackageIdentity = false,
    bool CacheValidatedPackages = true)
{
    public static PackageAcquisitionOptions Default { get; } = new(
        Path.Combine(Path.GetTempPath(), "SmartUpdate.Engine", "staging"));
}

public sealed record PackageDownloadResponse(
    Stream Content,
    long? ContentLength = null,
    string? ContentType = null);

public interface IPackageDownloadTransport
{
    Task<PackageDownloadResponse> DownloadAsync(Uri uri, CancellationToken cancellationToken = default);
}

public interface IPackageSignatureVerifier
{
    Task<PackageSignatureStatus> VerifyAsync(
        string packagePath, PackageIdentityKind identity, CancellationToken cancellationToken = default);
}

public sealed record PackageSignatureVerification(
    PackageSignatureStatus Status,
    string? SignerSubject = null,
    string? FailureReason = null);

public interface IDetailedPackageSignatureVerifier
{
    Task<PackageSignatureVerification> VerifyDetailedAsync(
        string packagePath, PackageIdentityKind identity, CancellationToken cancellationToken = default);
}

public sealed class UnknownPackageSignatureVerifier : IPackageSignatureVerifier
{
    public Task<PackageSignatureStatus> VerifyAsync(
        string packagePath, PackageIdentityKind identity, CancellationToken cancellationToken = default) =>
        Task.FromResult(PackageSignatureStatus.Unknown);
}

public sealed record PackageMetadata(
    string? InfName,
    string? Provider,
    string? Version,
    string? Architecture,
    string? OsVersion,
    string? OsBuild,
    IReadOnlyList<NormalizedHardwareId> HardwareIds,
    string? PackageIdentity,
    IReadOnlyList<string> Warnings)
{
    public static PackageMetadata Empty { get; } = new(
        null, null, null, null, null, null, Array.Empty<NormalizedHardwareId>(), null, Array.Empty<string>());
}

public sealed record PackageValidationResult(
    PackageValidationStatus Status,
    PackageIdentityKind Identity,
    PackageSignatureStatus Signature,
    string Sha256,
    long SizeBytes,
    string? StagedPath,
    PackageMetadata Metadata,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings,
    DriverMatch? HardwareMatch)
{
    public bool IsValid => Status == PackageValidationStatus.Valid;
    public string? ExpectedSha256 { get; init; }
    public string? SignerSubject { get; init; }
}

public sealed record PackageProvenance(
    string CandidateId,
    string SourceType,
    string? SourceIdentifier,
    Uri? SourceUrl,
    Uri DownloadUrl,
    string? ExpectedSha256,
    DateTimeOffset AcquiredAtUtc)
{
    public string? SignerSubject { get; init; }
}

public sealed record DriverPackageAcquisitionResult(
    PackageAcquisitionStatus Status,
    PackageValidationResult? Validation,
    string? PackagePath,
    PackageProvenance? Provenance,
    IReadOnlyList<string> Messages)
{
    public bool IsUsable => Status is PackageAcquisitionStatus.Downloaded or PackageAcquisitionStatus.Cached
                            && Validation?.IsValid == true;
}

public sealed record PackageValidationContext(
    DeviceIdentity Device,
    DriverCandidate Candidate);

public interface IValidatedPackageCache
{
    Task<bool> TryGetAsync(string sha256, CancellationToken cancellationToken = default);
    Task<string?> GetPathAsync(string sha256, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);
    Task PutAsync(string sha256, string packagePath, CancellationToken cancellationToken = default);
}

public sealed class InMemoryValidatedPackageCache : IValidatedPackageCache
{
    private readonly Dictionary<string, string> _packages = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public Task<bool> TryGetAsync(string sha256, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PackageCacheKeys.ValidateHash(sha256);
        lock (_gate) return Task.FromResult(_packages.TryGetValue(sha256, out var path) && File.Exists(path));
    }
    public Task<string?> GetPathAsync(string sha256, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PackageCacheKeys.ValidateHash(sha256);
        lock (_gate) return Task.FromResult(_packages.TryGetValue(sha256, out var path) ? path : null);
    }

    public async Task PutAsync(string sha256, string packagePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PackageCacheKeys.ValidateHash(sha256);
        if (!File.Exists(packagePath))
            throw new FileNotFoundException("Validated package does not exist.", packagePath);
        await using var stream = File.OpenRead(packagePath);
        var actual = await System.Security.Cryptography.SHA256.HashDataAsync(stream, cancellationToken);
        if (!Convert.ToHexString(actual).Equals(sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Validated cache key does not match package content.");
        lock (_gate) _packages[sha256] = packagePath;
    }
}

public sealed class FileValidatedPackageCache : IValidatedPackageCache
{
    private readonly string _directory;
    public FileValidatedPackageCache(string directory) => _directory = directory;
    public async Task<bool> TryGetAsync(string sha256, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PackageCacheKeys.ValidateHash(sha256);
        var path = Path.Combine(_directory, sha256.ToLowerInvariant());
        if (!File.Exists(path)) return false;
        await using var stream = File.OpenRead(path);
        var actual = await System.Security.Cryptography.SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(actual).Equals(sha256, StringComparison.OrdinalIgnoreCase);
    }
    public Task<string?> GetPathAsync(string sha256, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PackageCacheKeys.ValidateHash(sha256);
        var path = Path.Combine(_directory, sha256.ToLowerInvariant());
        return Task.FromResult<string?>(File.Exists(path) ? path : null);
    }
    public async Task PutAsync(string sha256, string packagePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PackageCacheKeys.ValidateHash(sha256);
        Directory.CreateDirectory(_directory);
        var destination = Path.Combine(_directory, sha256.ToLowerInvariant());
        await using var source = File.OpenRead(packagePath);
        var actual = await System.Security.Cryptography.SHA256.HashDataAsync(source, cancellationToken);
        if (!Convert.ToHexString(actual).Equals(sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Validated cache key does not match package content.");
        source.Position = 0;
        await using var target = File.Create(destination);
        await source.CopyToAsync(target, cancellationToken);
    }

}

internal static class PackageCacheKeys
{
    public static void ValidateHash(string value)
    {
        if (value is null || value.Length != 64 || !value.All(Uri.IsHexDigit))
            throw new ArgumentException("Cache keys must be a SHA-256 hexadecimal digest.", nameof(value));
    }
}
