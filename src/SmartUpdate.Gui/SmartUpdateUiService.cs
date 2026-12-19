using SmartUpdate.Engine.Applications;
using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Installation;
using SmartUpdate.Engine.Health;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Orchestration;
using System.IO;
using System.Text.Json;

namespace SmartUpdate.Gui;

public sealed class SmartUpdateUiService
{
    private readonly IInventoryCollector _collector;
    private readonly IScanPipeline _scanPipeline;
    private readonly IInventorySnapshotStore _snapshotStore;
    private readonly DeviceHealth _health;

    public SmartUpdateUiService(
        IInventoryCollector? collector = null,
        IScanPipeline? scanPipeline = null,
        IInventorySnapshotStore? snapshotStore = null, DeviceHealth? health = null)
    {
        _collector = collector ?? new WindowsInventoryCollector();
        _scanPipeline = scanPipeline ?? ScanPipelineFactory.Create(_collector);
        _snapshotStore = snapshotStore ?? new FileInventorySnapshotStore();
        _health = health ?? new DeviceHealth();
    }

    public string? LastSnapshotPath { get; private set; }
    public string SnapshotStatus { get; private set; } = "No local scan has been saved yet.";

    public async Task<UiScanResult> ScanAsync(CancellationToken cancellationToken = default)
    {
        return await ScanAsync(null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<UiScanResult> ScanAsync(
        IProgress<UiProgress>? progress, CancellationToken cancellationToken = default, bool localOnly = false)
    {
        progress?.Report(new UiProgress("Reading inventory", 5));
        var pipeline = localOnly ? new ScanPipeline(_collector, [], []) : _scanPipeline;
        var result = pipeline is ScanPipeline standard
            ? await standard.RunWithProgressAsync((s, p) => progress?.Report(new(s, p)), cancellationToken).ConfigureAwait(false)
            : await pipeline.RunAsync(cancellationToken).ConfigureAwait(false);
        progress?.Report(new UiProgress("Checking local files", 75));
        var inspection = await Task.Run(() => _health.InspectWithCoverage(result.Inventory, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        var inventory = result.Inventory with
        {
            UnreadableFileChecks = inspection.UnreadablePaths,
            CollectionWarnings = inspection.UnreadablePaths == 0 ? result.Inventory.CollectionWarnings :
                [.. result.Inventory.CollectionWarnings,
                    $"Could not inspect {inspection.UnreadablePaths} of {inspection.CheckedPaths} local paths. Their status is unknown."]
        };
        var history = new HistoryResult([], 0);
        string? historyWarning = null;
        if (_snapshotStore is IScanHistoryStore historyStore)
        {
            progress?.Report(new UiProgress("Reading local history", 85));
            try
            {
                history = await historyStore.ReadBeforeAsync(result.Inventory.CollectedAtUtc, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { historyWarning = "Scan history could not be read."; }
        }
        progress?.Report(new UiProgress("Saving snapshot", 95));
        try
        {
            LastSnapshotPath = _snapshotStore is IScanHistoryStore store
                ? await store.SaveWithFindingsAsync(inventory, inspection.Findings, cancellationToken).ConfigureAwait(false)
                : await _snapshotStore.SaveAsync(inventory, cancellationToken).ConfigureAwait(false);
            SnapshotStatus = $"Scan saved on this device: {LastSnapshotPath}";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LastSnapshotPath = null;
            SnapshotStatus = $"Local save failed: {exception.Message}";
        }
        progress?.Report(new UiProgress("Scan complete", 100));
        return new UiScanResult(inventory, result.Drivers, result.ApplicationReport,
            result.ApplicationDiscovery)
        {
            CheckedPaths = inspection.CheckedPaths, Findings = inspection.Findings,
            ApplicationEvaluations = result.ApplicationEvaluations, LocalOnly = localOnly,
            History = history, HistoryWarning = historyWarning
        };
    }

    public OrchestrationPlan BuildPlan(UiScanResult scan)
    {
        var plan = new OrchestrationPlanBuilder().Build(new OrchestrationInput(
            scan.Drivers.Intelligence, Array.Empty<ValidatedDriverPackage>(),
            scan.ApplicationReport,
            Array.Empty<(ApplicationInstallManifest, ApplicationPackageAcquisitionResult)>(),
            scan.ApplicationDiscovery));
        return plan;
    }

    public async Task<OrchestrationResult> ExecutePlanAsync(
        OrchestrationPlan plan, CancellationToken cancellationToken = default)
    {
        return await ExecutePlanAsync(plan, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<OrchestrationResult> ExecutePlanAsync(
        OrchestrationPlan plan, IProgress<UiProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        progress?.Report(new UiProgress("Starting installation transaction", 0));
        var driverEngine = new DriverInstallationEngine(
            new WindowsPnPUtilDriverInstaller(),
            new WindowsDeviceStateProvider(_collector),
            new SnapshotPostInstallVerifier(),
            new ExplicitInstallationAuthorization(),
            new WindowsInstallationEnvironment());
        var applicationEngine = new ApplicationInstallationEngine(
            new WindowsMsiApplicationInstaller(),
            new ApplicationInventoryAdapter(_collector.CollectAsync),
            new ExplicitApplicationInstallationAuthorization(),
            new WindowsApplicationInstallationEnvironment());
        var result = await new OrchestrationExecutionEngine(driverEngine, applicationEngine)
            .ExecuteAsync(plan, true, cancellationToken).ConfigureAwait(false);
        progress?.Report(new UiProgress($"Execution {result.State}", 100));
        return result;
    }

    public string ExportAuditJson(IEnumerable<AuditRow> entries) =>
        JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true });
}

public sealed record UiScanResult(
    SystemInventory Inventory,
    DriverScanPipelineResult Drivers,
    ApplicationIntelligenceResult ApplicationReport,
    ApplicationDiscoveryResult ApplicationDiscovery)
{
    public HistoryResult History { get; init; } = new([], 0);
    public string? HistoryWarning { get; init; }
    public bool LocalOnly { get; init; }
    public int CheckedPaths { get; init; }
    public IReadOnlyList<HealthFinding> Findings { get; init; } = [];
    public IReadOnlyList<ApplicationDecisionResult> ApplicationEvaluations { get; init; } = [];
}

public sealed record UiProgress(string Status, int Percent);

public interface IUiDialogService
{
    bool Confirm(string title, string message);
    void ShowError(string message);
}

public sealed class WpfUiDialogService : IUiDialogService
{
    public bool Confirm(string title, string message) =>
        System.Windows.MessageBox.Show(message, title, System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Warning, System.Windows.MessageBoxResult.No) == System.Windows.MessageBoxResult.Yes;

    public void ShowError(string message) =>
        System.Windows.MessageBox.Show(message, "SmartUpdate error",
            System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
}
