using SmartUpdate.Engine.Applications;
using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Installation;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Orchestration;
using System.Text.Json;

namespace SmartUpdate.Gui;

public sealed class SmartUpdateUiService
{
    private readonly IInventoryCollector _collector;
    private readonly IScanPipeline _scanPipeline;

    public SmartUpdateUiService(
        IInventoryCollector? collector = null,
        IScanPipeline? scanPipeline = null)
    {
        _collector = collector ?? new WindowsInventoryCollector();
        // Desktop scans inventory applications locally. WinGet discovery belongs to the CLI.
        _scanPipeline = scanPipeline ?? new ScanPipeline(_collector,
            applicationSources: [new WinGetApplicationDiscoverySource()]);
    }

    public async Task<UiScanResult> ScanAsync(CancellationToken cancellationToken = default)
    {
        return await ScanAsync(null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<UiScanResult> ScanAsync(
        IProgress<UiProgress>? progress, CancellationToken cancellationToken = default)
    {
        progress?.Report(new UiProgress("Collecting inventory", 0));
        var result = await _scanPipeline.RunAsync(cancellationToken)
            .ConfigureAwait(false);
        progress?.Report(new UiProgress("Evaluating driver and application sources", 75));
        progress?.Report(new UiProgress("Scan complete", 100));
        return new UiScanResult(result.Inventory, result.Drivers, result.ApplicationReport,
            result.ApplicationDiscovery);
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
    ApplicationDiscoveryResult ApplicationDiscovery);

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
            System.Windows.MessageBoxImage.Warning) == System.Windows.MessageBoxResult.Yes;

    public void ShowError(string message) =>
        System.Windows.MessageBox.Show(message, "SmartUpdate error",
            System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
}
