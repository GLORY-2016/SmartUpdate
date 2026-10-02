using SmartUpdate.Engine.Decision;
using SmartUpdate.Engine.Intelligence;
using SmartUpdate.Engine.Matching;

namespace SmartUpdate.Engine.Acquisition;

/// <summary>
/// Acquires a package only after the Phase 2/3/5 safety gates have passed.
/// This component never executes, installs, or changes a driver.
/// </summary>
public sealed class DriverPackageAcquisitionEngine
{
    private readonly IPackageDownloadTransport _transport;
    private readonly DriverPackageValidator _validator;
    private readonly TrustedSourcePolicy _trustedSources;
    private readonly IValidatedPackageCache? _cache;
    private readonly PackageAcquisitionOptions _options;

    public DriverPackageAcquisitionEngine(
        IPackageDownloadTransport transport,
        TrustedSourcePolicy trustedSources,
        DriverPackageValidator? validator = null,
        IValidatedPackageCache? cache = null,
        PackageAcquisitionOptions? options = null)
    {
        _transport = transport;
        _trustedSources = trustedSources;
        _validator = validator ?? new DriverPackageValidator();
        _cache = cache;
        _options = options ?? PackageAcquisitionOptions.Default;
    }

    public Task<DriverPackageAcquisitionResult> AcquireAsync(
        DriverUpdateDecision decision, DeviceIdentity device,
        string? expectedSha256 = null, CancellationToken cancellationToken = default) =>
        AcquireCoreAsync(decision, null, device, expectedSha256, cancellationToken);

    public Task<DriverPackageAcquisitionResult> AcquireAsync(
        DriverIntelligenceDecision intelligence, DeviceIdentity device,
        string? expectedSha256 = null, CancellationToken cancellationToken = default) =>
        AcquireCoreAsync(intelligence.Decision, intelligence, device, expectedSha256, cancellationToken);

    public Task<DriverPackageAcquisitionResult> AcquireAsync(
        DriverUpdateDecision decision, DriverIntelligenceDecision? intelligence,
        DeviceIdentity device, string? expectedSha256 = null,
        CancellationToken cancellationToken = default) =>
        AcquireCoreAsync(decision, intelligence, device, expectedSha256, cancellationToken);

