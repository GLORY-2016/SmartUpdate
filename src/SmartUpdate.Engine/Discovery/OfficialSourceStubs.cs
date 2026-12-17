using SmartUpdate.Engine.Matching;

namespace SmartUpdate.Engine.Discovery;

public sealed class MicrosoftUpdateCatalogDiscoverySource : IDriverDiscoverySource
{
    public string SourceName => "Microsoft Update Catalog";

    public Task<DriverDiscoverySourceResult> DiscoverAsync(
        DriverDiscoveryRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new DriverDiscoverySourceResult(SourceName,
            DiscoverySourceStatus.SourceUnavailable, Array.Empty<DriverCandidate>(),
            new[]
            {
                "Microsoft Update Catalog does not expose a supported public driver-search API for this integration.",
                "No catalog scraping or fabricated query result was attempted."
            }, TimeSpan.Zero));
    }

}

public sealed class WindowsUpdateDriverDiscoverySource : IDriverDiscoverySource
{
    public const string Name = "Windows Update Agent";
    private readonly IMicrosoftDriverDiscoveryProvider _provider;
    public WindowsUpdateDriverDiscoverySource(IMicrosoftDriverDiscoveryProvider? provider = null) =>
        _provider = provider ?? new WindowsUpdateAgentProvider();
    public string SourceName => Name;

    public async Task<DriverDiscoverySourceResult> DiscoverAsync(
        DriverDiscoveryRequest request, CancellationToken cancellationToken = default)
    {
        var result = await _provider.SearchAsync(request, cancellationToken).ConfigureAwait(false);
        return new(SourceName, result.Status, result.Candidates, result.Warnings, result.Duration);
    }
}

public sealed class LenovoDriverDiscoverySource : IDriverDiscoverySource
{
    public string SourceName => "Lenovo Support";

    public Task<DriverDiscoverySourceResult> DiscoverAsync(
        DriverDiscoveryRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new DriverDiscoverySourceResult(SourceName,
            DiscoverySourceStatus.SourceUnavailable, Array.Empty<DriverCandidate>(),
            new[]
            {
                "Lenovo support discovery requires a supported model-specific endpoint or authenticated service.",
                "No unofficial mirror, guessed URL, or download request was used."
            }, TimeSpan.Zero));
    }
}
