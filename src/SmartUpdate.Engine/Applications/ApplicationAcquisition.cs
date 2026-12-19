using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;

namespace SmartUpdate.Engine.Applications;

public sealed class ApplicationPackageAcquisitionEngine
{
    private readonly IApplicationDownloadTransport _transport;
    private readonly ApplicationPackageAcquisitionOptions _options;
    private readonly IReadOnlySet<string> _trustedHosts;

    public ApplicationPackageAcquisitionEngine(
        IApplicationDownloadTransport transport,
        ApplicationPackageAcquisitionOptions options,
        IEnumerable<string> trustedHosts)
    {
        _transport = transport;
        _options = options;
        _trustedHosts = new HashSet<string>(trustedHosts, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<ApplicationPackageAcquisitionResult> AcquireAsync(
        ApplicationCandidate candidate, CancellationToken cancellationToken = default)
    {
        if (candidate.DownloadUri is not { IsAbsoluteUri: true } ||
            !string.IsNullOrEmpty(candidate.DownloadUri.UserInfo) || !string.IsNullOrEmpty(candidate.DownloadUri.Fragment) ||
            !string.Equals(candidate.DownloadUri.Scheme, Uri.UriSchemeHttps,
                StringComparison.OrdinalIgnoreCase))
            return Blocked(ApplicationPackageStatus.InvalidUrl, candidate, "Only HTTPS package URLs are accepted.");
        if (!_trustedHosts.Contains(candidate.DownloadUri.Host))
            return Blocked(ApplicationPackageStatus.InvalidUrl, candidate, "Package host is not trusted.");
        if (string.IsNullOrWhiteSpace(candidate.ExpectedSha256) ||
            candidate.ExpectedSha256.Length != 64 || !candidate.ExpectedSha256.All(Uri.IsHexDigit))
            return Blocked(ApplicationPackageStatus.InvalidRequest, candidate,
                "A SHA-256 digest is required before staging a package.");

        Directory.CreateDirectory(_options.StagingDirectory);
        var path = Path.Combine(_options.StagingDirectory, Guid.NewGuid().ToString("N") + ".pkg");
        var provenance = new ApplicationProvenance(candidate.CandidateId, candidate.Source,
            candidate.DownloadUri, candidate.ExpectedSha256, DateTimeOffset.UtcNow);
        try
        {
            using var timeout = _options.Timeout is { } duration
                ? new CancellationTokenSource(duration) : null;
            using var linked = timeout is null ? null :
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            var token = linked?.Token ?? cancellationToken;
            var response = await _transport.DownloadAsync(candidate.DownloadUri, token).ConfigureAwait(false);
            await using var content = response.Content;
            if (response.ContentLength is > 0 && response.ContentLength > _options.MaximumPackageSizeBytes)
                return Blocked(ApplicationPackageStatus.SizeLimitExceeded, candidate, "Package exceeds size limit.");
            await using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 128 * 1024, FileOptions.SequentialScan))
            {
                var buffer = new byte[128 * 1024];
                long total = 0;
                int read;
                while ((read = await response.Content.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > _options.MaximumPackageSizeBytes)
                        throw new PackageTooLargeException();
                    await target.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                }
            }
            var hash = await ComputeHashAsync(path, token).ConfigureAwait(false);
            if (!hash.Equals(candidate.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                return Cleanup(path, ApplicationPackageStatus.HashMismatch, candidate, provenance,
                    "Downloaded package SHA-256 does not match the manifest.");
            var validation = ApplicationPackageValidator.Validate(path, candidate, hash);
            if (!validation.IsValid)
                return Cleanup(path, ApplicationPackageStatus.Blocked, candidate, provenance,
                    string.Join(" ", validation.Errors));
            return new ApplicationPackageAcquisitionResult(ApplicationPackageStatus.Downloaded, validation,
                path, provenance, new[] { "Package staged and hash verified; it was not executed." });
        }
        catch (PackageTooLargeException)
        {
            return Cleanup(path, ApplicationPackageStatus.SizeLimitExceeded, candidate, provenance, "Package exceeds size limit.");
        }
        catch (OperationCanceledException)
        {
            return Cleanup(path, cancellationToken.IsCancellationRequested
                ? ApplicationPackageStatus.Cancelled : ApplicationPackageStatus.TimedOut,
                candidate, provenance, "Package acquisition was cancelled or timed out.");
        }
        catch (HttpRequestException ex)
        {
            return Cleanup(path, ApplicationPackageStatus.NetworkError, candidate, provenance, ex.Message);
        }
        catch (IOException ex)
        {
            return Cleanup(path, ApplicationPackageStatus.Failed, candidate, provenance, ex.Message);
        }
    }

    private sealed class PackageTooLargeException : Exception;

    private static ApplicationPackageAcquisitionResult Blocked(ApplicationPackageStatus status,
        ApplicationCandidate candidate, string message) =>
        new(status, null, null, new ApplicationProvenance(candidate.CandidateId, candidate.Source,
            candidate.DownloadUri, candidate.ExpectedSha256, DateTimeOffset.UtcNow), new[] { message });

    private static ApplicationPackageAcquisitionResult Cleanup(string path, ApplicationPackageStatus status,
        ApplicationCandidate candidate, ApplicationProvenance provenance, string message)
    {
        TryDelete(path);
        return new(status, null, null, provenance, new[] { message });
    }

    private static async Task<string> ComputeHashAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
    }
    internal static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { }
    }

