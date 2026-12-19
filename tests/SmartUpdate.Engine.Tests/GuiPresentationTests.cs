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
        var snapshots = new MemorySnapshotStore();
        var pipeline = new ScanPipeline(collector, [], [new WinGetApplicationDiscoverySource(new UnavailableWinGetProvider())]);
        var service = new SmartUpdateUiService(collector, pipeline, snapshots);
        var result = await service.ScanAsync();

        Assert.Equal(ApplicationSourceStatus.SourceUnavailable, result.ApplicationDiscovery.Status);
        Assert.Empty(result.Drivers.Intelligence.Evaluations);
        Assert.Equal(1, collector.CollectionCount);
        Assert.NotNull(snapshots.SavedInventory);
        Assert.Equal("memory://latest", service.LastSnapshotPath);
    }

    [Fact]
    public void DashboardViewModelStartsWithoutAnExecutionPlan()
    {
        var viewModel = new MainViewModel(new SmartUpdateUiService(new FixtureCollector(), snapshotStore: new MemorySnapshotStore()));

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
    public void UnrelatedGlobalApplicationCandidateIsNotPresentedAsThisAppsBlockedUpdate()
    {
        var installed = ApplicationIdentityNormalizer.Normalize(new RawApplication(
            "Brave", "Brave Software", "155.1", null, null, "64-bit", "x64", null,
            null, "Registry", "Brave", "brave"));
        var unrelatedCandidate = new ApplicationCandidate("7zip.7zip", "7-Zip", "Igor Pavlov",
            "26.04", ApplicationInstallerType.Unknown, "unknown", "7zip.7zip", null,
            "WinGet", null);

        var matching = new ApplicationMatchingEngine().Match(installed,
            new[] { unrelatedCandidate });
        var evaluation = new ApplicationDecisionEngine().Evaluate(matching);

        Assert.Null(UiStateFormatter.RelevantApplicationDecision(evaluation));
        Assert.Equal("No update found for this application",
            UiStateFormatter.ApplicationStateWithoutMatch(ApplicationSourceStatus.Found));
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
        var service = new SmartUpdateUiService(new FixtureCollector(), snapshotStore: new MemorySnapshotStore());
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

        var viewModel = new MainViewModel(new SmartUpdateUiService(new FixtureCollector(), snapshotStore: new MemorySnapshotStore()));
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
    public void MaintenanceWindowLayoutHasNoBindingErrors()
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
                var window = new MaintenanceWindow
                {
                    Width = 1240,
                    Height = 760
                };
                window.Measure(new Size(1240, 760));
                window.Arrange(new Rect(0, 0, 1240, 760));
                window.UpdateLayout();
                var root = Assert.IsType<System.Windows.Controls.DockPanel>(window.Content);
                var tabs = Assert.Single(root.Children.OfType<System.Windows.Controls.TabControl>());
                var model = Assert.IsType<MainViewModel>(window.DataContext);
                model.Findings.Add(new(Health.FindingKind.MissingDriver, "Network adapter", "Code 28", "Review drivers."));
                var app = new ApplicationCandidate("Test.Package", "Test package", null, "2.0",
                    ApplicationInstallerType.Unknown, "unknown", "Test.Package", null, "WinGet", null)
                    { ReportedInstalledVersion = "1.0" };
                model.Offers.Add(new DownloadOption(app.Name, "WinGet", "1.0 to 2.0", Application: app));
                foreach (System.Windows.Controls.TabItem tab in tabs.Items)
                {
                    tabs.SelectedItem = tab;
                    window.Measure(new Size(980, 680));
                    window.Arrange(new Rect(0, 0, 980, 680));
                    window.UpdateLayout();
                }
                model.Page = 2;
                model.SelectedOffer = model.Offers.Single();
                model.Query = "test winget";
                Assert.True(model.UpgradeCommand.CanExecute(null));
                model.Query = "no-such-offer";
                Assert.Null(model.SelectedOffer);
                Assert.False(model.UpgradeCommand.CanExecute(null));
                Assert.Equal("0 of 1", model.FilterCount);
                model.Page = 4;
                Assert.Empty(model.Query);
                model.Page = 2;
                Assert.Equal("1 of 1", model.FilterCount);
                model.Page = 1;
                model.SelectedFinding = model.Findings.Single();
                Assert.False(model.RelatedPackagesCommand.CanExecute(null));
                model.Findings.Add(new(Health.FindingKind.Runtime, "Visual C++ v14", "Missing", "Review",
                    RuntimeArchitecture: "x86"));
                model.SelectedFinding = model.Findings.Last();
                model.Offers.Add(new("Runtime 64", "Microsoft", "Optional", Acquisition.VendorPackage.VisualCpp("x64")));
                Assert.False(model.RelatedPackagesCommand.CanExecute(null));
                model.Offers.Add(new("Runtime 32", "Microsoft", "Optional", Acquisition.VendorPackage.VisualCpp("x86")));
                model.RelatedPackagesCommand.Execute(null);
                Assert.Equal(2, model.Page);
                Assert.Equal("1 of 3", model.FilterCount);
                Assert.Equal("x86", model.SelectedOffer?.Vendor?.RuntimeArchitecture);
                Assert.False(model.UpgradeCommand.CanExecute(null));
                model.ClearSearchCommand.Execute(null);
                Assert.Equal("3 of 3", model.FilterCount);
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

    private sealed class MemorySnapshotStore : IInventorySnapshotStore
    {
        public SystemInventory? SavedInventory { get; private set; }

        public Task<string> SaveAsync(SystemInventory inventory, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SavedInventory = inventory;
            return Task.FromResult("memory://latest");
        }
    }
}
