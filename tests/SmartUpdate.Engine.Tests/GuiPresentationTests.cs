using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Applications;
using SmartUpdate.Engine.Decision;
using SmartUpdate.Engine.Intelligence;
using SmartUpdate.Engine.Matching;
using SmartUpdate.Engine.Orchestration;
using SmartUpdate.Gui;
using System.Diagnostics;
using System.Windows;
using System.Windows.Data;
using Xunit;

namespace SmartUpdate.Engine.Tests;

[Collection("WPF windows")]
public sealed class GuiPresentationTests
{
    [Fact]
    public async Task GuiScanUsesReadOnlyEngineServicesAndPreservesUnavailableSource()
    {
        var collector = new FixtureCollector();
        var result = await new SmartUpdateUiService(collector).ScanAsync();

        Assert.Equal(ApplicationSourceStatus.SourceUnavailable, result.ApplicationDiscovery.Status);
        Assert.Empty(result.Drivers.Intelligence.Evaluations);
        Assert.Equal(1, collector.CollectionCount);
    }

    [Fact]
    public void DashboardViewModelStartsWithoutAnExecutionPlan()
    {
        var viewModel = new MainViewModel(new SmartUpdateUiService(new FixtureCollector()));

        Assert.Equal("Ready. Scan is read-only.", viewModel.StatusText);
        Assert.Equal("Not generated", viewModel.PlanState);
        Assert.Empty(viewModel.Drivers);
        Assert.Empty(viewModel.Applications);
    }

    [Fact]
    public void DriverWithoutCandidatesIsShownAsNoCandidateDiscovered()
    {
        var device = new DeviceIdentity("PCI\\TEST", "Test device", "Vendor", "System",
            Array.Empty<NormalizedHardwareId>(), Array.Empty<NormalizedHardwareId>(), "x64", "Windows", "1");
        var match = new DriverMatchResult("1.0", device, new InstalledDriver(null),
            Array.Empty<DriverMatch>(), null, "No compatible candidate was found.");
        var evaluation = new DriverIntelligenceEvaluation(
            new DriverUpdateEvaluation("1.0", match, Array.Empty<DriverUpdateDecision>(), null,
                "No candidate was discovered."),
            Array.Empty<DriverIntelligenceDecision>(), null, Array.Empty<string>(), null);

        Assert.Equal("No candidate discovered", UiStateFormatter.DriverState(evaluation));
    }

    [Fact]
    public void SourceUnavailableIsNotShownAsNoUpdate()
    {
        Assert.Equal("Source unavailable",
            UiStateFormatter.ApplicationState(ApplicationSourceStatus.SourceUnavailable));
        Assert.NotEqual("Up to date",
            UiStateFormatter.ApplicationState(ApplicationSourceStatus.SourceUnavailable));
    }

    [Fact]
    public void NotFoundIsPresentedAsNoUpdatesAndUnavailableIsDistinct()
    {
        Assert.Equal("No updates", UiStateFormatter.ApplicationState(ApplicationSourceStatus.NotFound));
        Assert.Equal("Source unavailable",
            UiStateFormatter.ApplicationState(ApplicationSourceStatus.SourceUnavailable));
        Assert.Equal("NO UPDATES", UiStateFormatter.SourceBadge(ApplicationSourceStatus.NotFound));
        Assert.Equal("UNAVAILABLE",
            UiStateFormatter.SourceBadge(ApplicationSourceStatus.SourceUnavailable));
    }

    [Fact]
    public void AuditExportIsIndentedJsonAndReadOnlyDataIsPreserved()
    {
        var service = new SmartUpdateUiService(new FixtureCollector());
        var json = service.ExportAuditJson(new[]
        {
            new AuditRow(DateTimeOffset.Parse("2026-10-01T03:00:00+00:00"),
                AuditSeverity.Info, "transaction started")
        });

        Assert.Contains("\"Severity\": 0", json);
        Assert.Contains("\"Message\": \"transaction started\"", json);
        Assert.Contains(Environment.NewLine, json);
    }