    public static void CleanupStagedPackage(ApplicationPackageAcquisitionResult result)
    {
        if (!string.IsNullOrWhiteSpace(result.PackagePath))
            TryDelete(result.PackagePath);
    }
}

public static class ApplicationPackageValidator
{
    public static ApplicationPackageValidation Validate(
        string path, ApplicationCandidate candidate, string? expectedHash = null)
    {
        var errors = new List<string>();
        if (!File.Exists(path))
            return new(ApplicationValidationStatus.Missing, ApplicationInstallerType.Unknown,
                ApplicationSignatureStatus.Unknown, string.Empty, 0, null,
                new[] { "Package file does not exist." }, Array.Empty<string>());
        var type = candidate.InstallerType != ApplicationInstallerType.Unknown
            ? candidate.InstallerType : FromExtension(path);
        var extensionType = FromExtension(path);
        if (extensionType == ApplicationInstallerType.Exe)
            errors.Add("Executable application packages are unsupported and fail closed.");
        if (candidate.InstallerType != ApplicationInstallerType.Unknown &&
            extensionType != ApplicationInstallerType.Unknown &&
            candidate.InstallerType != extensionType)
            errors.Add("Manifest installer type does not match the package extension.");
        if (type == ApplicationInstallerType.Unknown)
            errors.Add("Package type is unsupported.");
        var info = new FileInfo(path);
        using var stream = File.OpenRead(path);
        var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(expectedHash) &&
            !hash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            errors.Add("Package hash does not match the expected SHA-256.");
        if (type == ApplicationInstallerType.Archive && !ValidateArchive(path))
            errors.Add("Archive contains unsafe or duplicate entries.");
        var status = errors.Count == 0 ? ApplicationValidationStatus.Valid :
            errors.Any(error => error.Contains("hash", StringComparison.OrdinalIgnoreCase))
                ? ApplicationValidationStatus.HashMismatch : ApplicationValidationStatus.Unsupported;
        return new(status, type, ApplicationSignatureStatus.Unknown, hash, info.Length,
            status == ApplicationValidationStatus.Valid ? path : null, errors,
            new[] { "Package signature verification is abstracted and unknown by default." });
    }

    private static ApplicationInstallerType FromExtension(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".msi" => ApplicationInstallerType.Msi,
            ".msix" or ".appx" => ApplicationInstallerType.Msix,
            ".zip" => ApplicationInstallerType.Archive,
            ".exe" => ApplicationInstallerType.Exe,
            _ => ApplicationInstallerType.Unknown
        };

    private static bool ValidateArchive(string path)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in archive.Entries)
            {
                if (!names.Add(entry.FullName) || Path.IsPathRooted(entry.FullName) ||
                    entry.FullName.Split('/', '\\').Any(part => part == ".."))
                    return false;
            }
            return true;
        }
        catch (InvalidDataException) { return false; }
    }
}
