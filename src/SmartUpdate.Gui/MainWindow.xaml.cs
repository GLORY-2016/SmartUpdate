using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Installation;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Reports;

namespace SmartUpdate.Gui;

public partial class MainWindow : Window
{
    private enum Work { Idle, Devices, Windows, Folder }
    private enum Filter { All, Issues, Offers }

    private readonly SmartUpdateUiService _service;
    private readonly ObservableCollection<AuditRow> _events = new();
    private UiScanResult? _scan;
    private IReadOnlyList<DriverFinding> _findings = [];
    private string[] _unassigned = [];
    private bool _wizardActive;
    private WindowsUpdateScan? _system;
    private LocalFolderResult? _local;
    private CancellationTokenSource? _operation;
    private Work _work;
    private Filter _filter;
    private string _locale = DashboardText.DefaultLanguage;
    private string? _notice;
    private bool _closed;
    private static readonly string Preference = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SmartUpdate", "language.txt");

    public MainWindow() : this(new SmartUpdateUiService()) { }

    public MainWindow(SmartUpdateUiService service)
    {
        _service = service;
        InitializeComponent();
        // Leave room for the taskbar and window frame on smaller displays.
        var work = SystemParameters.WorkArea;
        Width = Math.Min(Width, work.Width);
        Height = Math.Min(Height, work.Height);
        MinWidth = Math.Min(MinWidth, work.Width);
        MinHeight = Math.Min(MinHeight, work.Height);
        if (work.Width < 1000) Body.ColumnDefinitions[0].Width = new GridLength(179);
        LogList.ItemsSource = _events;
        try
        {
            if (File.Exists(Preference) && File.ReadAllText(Preference).Trim() is var saved && saved is ("ar" or "en" or "fr"))
                _locale = saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        ApplyLanguage(_locale);
        HomeTab.IsChecked = true;
        Log(T("Launch"));
    }

    private string T(string key) => DashboardText.Get(key, _locale);

    private void ApplyLanguage(string language)
    {
        _locale = language;
        DashboardText.Apply(Resources, language);
        LanguageLabel.Text = language switch { "ar" => "العربية", "fr" => "Français", _ => "English" };
        Body.FlowDirection = language == "ar" ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        Body.Language = System.Windows.Markup.XmlLanguage.GetLanguage(language);
        Refresh();
    }

    private void OpenMaintenance(object sender, RoutedEventArgs e)
    {
        if (_work != Work.Idle || _wizardActive) return;
        var window = new MaintenanceWindow(_service, _scan) { Owner = this };
        window.ShowDialog();
        var latest = window.ViewModel.CurrentScan;
        if (latest != null && !ReferenceEquals(latest, _scan))
        {
            _notice = null;
            ApplyInventory(latest, DriverDiagnostics.Analyze(latest.Inventory, latest.Drivers));
            Refresh();
        }
    }

    private void ChooseLanguage(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (Button)sender,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var (key, name) in new[] { ("ar", "العربية"), ("en", "English"), ("fr", "Français") })
        {
            var item = new MenuItem { Header = name, IsChecked = key == _locale, Padding = new Thickness(10, 6, 18, 6) };
            item.Click += (_, _) =>
            {
                ApplyLanguage(key);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Preference)!);
                    File.WriteAllText(Preference, key);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log(ex.Message, AuditSeverity.Warning);
                }
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void Navigate(object sender, RoutedEventArgs e)
    {
        var selected = sender == DriverTab ? DriverPage : sender == WindowsTab ? WindowsPage :
            sender == AppsTab ? AppsPage : sender == ToolsTab ? ToolsPage : sender == LogTab ? LogPage : Home;
        foreach (FrameworkElement page in Pages.Children)
            page.Visibility = page == selected ? Visibility.Visible : Visibility.Collapsed;
    }

