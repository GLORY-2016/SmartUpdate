using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Applications;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;
using SmartUpdate.Gui;
using Xunit;

namespace SmartUpdate.Engine.Tests;

// WindowChrome and WPF's binding listeners share process-wide state.
// Serialize these window tests with the existing presentation tests.
[Collection("WPF windows")]
public sealed class DesktopScanTests
{
    [Theory]
    [InlineData(DiscoverySourceStatus.Found)]
    [InlineData(DiscoverySourceStatus.SourceUnavailable)]
    public void ScanRendersFindingsFiltersLinksAndKeepsUnknownTotals(DiscoverySourceStatus status)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            MainWindow? window = null;
            try
            {
                // A standalone STA thread needs the synchronization context normally installed by Application.Run.
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                var provider = new Provider(status);
                var pipeline = new ScanPipeline(new Fixture(), [new WindowsUpdateDriverDiscoverySource(provider)],
                    [new WinGetApplicationDiscoverySource(new ProgramProvider())]);
                window = new MainWindow(new SmartUpdateUiService(scanPipeline: pipeline, snapshotStore: new NoDisk()));
                T Find<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
                void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var root = (FrameworkElement)window.Content;
                root.Measure(new Size(920, 620));
                root.Arrange(new Rect(0, 0, 920, 620));
                root.UpdateLayout();
                Assert.Equal("—", Find<TextBlock>("DeviceCount").Text);
                Assert.Null(window.FindName("MaintenanceButton"));
                Assert.False(Find<Button>("UpgradeButton").IsEnabled);
                Click("ScanButton");
                var timer = System.Diagnostics.Stopwatch.StartNew();
                while (Find<RadioButton>("DriverTab").IsChecked != true && timer.Elapsed < TimeSpan.FromSeconds(10))
                    window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
                Assert.True(Find<RadioButton>("DriverTab").IsChecked);
                Assert.Equal(1, provider.Calls);
                Assert.Equal("2", Find<TextBlock>("DeviceCount").Text);
                Assert.Equal("1", Find<TextBlock>("ProblemCount").Text);
                Assert.Equal(status == DiscoverySourceStatus.Found ? "1" : "—", Find<TextBlock>("OfferCount").Text);
                Assert.Equal("Wireless", Find<TextBlock>("DeviceName").Text);
                Assert.Equal(Visibility.Visible, Find<Button>("CatalogButton").Visibility);
                Assert.Contains("Dell", Find<Button>("VendorButton").Content.ToString());
                Assert.Contains("Intel", Find<Button>("ChipButton").Content.ToString());
                Click("IssueFilter");
                Assert.Single(Find<ListBox>("DeviceList").Items.Cast<object>());
                Click("OfferFilter");
                Assert.Equal(status == DiscoverySourceStatus.Found ? 1 : 0, Find<ListBox>("DeviceList").Items.Count);
                Click("AllFilter");
                Find<TextBox>("Query").Text = "DEV_1C82";
                Assert.Equal("Display", Find<TextBlock>("DeviceName").Text);
                Find<TextBox>("Query").Text = "no matches";
                Assert.Equal(Visibility.Collapsed, Find<Border>("Details").Visibility);
                Assert.Equal(Visibility.Visible, Find<TextBlock>("NoDevices").Visibility);
                Find<RadioButton>("HealthTab").IsChecked = true;
                Assert.Equal(Visibility.Visible, Find<Grid>("HealthPage").Visibility);
                Assert.True(Find<ListBox>("HealthList").Items.Count > 0);
                Click("RepairButton");
                Assert.True(Find<RadioButton>("DriverTab").IsChecked);
                Assert.Equal("Wireless", Find<TextBlock>("DeviceName").Text);
                Find<RadioButton>("AppsTab").IsChecked = true;
                Assert.Equal(Visibility.Visible, Find<Grid>("AppsPage").Visibility);
                Assert.True(Find<Button>("UpgradeButton").IsEnabled);
                Find<TextBox>("AppQuery").Text = "Vendor.Editor";
                Assert.Single(Find<ListBox>("AppList").Items.Cast<object>());
                Find<TextBox>("AppQuery").Text = "No such program";
                Assert.Empty(Find<ListBox>("AppList").Items.Cast<object>());
                Assert.False(Find<Button>("UpgradeButton").IsEnabled);
                Assert.Equal(1, provider.Calls);
            }
            catch (Exception ex) { error = ex; }
            finally { window?.Close(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        Assert.Null(error);
    }

    private sealed class ProgramProvider : IWinGetProvider
    {
        public bool IsAvailable => true;
        public Task<IReadOnlyList<ApplicationCandidate>> SearchAsync(ApplicationDiscoveryRequest request,
            CancellationToken cancellationToken = default) => Task.FromResult(WinGetOutputParser.ParsePreview(
                """[{"Id":"Vendor.Editor","Name":"Editor","Version":"1.0","AvailableVersion":"2.0"}]"""));
    }

    private sealed class NoDisk : IInventorySnapshotStore
    {
        public Task<string> SaveAsync(SystemInventory inventory, CancellationToken cancellationToken = default)
            => Task.FromResult("memory://fixture");
    }

    private const string Network = @"PCI\VEN_8086&DEV_2723";
    private sealed class Fixture : IInventoryCollector
    {
        public Task<SystemInventory> CollectAsync(CancellationToken cancellationToken = default)
        {
            RawDevice Device(string name, string type, string id, int code) =>
                new(name, type, "Example", name, [id], [], code == 28 ? null : "Microsoft",
                    code == 28 ? null : "1.0", null, null, null, null, null, null, code, null, "Test");
            return Task.FromResult(new InventoryNormalizer().Normalize(
                new("Windows", "10.0", "22631", "x64", null, null),
                new("Dell Inc.", "Example", "x64", null, null, null, null),
                [Device("Display", "Display", @"PCI\VEN_10DE&DEV_1C82", 0),
                 Device("Wireless", "Net", Network, 28)], [], DateTimeOffset.UtcNow));
        }
    }
    private sealed class Provider(DiscoverySourceStatus status) : IMicrosoftDriverDiscoveryProvider
    {
        public int Calls { get; private set; }
        public Task<MicrosoftProviderResult> SearchAsync(DriverDiscoveryRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            var key = Guid.NewGuid().ToString("D");
            var offer = new DriverCandidate("1.0", "wu:" + key, "Intel", "Intel", null, null, null, null,
                DriverDateKind.Missing, SignatureState.Unknown, WhqlState.Unknown, "Net", null,
                "x64", "10.0", "22631", [InventoryNormalizer.ParseHardwareId(Network)], [], "OfficialMicrosoft")
            { SourceIdentifier = key, UpdateRevision = 1, UpdateTitle = "Intel network driver" };
            return Task.FromResult(new MicrosoftProviderResult(status,
                status == DiscoverySourceStatus.Found ? [offer] : [], [], TimeSpan.Zero));
        }
    }
}