    private async Task<DriverPackageAcquisitionResult> AcquireCoreAsync(
        DriverUpdateDecision decision, DriverIntelligenceDecision? intelligence,
        DeviceIdentity device, string? expectedSha256, CancellationToken cancellationToken)
    {
        var gate = CheckGate(decision, intelligence);
        if (gate is not null)
            return new(PackageAcquisitionStatus.Blocked, null, null, null, new[] { gate });
        var downloadUrl = decision.Candidate.PackageDownloadUrl!;
        var provenance = new PackageProvenance(decision.Candidate.CandidateId,
            decision.Candidate.SourceType, decision.Candidate.SourceIdentifier,
            decision.Candidate.SourceUrl, downloadUrl, expectedSha256, DateTimeOffset.UtcNow);
        if (!TrustedSourceValidator.TryValidate(downloadUrl, _trustedSources,
                out var source, out var urlError))
            return new(PackageAcquisitionStatus.InvalidUrl, null, null, provenance, new[] { urlError });
        if (!string.IsNullOrWhiteSpace(expectedSha256) &&
            !IsSha256(expectedSha256))
            return new(PackageAcquisitionStatus.InvalidRequest, null, null, provenance,
                new[] { "Expected SHA-256 must contain exactly 64 hexadecimal characters." });

        using var timeout = _options.Timeout is { } duration
            ? new CancellationTokenSource(duration) : null;
        using var linked = timeout is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var token = linked.Token;
        try
        {
            var expected = string.IsNullOrWhiteSpace(expectedSha256)
                ? null : expectedSha256.Trim().Replace("-", string.Empty).ToLowerInvariant();
            if (_cache is not null && _options.CacheValidatedPackages && expected is not null &&
                await _cache.TryGetAsync(expected, token).ConfigureAwait(false))
            {
                var cachedPath = await _cache.GetPathAsync(expected, token).ConfigureAwait(false);
                if (cachedPath is not null)
                {
                    var cachedValidation = await _validator.ValidateAsync(cachedPath,
                        new PackageValidationOptions(_options.MaximumPackageSizeBytes, expected,
                            _options.RequirePackageSignature, _options.AllowUnknownPackageIdentity),
                        new PackageValidationContext(device, decision.Candidate), token).ConfigureAwait(false);
                    if (cachedValidation.IsValid)
                        return new(PackageAcquisitionStatus.Cached, cachedValidation, cachedPath,
                            WithSigner(provenance, cachedValidation), new[] { $"Validated package cache hit ({source!.Name})." });
                }
            }

            var stagingRoot = _options.StagingDirectory ?? PackageAcquisitionOptions.Default.StagingDirectory!;
            Directory.CreateDirectory(stagingRoot);
            var stagingDirectory = Path.Combine(stagingRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stagingDirectory);
            var stagingPath = Path.Combine(stagingDirectory, SafeFileName(downloadUrl));
            try
            {
                var response = await _transport.DownloadAsync(downloadUrl, token).ConfigureAwait(false);
                await using var content = response.Content;
                if (response.ContentLength is > 0 and var contentLength &&
                    contentLength > _options.MaximumPackageSizeBytes)
                    return FailureCleanup(stagingDirectory, PackageAcquisitionStatus.SizeLimitExceeded,
                        "Package exceeds the configured maximum size before download.", provenance);
                await CopyWithLimitAsync(content, stagingPath,
                    _options.MaximumPackageSizeBytes, token).ConfigureAwait(false);
                var validation = await _validator.ValidateAsync(stagingPath,
                    new PackageValidationOptions(_options.MaximumPackageSizeBytes, expected,
                        _options.RequirePackageSignature, _options.AllowUnknownPackageIdentity),
                    new PackageValidationContext(device, decision.Candidate), token).ConfigureAwait(false);
                if (!validation.IsValid)
                    return FailureCleanup(stagingDirectory,
                        validation.Status == PackageValidationStatus.Cancelled
                            ? PackageAcquisitionStatus.Cancelled : PackageAcquisitionStatus.Failed,
                        validation.Errors.ToArray(), validation, provenance);
                if (_cache is not null && _options.CacheValidatedPackages && expected is not null)
                    await _cache.PutAsync(expected, stagingPath, token).ConfigureAwait(false);
                return new(PackageAcquisitionStatus.Downloaded, validation, stagingPath,
                    WithSigner(provenance, validation), validation.Warnings);
            }
            catch
            {
                TryDelete(stagingDirectory);
                throw;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(PackageAcquisitionStatus.Cancelled, null, null, provenance,
                new[] { "Package acquisition was cancelled." });
        }
        catch (OperationCanceledException)
        {
            return new(PackageAcquisitionStatus.TimedOut, null, null, provenance,
                new[] { "Package acquisition timed out." });
        }
        catch (PackageSizeLimitException exception)
        {
            return new(PackageAcquisitionStatus.SizeLimitExceeded, null, null, provenance,
                new[] { exception.Message });
        }
        catch (HttpRequestException exception)
        {
            return new(PackageAcquisitionStatus.NetworkError, null, null, provenance,
                new[] { $"Package source request failed: {exception.Message}" });
        }
        catch (Exception exception)
        {
            return new(PackageAcquisitionStatus.Failed, null, null, provenance,
                new[] { $"Package acquisition failed: {exception.Message}" });
        }
    }

    private static string? CheckGate(DriverUpdateDecision decision, DriverIntelligenceDecision? intelligence)
    {
        if (decision.Compatibility != CompatibilityStatus.Compatible)
            return "Acquisition blocked: candidate compatibility is not established.";
        if (!decision.EligibleForUpdateConsideration ||
            decision.State is not (DecisionState.RecommendedUpdate or DecisionState.UpdateAvailable
                or DecisionState.OptionalUpdate))
            return "Acquisition blocked: Phase 3 did not mark this candidate eligible.";
        if (intelligence is not null && (!intelligence.Actionable || !intelligence.DecisionEligible))
            return "Acquisition blocked: Phase 5 did not mark this candidate actionable.";
        if (decision.Candidate.PackageDownloadUrl is null)
            return "Acquisition blocked: candidate has no package download URL.";
        return null;
    }

    private static async Task CopyWithLimitAsync(Stream source, string path, long maximum,
        CancellationToken cancellationToken)
    {
        await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[128 * 1024];
        long total = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maximum)
                throw new PackageSizeLimitException("Package exceeds the configured maximum size.");
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
    }

    private static string SafeFileName(Uri uri)
    {
        var name = Path.GetFileName(uri.AbsolutePath);
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..")
            return "package.pkg";
        var extension = Path.GetExtension(name);
        return extension.Length is > 0 and <= 8 ? name : "package.pkg";
    }

    private static bool IsSha256(string value) =>
        value.Trim().Replace("-", string.Empty).Length == 64 &&
        value.Trim().Replace("-", string.Empty).All(Uri.IsHexDigit);

    private static DriverPackageAcquisitionResult FailureCleanup(
        string stagingDirectory, PackageAcquisitionStatus status, string message,
        PackageProvenance? provenance = null, PackageValidationResult? validation = null)
    {
        TryDelete(stagingDirectory);
        return new(status, validation, null, provenance, new[] { message });
    }

    private static DriverPackageAcquisitionResult FailureCleanup(
        string stagingDirectory, PackageAcquisitionStatus status, IReadOnlyList<string> messages,
        PackageValidationResult validation, PackageProvenance? provenance)
    {
        TryDelete(stagingDirectory);
        return new(status, validation, null, provenance, messages);
    }

    private static void TryDelete(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
        catch { /* cleanup is best effort; no package is exposed from a failed operation */ }
    }

    private static PackageProvenance WithSigner(
        PackageProvenance provenance, PackageValidationResult validation) =>
        provenance with { SignerSubject = validation.SignerSubject };

    private sealed class PackageSizeLimitException : Exception
    {
        public PackageSizeLimitException(string message) : base(message) { }
    }
}
