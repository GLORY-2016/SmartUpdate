using SmartUpdate.Engine.Decision;
using SmartUpdate.Engine.Intelligence;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;

namespace SmartUpdate.Engine.Discovery;

/// <summary>
/// Shared read-only driver scan pipeline used by CLI and GUI.
/// Discovery sources are queried once per inventory scan; matching remains per device.
/// </summary>
public sealed class DriverScanPipeline
{
    private readonly IReadOnlyList<IDriverDiscoverySource> _sources;

    public DriverScanPipeline(IEnumerable<IDriverDiscoverySource>? sources = null)
    {
        _sources = (sources ?? DefaultSources())
            .DistinctBy(source => source.SourceName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<DriverScanPipelineResult> RunAsync(
        SystemInventory inventory, CancellationToken cancellationToken = default)
    {
        var devices = inventory.NormalizedInventory.Devices
            .Where(device => device.Classification.Updateability == "Candidate" ||
                (device.Driver.ProblemCode is > 0 and not 22 and not 45 && device.HardwareIds.Count > 0))
            .ToArray();
        if (devices.Length == 0)
        {
            return new DriverScanPipelineResult(
                null, new DriverMatchingReport(0, 0, 0, 0, 0, 0, 0, 0,
                    Array.Empty<DriverMatchResult>()),
                new DriverUpdateReport(0, 0,
                    new Dictionary<DecisionState, int>(), 0,
                    Array.Empty<DriverUpdateEvaluation>()),
                DriverIntelligenceReport.Empty);
        }

        var operatingSystem = inventory.RawInventory.OperatingSystem;
        // WUA searches the whole machine. A problem device with no identifying
        // data must not invalidate the request for every subsequent device.
        var representative = ToIdentity(devices.FirstOrDefault(device =>
            device.HardwareIds.Count > 0 || device.CompatibleIds.Count > 0)
            ?? devices.FirstOrDefault(device => !string.IsNullOrWhiteSpace(device.Manufacturer))
            ?? devices[0], operatingSystem);
        var discovery = await new DriverDiscoveryEngine(_sources).DiscoverAsync(
            DriverDiscoveryRequest.From(representative), cancellationToken).ConfigureAwait(false);
        var matcher = new DriverMatchingEngine(new EmptyCandidateSource());
        var matches = devices
            .Select(device => matcher.MatchDevice(device, operatingSystem, discovery.Candidates))
            .ToArray();
        var matching = BuildMatchingReport(matches);
        var decisions = matches.Select(new DriverUpdateDecisionEngine().Evaluate).ToArray();
        var decisionReport = new DriverUpdateReport(
            decisions.Length, decisions.SelectMany(item => item.Decisions).Count(),
            decisions.SelectMany(item => item.Decisions)
                .GroupBy(item => item.State)
                .ToDictionary(group => group.Key, group => group.Count()),
            decisions.SelectMany(item => item.Decisions)
                .Count(item => item.Reasons.Any(reason => reason.Rule == "MissingMetadata")),
            decisions);
        var intelligence = await new DriverIntelligenceEngine().EvaluateAsync(
            decisionReport, cancellationToken).ConfigureAwait(false);
        return new DriverScanPipelineResult(discovery, matching, decisionReport, intelligence);
    }

    private static DeviceIdentity ToIdentity(NormalizedDevice device, OperatingSystemInfo os) =>
        new(device.DeviceInstanceId, device.Name, device.Manufacturer, device.PnpClass,
            device.HardwareIds, device.CompatibleIds, os.Architecture ?? string.Empty,
            os.Version, os.Build)
        { Importance = device.Importance };

    private static DriverMatchingReport BuildMatchingReport(
        IReadOnlyList<DriverMatchResult> results)
    {
        var matches = results.SelectMany(result => result.Candidates).ToArray();
        return new DriverMatchingReport(results.Count, matches.Length,
            matches.Count(match => match.Category == MatchCategory.ExactMatch),
            matches.Count(match => match.Category == MatchCategory.StrongMatch),
            matches.Count(match => match.Category == MatchCategory.CompatibleMatch),
            matches.Count(match => match.Category == MatchCategory.WeakMatch),
            matches.Count(match => match.Category == MatchCategory.Incompatible),
            results.Count(result => result.BestMatch is null), results);
    }

    private static IEnumerable<IDriverDiscoverySource> DefaultSources() =>
        new IDriverDiscoverySource[]
        {
            new WindowsUpdateDriverDiscoverySource()
        };

    private sealed class EmptyCandidateSource : IDriverCandidateSource
    {
        public IReadOnlyList<DriverCandidate> GetCandidates(DeviceIdentity device) =>
            Array.Empty<DriverCandidate>();
    }
}

public sealed record DriverScanPipelineResult(
    DriverDiscoveryResult? Discovery,
    DriverMatchingReport Matching,
    DriverUpdateReport Decisions,
    DriverIntelligenceReport Intelligence)
{
    public IReadOnlyList<DriverDiscoverySourceResult> SourceResults =>
        Discovery?.SourceResults ?? Array.Empty<DriverDiscoverySourceResult>();
}
