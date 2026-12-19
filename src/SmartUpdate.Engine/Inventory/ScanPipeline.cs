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

    public Task<SystemScanResult> RunAsync(CancellationToken cancellationToken = default) =>
        RunWithProgressAsync(null, cancellationToken);

    public async Task<SystemScanResult> RunWithProgressAsync(Action<string, int>? progress,
        CancellationToken cancellationToken = default)
    {
        var inventory = await _collector.CollectAsync(cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Invoke("Matching inventory", 30);
        var driverTask = _drivers.RunAsync(inventory, cancellationToken);
        var applicationTask = _applications.DiscoverAsync(new ApplicationDiscoveryRequest(), cancellationToken);
        if (!driverTask.IsCompleted || !applicationTask.IsCompleted)
        {
            progress?.Invoke("Checking update sources", 40);
            await Task.WhenAny(driverTask, applicationTask).ConfigureAwait(false);
            if (!driverTask.IsCompleted) progress?.Invoke("Waiting for drivers", 55);
            if (!applicationTask.IsCompleted) progress?.Invoke("Waiting for applications", 55);
        }
        await Task.WhenAll(driverTask, applicationTask).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var applications = await applicationTask.ConfigureAwait(false);
        var drivers = await driverTask.ConfigureAwait(false);
        progress?.Invoke("Comparing versions", 65);
        var intelligence = new ApplicationIntelligenceEngine();
        var matcher = new ApplicationMatchingEngine();
        var evaluator = new ApplicationDecisionEngine();
        var byId = applications.Candidates.ToLookup(c => c.PackageManagerId, StringComparer.OrdinalIgnoreCase);
        var byName = applications.Candidates.ToLookup(c =>
            ApplicationIdentityNormalizer.DisplayKey(c.Name), StringComparer.OrdinalIgnoreCase);
        var evaluations = new List<ApplicationDecisionResult>();
        foreach (var installed in inventory.NormalizedInventory.Applications)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var related = string.IsNullOrWhiteSpace(installed.PackageManagerIdentity)
                ? byName[ApplicationIdentityNormalizer.InstalledDisplayKey(installed)]
                    .Concat(byName[ApplicationIdentityNormalizer.DisplayKey(installed.ProductName)]).Distinct()
                : byId[installed.PackageManagerIdentity];
            evaluations.Add(evaluator.Evaluate(matcher.Match(installed, related)));
        }
        var decisions = evaluations.SelectMany(e => intelligence.Evaluate(e).Decisions).ToArray();
        return new SystemScanResult(inventory, drivers,
            new ApplicationIntelligenceResult(decisions, decisions.Length), applications)
            { ApplicationEvaluations = evaluations };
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
    ApplicationDiscoveryResult ApplicationDiscovery)
{
    public IReadOnlyList<ApplicationDecisionResult> ApplicationEvaluations { get; init; } = [];
}
