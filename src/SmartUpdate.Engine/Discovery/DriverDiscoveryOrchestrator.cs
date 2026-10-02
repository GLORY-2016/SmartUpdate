using SmartUpdate.Engine.Decision;
using SmartUpdate.Engine.Matching;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Intelligence;

namespace SmartUpdate.Engine.Discovery;

public sealed record DriverDiscoveryPipelineResult(
    DriverDiscoveryResult Discovery,
    IReadOnlyList<DriverMatchResult> Matches,
    IReadOnlyList<DriverUpdateEvaluation> Decisions,
    DriverIntelligenceReport Intelligence)
{
    public DriverDiscoveryPipelineResult(
        DriverDiscoveryResult discovery,
        IReadOnlyList<DriverMatchResult> matches,
        IReadOnlyList<DriverUpdateEvaluation> decisions)
        : this(discovery, matches, decisions, DriverIntelligenceReport.Empty)
    {
    }
}

public sealed class DriverDiscoveryOrchestrator
{
    private readonly DriverDiscoveryEngine _discovery;
    private readonly DriverUpdateDecisionEngine _decision;
    private readonly DriverIntelligenceEngine _intelligence;

    public DriverDiscoveryOrchestrator(
        DriverDiscoveryEngine discovery, DriverUpdateDecisionEngine? decision = null,
        DriverIntelligenceEngine? intelligence = null)
    {
        _discovery = discovery;
        _decision = decision ?? new DriverUpdateDecisionEngine();
        _intelligence = intelligence ?? new DriverIntelligenceEngine();
    }

    public async Task<DriverDiscoveryPipelineResult> RunAsync(
        NormalizedDevice device, OperatingSystemInfo operatingSystem,
        CancellationToken cancellationToken = default)
    {
        var identity = new DeviceIdentity(device.DeviceInstanceId, device.Name, device.Manufacturer,
            device.PnpClass, device.HardwareIds, device.CompatibleIds,
            operatingSystem.Architecture ?? string.Empty, operatingSystem.Version, operatingSystem.Build);
        var discovery = await _discovery.DiscoverAsync(identity, cancellationToken).ConfigureAwait(false);
        var matching = new DriverMatchingEngine(new EmptyCandidateSource())
            .MatchDevice(device, operatingSystem, discovery.Candidates);
        var matches = new[] { matching };
        var decisions = matches.Select(_decision.Evaluate).ToArray();
        var intelligence = await _intelligence.EvaluateAsync(
            new DriverUpdateReport(decisions.Length, decisions.SelectMany(item => item.Decisions).Count(),
                decisions.SelectMany(item => item.Decisions)
                    .GroupBy(item => item.State)
                    .ToDictionary(group => group.Key, group => group.Count()),
                decisions.SelectMany(item => item.Decisions)
                    .Count(item => item.Reasons.Any(reason => reason.Rule == "MissingMetadata")),
                decisions), cancellationToken).ConfigureAwait(false);
        return new DriverDiscoveryPipelineResult(discovery, matches, decisions, intelligence);
    }

    private sealed class EmptyCandidateSource : IDriverCandidateSource
    {
        public IReadOnlyList<DriverCandidate> GetCandidates(DeviceIdentity device) =>
            Array.Empty<DriverCandidate>();
    }
}
