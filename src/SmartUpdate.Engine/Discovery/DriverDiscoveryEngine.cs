using SmartUpdate.Engine.Matching;

namespace SmartUpdate.Engine.Discovery;

public sealed class DriverDiscoveryEngine
{
    public const string ContractVersion = "1.0";
    private readonly IReadOnlyList<IDriverDiscoverySource> _sources;
    private readonly IDriverDiscoveryCache _cache;

    public DriverDiscoveryEngine(IEnumerable<IDriverDiscoverySource> sources, IDriverDiscoveryCache? cache = null)
    {
        _sources = sources.DistinctBy(source => source.SourceName, StringComparer.OrdinalIgnoreCase).ToArray();
        _cache = cache ?? new InMemoryDriverDiscoveryCache();
    }

    public async Task<DriverDiscoveryResult> DiscoverAsync(
        DeviceIdentity device, CancellationToken cancellationToken = default)
        => await DiscoverAsync(DriverDiscoveryRequest.From(device), cancellationToken)
            .ConfigureAwait(false);

    public async Task<DriverDiscoveryResult> DiscoverAsync(
        DriverDiscoveryRequest request, CancellationToken cancellationToken = default)
    {
        if (request.HardwareIds.Count == 0 && request.CompatibleIds.Count == 0 &&
            string.IsNullOrWhiteSpace(request.Manufacturer))
            return Invalid(request, "No hardware IDs, compatible IDs, or manufacturer evidence.");
        cancellationToken.ThrowIfCancellationRequested();
        if (_cache.TryGet(request, out var cached))
            return cached;

        var results = await Task.WhenAll(_sources.Select(async source =>
        {
            try { return await source.DiscoverAsync(request, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException ||
                ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                return new DriverDiscoverySourceResult(source.SourceName,
                    ex is TimeoutException or OperationCanceledException ? DiscoverySourceStatus.Timeout :
                    DiscoverySourceStatus.NetworkError, [], [ex.Message], TimeSpan.Zero);
            }
        })).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var candidates = Deduplicate(results.SelectMany(result => result.Candidates)).ToArray();
        var status = GetStatus(results, candidates);
        var warnings = results.SelectMany(result => result.Warnings).Distinct(StringComparer.Ordinal).ToArray();
        var discovery = new DriverDiscoveryResult(ContractVersion, request.Device, status,
            results.Select(result => result.SourceName).ToArray(), candidates, results, warnings,
            DateTimeOffset.UtcNow);
        if (status is DiscoveryStatus.Found or DiscoveryStatus.NotFound)
            _cache.Set(request, discovery);
        return discovery;
    }

    private static IReadOnlyList<DriverCandidate> Deduplicate(IEnumerable<DriverCandidate> candidates) =>
        candidates.GroupBy(candidate => Identity(candidate), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderBy(candidate => candidate.Source, StringComparer.OrdinalIgnoreCase).First())
            .ToArray();

    private static string Identity(DriverCandidate candidate)
    {
        // WUA often omits both INF and version. Two packages from one vendor
        // must not collapse into a single offer for the entire computer.
        if (!string.IsNullOrWhiteSpace(candidate.SourceIdentifier) &&
            candidate.SourceType.Equals("OfficialMicrosoft", StringComparison.OrdinalIgnoreCase))
            return $"wu:{candidate.SourceIdentifier}:{candidate.UpdateRevision}";
        if (!string.IsNullOrWhiteSpace(candidate.PackageIdentity))
            return "package:" + candidate.PackageIdentity;
        return $"candidate:{candidate.SourceType}:{candidate.CandidateId}";
    }

    private static DiscoveryStatus GetStatus(
        IReadOnlyList<DriverDiscoverySourceResult> results, IReadOnlyList<DriverCandidate> candidates)
    {
        if (candidates.Count > 0 && results.All(result => result.Status is DiscoverySourceStatus.Found or DiscoverySourceStatus.NotFound))
            return DiscoveryStatus.Found;
        if (candidates.Count > 0) return DiscoveryStatus.Partial;
        if (results.Count > 0 && results.All(result => result.Status == DiscoverySourceStatus.NotFound))
            return DiscoveryStatus.NotFound;
        if (results.Any(result => result.Status is DiscoverySourceStatus.SourceUnavailable or DiscoverySourceStatus.Timeout or DiscoverySourceStatus.NetworkError))
            return DiscoveryStatus.SourceUnavailable;
        return DiscoveryStatus.Unknown;
    }

    private static DriverDiscoveryResult Invalid(DriverDiscoveryRequest request, string warning) =>
        new(ContractVersion, request.Device, DiscoveryStatus.InvalidRequest, Array.Empty<string>(),
            Array.Empty<DriverCandidate>(), Array.Empty<DriverDiscoverySourceResult>(),
            new[] { warning }, DateTimeOffset.UtcNow);
}
