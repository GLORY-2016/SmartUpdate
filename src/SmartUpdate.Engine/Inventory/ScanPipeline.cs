using SmartUpdate.Engine.Applications;
using SmartUpdate.Engine.Discovery;

namespace SmartUpdate.Engine.Inventory;

/// <summary>
/// Shared read-only scan composition for all clients.
/// </summary>
public interface IScanPipeline
{
    Task<SystemScanResult> RunAsync(CancellationToken cancellationToken = default);
}

public sealed class ScanPipeline : IScanPipeline
{
    private readonly IInventoryCollector _collector;
    private readonly DriverScanPipeline _drivers;
    private readonly ApplicationDiscoveryEngine _applications;

    public ScanPipeline(
        IInventoryCollector? collector = null,
        IEnumerable<IDriverDiscoverySource>? driverSources = null,
        IEnumerable<IApplicationDiscoverySource>? applicationSources = null)
    {
        _collector = collector ?? new WindowsInventoryCollector();
        _drivers = new DriverScanPipeline(driverSources);
        _applications = new ApplicationDiscoveryEngine(applicationSources ??
            ApplicationProviderFactory.CreateDiscoverySources());
    }

    public async Task<SystemScanResult> RunAsync(
        CancellationToken cancellationToken = default)
    {
        var inventory = await _collector.CollectAsync(cancellationToken)
            .ConfigureAwait(false);
        var drivers = await _drivers.RunAsync(inventory, cancellationToken)
            .ConfigureAwait(false);
        var applications = await _applications.DiscoverAsync(
            new ApplicationDiscoveryRequest(), cancellationToken).ConfigureAwait(false);
        var intelligence = new ApplicationIntelligenceEngine();
        var decisions = inventory.NormalizedInventory.Applications
            .SelectMany(installed =>
            {
                var matching = new ApplicationMatchingEngine().Match(installed, applications.Candidates);
                var evaluated = new ApplicationDecisionEngine().Evaluate(matching);
                return intelligence.Evaluate(evaluated).Decisions;
            }).ToArray();
        return new SystemScanResult(inventory, drivers,
            new ApplicationIntelligenceResult(decisions, decisions.Length), applications);
    }
}

public static class ScanPipelineFactory
{
    public static IScanPipeline Create(IInventoryCollector? collector = null) =>
        new ScanPipeline(collector);
}

public sealed record SystemScanResult(
    SystemInventory Inventory,
    DriverScanPipelineResult Drivers,
    ApplicationIntelligenceResult ApplicationReport,
    ApplicationDiscoveryResult ApplicationDiscovery);