    [Fact]
    public void EmptyPlanHasNoExecutableUpdateAndSummarizedReasons()
    {
        var plan = new OrchestrationPlanBuilder().Build(new OrchestrationInput(
            DriverIntelligenceReport.Empty, Array.Empty<Installation.ValidatedDriverPackage>(),
            new ApplicationIntelligenceResult(Array.Empty<ApplicationIntelligenceDecision>(), 0),
            Array.Empty<(ApplicationInstallManifest, ApplicationPackageAcquisitionResult)>()));

        var reasons = UiStateFormatter.PlanReasons(plan).ToArray();

        var viewModel = new MainViewModel(new SmartUpdateUiService(new FixtureCollector()));
        Assert.False(viewModel.ExecutePlanCommand.CanExecute(null));
        Assert.Equal(0, plan.ComponentCount);
        Assert.Contains("No validated update candidate", reasons);
    }

    [Fact]
    public void PlanReasonsSummarizeBlockersWithoutRemovingDetails()
    {
        var plan = new OrchestrationPlan(
            "1.0", "plan", DateTimeOffset.UtcNow, new OrchestrationPolicy(),
            Array.Empty<DriverComponentIntent>(), Array.Empty<ApplicationComponentIntent>(),
            new[] { "Discovery source unavailable; no candidate was fabricated." },
            new[] { "Component is Unknown because required metadata is missing." },
            Array.Empty<string>(), new Dictionary<string, string>(),
            new Dictionary<string, string>(), "hash");

        var reasons = UiStateFormatter.PlanReasons(plan).ToArray();

        Assert.Contains("Blocked components: 1", reasons);
        Assert.Contains("Discovery source unavailable", reasons);
        Assert.Contains("Unknown state", reasons);
        Assert.Contains("Component is Unknown because required metadata is missing.", plan.BlockingReasons);
    }

    [Fact]
    public void AuditRowsExposeSeverityAndTechnicalDetails()
    {
        var row = new AuditRow(DateTimeOffset.Parse("2026-10-01T03:00:00+00:00"),
            AuditSeverity.Warning, "Discovery source unavailable.");

        Assert.Contains("[WARNING]", row.Display);
        Assert.Contains("Discovery source unavailable", row.Display);
    }

    [Fact]
    public void MainWindowLayoutHasNoBindingErrors()
    {
        var errors = new List<string>();
        var listener = new BindingErrorTraceListener(errors);
        PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var window = new MainWindow
                {
                    Width = 1240,
                    Height = 760
                };
                window.Measure(new Size(1240, 760));
                window.Arrange(new Rect(0, 0, 1240, 760));
                window.UpdateLayout();
                window.Close();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        PresentationTraceSources.DataBindingSource.Listeners.Remove(listener);

        Assert.Null(failure);
        Assert.Empty(errors);
    }

    private sealed class BindingErrorTraceListener(ICollection<string> errors) : TraceListener
    {
        public override void Write(string? message) { }
        public override void WriteLine(string? message)
        {
            if (!string.IsNullOrWhiteSpace(message))
                errors.Add(message);
        }
    }

    private sealed class FixtureCollector : IInventoryCollector
    {
        public int CollectionCount { get; private set; }

        public Task<SystemInventory> CollectAsync(CancellationToken cancellationToken = default)
        {
            CollectionCount++;
            return Task.FromResult(new SystemInventory(
                "1.0", DateTimeOffset.UtcNow,
                new RawInventory(
                    new OperatingSystemInfo("Windows", "1", "1", "x64", null, null),
                    new HardwareInfo("Vendor", "Model", "x64", null, null, 1, 1),
                    Array.Empty<RawDevice>(), Array.Empty<RawApplication>()),
                new NormalizedInventory(Array.Empty<NormalizedDevice>(),
                    Array.Empty<NormalizedApplication>()),
                new InventoryQualityReport(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                    new Dictionary<string, int>(), new Dictionary<string, int>(),
                    new Dictionary<string, int>(), new Dictionary<string, int>())));
        }
    }
}