    private void WindowStateChanged(object? sender, EventArgs e)
    {
        if (Frame is null) return;
        var max = WindowState == WindowState.Maximized;
        Frame.Margin = max ? new Thickness(SystemParameters.WindowResizeBorderThickness.Left + 4) : new Thickness(0);
        MaxButton.Content = max ? "\uE923" : "\uE922";
    }
    private void Minimize(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void Maximize(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }
    private void CloseApp(object sender, RoutedEventArgs e) => Close();
    private void WindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_wizardActive) { e.Cancel = true; return; }
        _closed = true;
        _operation?.Cancel();
        SweepRotation.BeginAnimation(RotateTransform.AngleProperty, null);
    }
    private void Log(string message, AuditSeverity severity = AuditSeverity.Info) =>
        _events.Insert(0, new AuditRow(DateTimeOffset.Now, severity, message));

    private void Refresh()
    {
        bool scanning = _work == Work.Devices;
        bool scanned = _scan != null;
        var os = Environment.OSVersion.Version;
        OsName.Text = $"Windows {(os.Build >= 22000 ? "11" : os.Major)}   ·   {RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}";
        HeroTitle.Text = T(scanning ? "Scanning" : _notice ?? (scanned ? "Complete" : "Ready"));
        HeroDescription.Text = T(scanning ? "Working" : scanned ? "ReviewResults" : "Intro");
        ScanLabel.Text = T(scanning ? "Stop" : scanned ? "Again" : "Scan");
        ScanLabel.FlowDirection = Body.FlowDirection;
        AutomationProperties.SetName(ScanButton, scanning ? T("Stop") : T("Start"));
        ScanIcon.Data = Geometry.Parse(scanning ? "M8,6 L34,33 M34,6 L8,33" :
            "M1,13 V5 Q1,1 5,1 H13 M29,1 H37 Q41,1 41,5 V13 M41,27 V35 Q41,39 37,39 H29 M13,39 H5 Q1,39 1,35 V27 M4,20 H38");
        ScanButton.IsEnabled = _work is Work.Idle or Work.Devices;
        MaintenanceButton.IsEnabled = _work == Work.Idle && !_wizardActive;
        DeviceCount.Text = scanned ? _findings.Count.ToString() : "—";
        ProblemCount.Text = scanned ? _findings.Count(IsIssue).ToString() : "—";
        OfferCount.Text = scanned && (HasSource || _findings.Any(HasOffer)) ? _findings.Count(HasOffer).ToString() : "—";
        ScanNotice.Text = T(scanned && !HasSource && !scanning ? "Incomplete" : "Safe");
        LastScan.Text = _scan is null ? T("Never") :
            $"{T("Last")}   ·   {_scan.Inventory.CollectedAtUtc.ToLocalTime():g}";
        DriverSummary.Text = scanning ? T("Working") : !scanned ? T("Before") :
            !HasSource ? T("Incomplete") : $"{T("Checked")}  {DeviceCount.Text}     ·     {T("Problems")}  {ProblemCount.Text}     ·     {T("Offers")}  {OfferCount.Text}";
        Unassigned.Visibility = Visible(!scanning && _unassigned.Length > 0);
        Unassigned.Content = $"{T("OtherOffers")}  ·  {_unassigned.Length}   ↗";
        WizardButton.IsEnabled = _work == Work.Idle;
        AppsSummary.Text = scanned ? $"{T("AppsHint")}   ·   {_scan!.Inventory.NormalizedInventory.Applications.Count}" : T("Before");
        ToolSummary.Text = T(scanned ? "ToolsHint" : "Before");
        SaveReport.Content = T(scanned ? "ExportReport" : "Start");
        PickFolder.Content = T(_work == Work.Folder ? "Stop" : scanned ? "Pick" : "Start");
        PickFolder.IsEnabled = _work is Work.Idle or Work.Folder;
        SaveReport.IsEnabled = _work == Work.Idle;
        ShowResults();
        ShowPrograms();
        ShowSystemUpdates();
        ShowFolderResults();
    }

    private bool HasSource => _scan?.Drivers.SourceResults.Any(s =>
        s.Status is DiscoverySourceStatus.Found or DiscoverySourceStatus.NotFound) == true;
    private static bool IsIssue(DriverFinding f) => f.Status is DriverFindingStatus.Missing or DriverFindingStatus.Problem;
    private static bool HasOffer(DriverFinding f) => f.Candidate is not null;

    private async Task RunAsync(Work work, Func<CancellationToken, Task> action)
    {
        if (_work != Work.Idle)
        {
            if (_work == work) _operation?.Cancel();
            else if (_work == Work.Devices) HomeTab.IsChecked = true;
            else if (_work == Work.Windows) WindowsTab.IsChecked = true;
            else ToolsTab.IsChecked = true;
            return;
        }
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        _work = work;
        _notice = null;
        if (work == Work.Devices && SystemParameters.ClientAreaAnimation)
            SweepRotation.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(22, 382,
                TimeSpan.FromSeconds(2.1)) { RepeatBehavior = RepeatBehavior.Forever });
        try
        {
            Refresh();
            await action(cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            _notice = "Cancelled";
            Log(T("Cancelled"), AuditSeverity.Warning);
        }
        catch (Exception ex)
        {
            _notice = "Failed";
            Log(ex.Message, AuditSeverity.Error);
            if (!_closed) MessageBox.Show(this, T("Failed"), "SmartUpdate", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _operation = null;
            _work = Work.Idle;
            SweepRotation.BeginAnimation(RotateTransform.AngleProperty, null);
            if (!_closed) Refresh();
        }
    }

    private void StartOrReturn(object sender, RoutedEventArgs e)
    {
        HomeTab.IsChecked = true;
        if (_work != Work.Devices) ScanClick(sender, e);
    }

    private async void ScanClick(object sender, RoutedEventArgs e) => await RunAsync(Work.Devices, async token =>
    {
        Log(T("Scanning"));
        var next = await _service.ScanAsync(token);
        token.ThrowIfCancellationRequested();
        var findings = DriverDiagnostics.Analyze(next.Inventory, next.Drivers);
        token.ThrowIfCancellationRequested();
        ApplyInventory(next, findings);
        if (HomeTab.IsChecked == true) DriverTab.IsChecked = true;
    });

    private void ApplyInventory(UiScanResult next, IReadOnlyList<DriverFinding> findings)
    {
        _scan = next;
        _findings = findings;
        var matched = findings.Where(HasOffer).Select(f => f.Candidate!.CandidateId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _unassigned = next.Drivers.SourceResults
            .Where(s => s.SourceName == WindowsUpdateDriverDiscoverySource.Name && s.Status == DiscoverySourceStatus.Found)
            .SelectMany(s => s.Candidates).Where(c => !matched.Contains(c.CandidateId))
            .DistinctBy(c => c.CandidateId, StringComparer.OrdinalIgnoreCase)
            .Select(c => c.UpdateTitle ?? c.CandidateId).ToArray();
        _local = null;
        _filter = Filter.All;
        Query.Clear();
        AppQuery.Clear();
        foreach (var source in next.Drivers.SourceResults)
        {
            Log($"{source.SourceName}  ·  {source.Status}  ·  {source.Candidates.Count}");
            foreach (var warning in source.Warnings) Log(warning, AuditSeverity.Warning);
        }
        Log($"{T("Complete")}  ·  {T("Checked")}  {findings.Count}  ·  {T("Problems")}  {findings.Count(IsIssue)}");
        foreach (var warning in next.Inventory.CollectionWarnings.Concat(next.ApplicationDiscovery.Warnings))
            Log(warning, AuditSeverity.Warning);
    }

    private void ShowDevices(object sender, RoutedEventArgs e) => SelectFilter(Filter.All);
    private void ShowProblems(object sender, RoutedEventArgs e) => SelectFilter(Filter.Issues);
    private void ShowOffers(object sender, RoutedEventArgs e) => SelectFilter(Filter.Offers);

    private void SelectFilter(Filter value)
    {
        _filter = value;
        if (DriverTab.IsChecked != true) Query.Clear();
        DriverTab.IsChecked = true;
        ShowResults();
    }
    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (sender == Query && DeviceList != null) ShowResults();
        if (sender == AppQuery && AppList != null) ShowPrograms();
    }

    private void ShowResults()
    {
        var previous = Selected?.Device.DeviceInstanceId;
        foreach (var (button, value) in new[] { (AllFilter, Filter.All), (IssueFilter, Filter.Issues), (OfferFilter, Filter.Offers) })
            button.Background = BrushOf(_filter == value ? "#166BD6" : "#1A2B48");
        var q = Query.Text.Trim();
        var rows = _findings.Where(f => _filter switch
            { Filter.Issues => IsIssue(f), Filter.Offers => HasOffer(f), _ => true })
            .Where(f => string.IsNullOrEmpty(q) || Contains(f.Device.Name, q) || Contains(f.Device.Manufacturer, q)
                || Contains(f.Device.Driver.Provider, q) || f.Device.HardwareIds.Any(id => Contains(id.Raw, q)))
            .OrderBy(f => Rank(f)).ThenBy(f => f.Device.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(f => new DeviceLine(f, f.Device.Name, Label(f), ColorFor(f), Symbol(f.Device.PnpClass))).ToList();
        DeviceList.ItemsSource = rows;
        NoDevices.Visibility = Visible(rows.Count == 0);
        NoDevices.Text = _scan is null ? T("Before") : T("None");
        Details.Visibility = Visible(rows.Count > 0);
        if (rows.Count > 0)
        {
            DeviceList.SelectedItem = rows.FirstOrDefault(r => r.Finding.Device.DeviceInstanceId == previous) ?? rows[0];
            DeviceList.ScrollIntoView(DeviceList.SelectedItem);
        }
    }

    private static int Rank(DriverFinding f) => IsIssue(f) ? 0 : HasOffer(f) ? 1 : f.Status == DriverFindingStatus.Uncertain ? 2 : 3;
    private static bool Contains(string? s, string query) => s?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
    private static Brush BrushOf(string hex) => new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
    private static string ColorFor(DriverFinding f) => IsIssue(f) ? "#FFBC72" : HasOffer(f) ? "#54E2C3" : "#ADBFDB";
    private string Label(DriverFinding f) => T(f.Status.ToString()) + (IsIssue(f) ? $"  ·  {f.Device.Driver.ProblemCode}" : "");
    private static string Symbol(string? type) => type?.ToUpperInvariant() switch
    {
        "DISPLAY" or "MONITOR" => "\uE7F4", "NET" => "\uE701", "BLUETOOTH" => "\uE702",
        "MEDIA" or "AUDIOENDPOINT" => "\uE767", "USB" => "\uE88E", "KEYBOARD" => "\uE765",
        "CAMERA" or "IMAGE" => "\uE722", "MOUSE" => "\uE962", _ => "\uE950"
    };
    private static Visibility Visible(bool show) => show ? Visibility.Visible : Visibility.Collapsed;
    private DriverFinding? Selected => (DeviceList.SelectedItem as DeviceLine)?.Finding;
    private sealed record DeviceLine(DriverFinding Finding, string Name, string Label, string Tone, string Icon);
    private sealed record InfoLine(string Name, string Detail, string? Publisher = null);
    private void DeviceSelected(object sender, SelectionChangedEventArgs e)
    {
        if (Selected is not { } f) return;
        DeviceName.Text = f.Device.Name;
        DeviceStatus.Text = Label(f);
        DeviceStatus.Foreground = BrushOf(ColorFor(f));
        var code = f.Device.Driver.ProblemCode;
        DeviceNote.Text = T(f.Status switch
        {
            DriverFindingStatus.Missing => "Code28",
            DriverFindingStatus.Problem => code is 10 or 14 or 22 or 43 or 45 ? $"Code{code}" : "ProblemHelp",
            DriverFindingStatus.OfficialOffer => "Exact",
            DriverFindingStatus.Newer => "NewerHelp",
            DriverFindingStatus.NoOffer => "NoOfferHelp",
            DriverFindingStatus.Unavailable => "Incomplete",
            _ => "UncertainHelp"
        });
        if (IsIssue(f) && HasOffer(f)) DeviceNote.Text += " " + T("OfficialOffer");
        InstalledInfo.Text = string.Join("  ·  ", new[] { f.Device.Driver.Provider, f.Device.Driver.Version,
            f.Device.Driver.DateKind == DriverDateKind.Valid ? f.Device.Driver.NormalizedDate : null }
            .Where(s => !string.IsNullOrWhiteSpace(s)).DefaultIfEmpty("—"));
        Hardware.Text = f.HardwareId ?? f.Device.HardwareIds.FirstOrDefault()?.Raw ?? "—";
        OfferInfo.Text = f.Candidate?.UpdateTitle ?? f.Candidate?.Version ?? "";
        OfferInfo.Visibility = Visible(OfferInfo.Text.Length > 0);
        WizardButton.Visibility = Visible(DeviceWizard.CanReview(f));
        CatalogButton.Visibility = Visible(DriverDiagnostics.IsSupportLink(f.CatalogUrl));
        VendorButton.Visibility = Visible(DriverDiagnostics.IsSupportLink(f.SupportUrl));
        ChipButton.Visibility = Visible(DriverDiagnostics.IsSupportLink(f.ComponentUrl));
        VendorButton.Content = $"{T("Support")}  ·  {f.SupportName}  ↗";
        ChipButton.Content = $"{T("Support")}  ·  {f.ComponentName}  ↗";
    }

    private void ShowPrograms()
    {
        var q = AppQuery.Text.Trim();
        AppList.ItemsSource = _scan?.Inventory.NormalizedInventory.Applications
            .Where(a => Contains(a.ProductName, q) || Contains(a.Publisher, q))
            .OrderBy(a => a.ProductName, StringComparer.CurrentCultureIgnoreCase)
            .Select(a => new InfoLine(a.ProductName, a.Version ?? "—", a.Publisher ?? "—")).ToArray();
    }

    private void OpenSource(object sender, RoutedEventArgs e) => Launch(new Uri("https://github.com/GLORY-2016/SmartUpdate"));
    private void OpenCatalog(object sender, RoutedEventArgs e) => Launch(Selected?.CatalogUrl);
    private void OpenVendor(object sender, RoutedEventArgs e) => Launch(Selected?.SupportUrl);
    private void OpenChip(object sender, RoutedEventArgs e) => Launch(Selected?.ComponentUrl);
    private void Launch(Uri? uri)
    {
        if (uri is null || !(DriverDiagnostics.IsSupportLink(uri) ||
            uri.OriginalString == "https://github.com/GLORY-2016/SmartUpdate")) return;
        try
        {
            using var launched = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            Log(uri.Host);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            ShowFailure(ex.Message);
        }
    }

    private void ShowFailure(string message)
    {
        Log(message, AuditSeverity.Warning);
        MessageBox.Show(this, message, "SmartUpdate", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
    private void ReviewDriver(object sender, RoutedEventArgs e) => OpenUpdates(true);
    private void ShowOtherOffers(object sender, RoutedEventArgs e)
    {
        if (_unassigned.Length == 0) return;
        var summary = T("OtherHelp") + "\n\n" + string.Join("\n", _unassigned.Take(12).Select(s => "•  " + s));
        if (_unassigned.Length > 12) summary += $"\n+ {_unassigned.Length - 12}";
        if (MessageBox.Show(this, summary + "\n\n" + T("Review") + "?", T("OtherOffers"),
            MessageBoxButton.YesNo, MessageBoxImage.Information, MessageBoxResult.No) == MessageBoxResult.Yes)
            OpenUpdates(true);
    }
    private void UpdateDevice(object sender, RoutedEventArgs e)
    {
        if (_wizardActive || _work != Work.Idle || Selected is not { } finding || !DeviceWizard.CanReview(finding)) return;
        if (MessageBox.Show(this, finding.Device.Name + "\n\n" + T("WizardAsk"), "SmartUpdate",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _wizardActive = true;
        DeviceWizardResult result;
        try
        {
            result = DeviceWizard.Show(finding, new System.Windows.Interop.WindowInteropHelper(this).Handle, confirmed: true);
        }
        finally { _wizardActive = false; }
        var message = T("Wizard" + result);
        Log(message, result == DeviceWizardResult.Failed ? AuditSeverity.Warning : AuditSeverity.Info);
        if (result is DeviceWizardResult.Succeeded or DeviceWizardResult.RestartRequired or DeviceWizardResult.Changed)
        {
            // A changed driver invalidates all cached matches, including local folder results.
            _scan = null;
            _findings = [];
            _unassigned = [];
            _local = null;
            _system = null;
            _notice = null;
            Refresh();
            HomeTab.IsChecked = true;
        }
        if (result != DeviceWizardResult.Cancelled)
            MessageBox.Show(this, message, "SmartUpdate", MessageBoxButton.OK, MessageBoxImage.Information);
    }
    private void ReviewWindows(object sender, RoutedEventArgs e) => OpenUpdates(false);
    private void OpenUpdates(bool drivers)
    {
        if (!WindowsUpdateCenter.OpenSettings(drivers)) ShowFailure(T("OpenFailed"));
        else Log(T(drivers ? "Review" : "Settings"));
    }
    private async void ScanWindows(object sender, RoutedEventArgs e) => await RunAsync(Work.Windows, async token =>
    {
        Log(T("WinBusy"));
        var system = await WindowsUpdateCenter.ScanAsync(token);
        token.ThrowIfCancellationRequested();
        _system = system;
        Log(system.Available ? $"{T("WinResults")}  {system.Offers.Count}" : system.Error ?? T("WinNo"),
            system.Available ? AuditSeverity.Info : AuditSeverity.Warning);
    });

    private void ShowSystemUpdates()
    {
        var busy = _work == Work.Windows;
        ScanOs.IsEnabled = _work is Work.Idle or Work.Windows;
        ScanOs.Content = T(busy ? "Stop" : "WinCheck");
        WinProgress.Visibility = Visible(busy);
        WindowsStatus.Text = busy ? T("WinBusy") : _system switch
        {
            null => T("WinReady"),
            { Available: false } => T("WinNo"),
            { Offers.Count: 0 } => T("WinNone"),
            _ => $"{T("WinResults")}  ·  {_system.Offers.Count}"
        };
        Reboot.Text = _system?.RebootRequired == true ? T("Code14") : "";
        WindowsList.ItemsSource = _system?.Offers.Select(o => new InfoLine(o.Title,
            string.Join("  ·  ", new[] { o.Kb, o.DownloadBytes > 0 ? $"≤ {o.DownloadBytes / 1048576d:N1} MB" : null,
                $"Windows Update" }.Where(s => !string.IsNullOrWhiteSpace(s))))).ToArray();
    }

    private async void ExportReport(object sender, RoutedEventArgs e)
    {
        if (_scan == null) { StartOrReturn(sender, e); return; }
        var data = OfflineDriverReport.Render(_scan.Inventory, _findings, _locale);
        await SaveTextAsync(data, "HTML", "html");
    }
    private async void ExportLog(object sender, RoutedEventArgs e) =>
        await SaveTextAsync(_service.ExportAuditJson(_events), "JSON", "json");
    private async Task SaveTextAsync(string data, string label, string extension)
    {
        var dialog = new SaveFileDialog { DefaultExt = "." + extension, AddExtension = true,
            FileName = $"SmartUpdate-{DateTime.Now:yyyyMMdd-HHmm}.{extension}", Filter = $"{label}|*.{extension}" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            await File.WriteAllTextAsync(dialog.FileName, data, new UTF8Encoding(false));
            Log(T("Saved") + "  ·  " + label);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ShowFailure(ex.Message); }
    }
    private async void SearchFolder(object sender, RoutedEventArgs e)
    {
        if (_work == Work.Folder) { _operation?.Cancel(); return; }
        if (_scan == null) { StartOrReturn(sender, e); return; }
        var dialog = new OpenFolderDialog { Title = T("Pick"), Multiselect = false };
        if (dialog.ShowDialog(this) != true) return;
        _local = null;
        await RunAsync(Work.Folder, async token =>
        {
            Log(T("Folder"));
            var result = await LocalDriverFolder.SearchAsync(dialog.FolderName, _findings, token);
            token.ThrowIfCancellationRequested();
            _local = result;
            Log($"{T("Files")}  {result.FilesChecked}  ·  {T("Matches")}  {result.Matches.Count}");
        });
    }
    private void ShowFolderResults()
    {
        LocalStatus.Text = _work == Work.Folder ? T("Scanning") : _local == null ? "" :
            $"{T("Files")}  {_local.FilesChecked}  ·  {T("Matches")}  {_local.Matches.Count}  ·  {T("Skip")}  {_local.Skipped}" +
            (_local.Limited ? "  ·  " + T("Limited") : "");
        LocalList.ItemsSource = _local?.Matches.Select(m =>
        {
            var device = _findings.FirstOrDefault(f => string.Equals(f.Device.DeviceInstanceId, m.DeviceInstanceId, StringComparison.OrdinalIgnoreCase));
            return new InfoLine($"{device?.Device.Name ?? m.HardwareId}   {m.Version}", m.InfPath);
        }).ToArray();
    }
}
