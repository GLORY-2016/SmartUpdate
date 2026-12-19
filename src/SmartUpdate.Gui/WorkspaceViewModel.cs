using System.Collections;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Data;
using SmartUpdate.Engine.Applications;
using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Health;
using SmartUpdate.Engine.Inventory;

namespace SmartUpdate.Gui;

public sealed partial class MainViewModel
{
    private int _page;
    private string _query = "";
    private HealthFinding? _linkedIssue;
    private const string RelatedHint = "Review the matching packages. Clear the search with × to see all packages.";
    private string _filterCount = "";
    private string _nextStep = "Start with a full scan, or use local scan to check files and hardware offline.";
    private ScanSummary? _baseline;
    private ScanSummary? _current;
    private string _historyStatus = "Run a scan to compare with earlier scans saved on this PC.";
    private readonly WinGetUpgrade _updater = new();

    public ObservableCollection<ScanSummary> EarlierScans { get; } = [];
    public ObservableCollection<ScanChange> Changes { get; } = [];
    public AsyncCommand LocalScanCommand { get; private set; } = null!;
    public AsyncCommand SaveReportCommand { get; private set; } = null!;
    public AsyncCommand UpgradeCommand { get; private set; } = null!;
    public AsyncCommand ClearSearchCommand { get; private set; } = null!;
    public AsyncCommand RelatedPackagesCommand { get; private set; } = null!;
    public AsyncCommand ShowProblemsCommand { get; private set; } = null!;
    public AsyncCommand ShowDownloadsCommand { get; private set; } = null!;
    public AsyncCommand ShowHistoryCommand { get; private set; } = null!;

    public bool PartialScan => _scan is { } s && (s.Inventory.CollectionWarnings.Count > 0 ||
        !s.LocalOnly && (s.ApplicationDiscovery.Status is not (ApplicationSourceStatus.Found or ApplicationSourceStatus.NotFound) ||
        s.Drivers.Discovery?.Status is DiscoveryStatus.Partial or DiscoveryStatus.SourceUnavailable or
            DiscoveryStatus.InvalidRequest or DiscoveryStatus.Unknown));
    public string NextStep { get => _nextStep; private set => Set(ref _nextStep, value); }
    public string HistoryStatus { get => _historyStatus; private set => Set(ref _historyStatus, value); }
    public string FindingCount => _scan == null ? "—" : Findings.Count.ToString();
    public string PackageCount => _scan == null ? "—" : Offers.Count(o => o.CanDownload).ToString();
    public string FilterCount { get => _filterCount; private set => Set(ref _filterCount, value); }
    public string SearchLabel => _linkedIssue == null ? "Search" : "Related only";
    public string PackageHeading => _linkedIssue == null ? "Packages for review" : $"Related to {_linkedIssue.Item}";
    public ScanSummary? SelectedBaseline
    {
        get => _baseline;
        set
        {
            Set(ref _baseline, value);
            if (_current == null || _scan == null) return;
            Replace(Changes, value?.CompareToCurrent(_current) ?? []);
            var skipped = _scan.History.Skipped > 0 ? $" Skipped {_scan.History.Skipped} unreadable records." : "";
            HistoryStatus = (_scan.HistoryWarning ?? (value == null
                ? "No earlier scan available. Scan again after making changes."
                : $"{Changes.Count} changes since {value.Date.ToLocalTime():g}." +
                    (value.Partial || _current.Partial ? " Partial scan. Some presence changes are hidden." : "") +
                    (value.Findings == null ? " Earlier scan has no file checks." : ""))) + skipped;
            RefreshSearch();
        }
    }
    public int Page
    {
        get => _page;
        set
        {
            if (value == _page) return;
            ResetSearch();
            Set(ref _page, value);
            OnPropertyChanged(nameof(SearchVisibility));
            RefreshSearch();
        }
    }
    public string Query
    {
        get => _query;
        set { Set(ref _query, value ?? ""); RefreshSearch(); }
    }
    public Visibility SearchVisibility => ActiveRows() == null ? Visibility.Collapsed : Visibility.Visible;

    private IList? ActiveRows() => Page switch
    {
        1 => Findings, 2 => Offers, 3 => Drivers, 4 => Devices, 5 => Applications, 6 => Changes, _ => null
    };

    private void InitializeWorkspace()
    {
        LocalScanCommand = new(() => ScanAsync(true), () => !IsBusy);
        SaveReportCommand = new(SaveReportAsync, () => !IsBusy && _scan != null);
        UpgradeCommand = new(UpgradeAsync,
            () => !IsBusy && SelectedOffer != null && Offers.Contains(SelectedOffer) && WinGetUpgrade.IsEligible(SelectedOffer.Application));
        ClearSearchCommand = new(() => { ResetSearch(); return Task.CompletedTask; });
        RelatedPackagesCommand = new(() =>
        {
            var issue = SelectedFinding!;
            var related = Offers.Where(o => o.RelatesTo(issue)).ToArray();
            Page = 2;
            _linkedIssue = issue;
            OnPropertyChanged(nameof(SearchLabel));
            RefreshSearch();
            SelectedOffer = related.Length == 1 ? related[0] : null;
            OnPropertyChanged(nameof(PackageHeading));
            DownloadStatus = RelatedHint;
            return Task.CompletedTask;
        }, () => !IsBusy && SelectedFinding is { } issue && Offers.Any(o => o.RelatesTo(issue)));
        ShowProblemsCommand = new(() => { Page = 1; return Task.CompletedTask; });
        ShowDownloadsCommand = new(() => { Page = 2; return Task.CompletedTask; });
        ShowHistoryCommand = new(() => { Page = 6; return Task.CompletedTask; });
        Offers.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(PackageCount));
            RelatedPackagesCommand.RaiseCanExecuteChanged();
            if (Page == 2 && !IsBusy) RefreshSearch();
        };
    }

    private void ResetSearch()
    {
        if (_linkedIssue == null && Query.Length == 0) return;
        _linkedIssue = null;
        OnPropertyChanged(nameof(SearchLabel));
        OnPropertyChanged(nameof(PackageHeading));
        if (DownloadStatus == RelatedHint)
            DownloadStatus = "Select a package to review the available actions.";
        Query = "";
    }

    private void RefreshSearch()
    {
        if (ActiveRows() is not { } rows) return;
        var view = CollectionViewSource.GetDefaultView(rows);
        var words = Query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var linked = Page == 2 ? _linkedIssue : null;
        view.Filter = words.Length == 0 && linked == null ? null : row =>
            (linked == null || row is DownloadOption offer && offer.RelatesTo(linked)) &&
            (words.Length == 0 || MatchesSearch(row, words));
        FilterCount = $"{(view.Filter != null ? view.Cast<object>().Count() : rows.Count)} of {rows.Count}";
        if (Page == 2 && SelectedOffer != null && !view.Contains(SelectedOffer)) SelectedOffer = null;
        if (Page == 1 && SelectedFinding != null && !view.Contains(SelectedFinding)) SelectedFinding = null;
        if (Page == 4 && SelectedDevice != null && !view.Contains(SelectedDevice)) SelectedDevice = null;
    }

    public static bool MatchesSearch(object item, string[] words)
    {
        var text = item switch
        {
            HealthFinding i => $"{i.Item} {i.Kind} {i.Evidence} {i.NextStep} {i.HardwareId}",
            DeviceRow d => $"{d.Name} {d.DeviceClass} {d.Manufacturer} {d.DriverProvider} {d.Hardware?.Raw} {d.DriverVersion} {d.ComponentVendor} {d.DeviceStatus} {d.SupportState}",
            DownloadOption p => $"{p.Name} {p.Source} {p.Details}",
            ScanChange c => $"{c.Category} {c.Change} {c.Item} {c.Before} {c.After}",
            DriverRow r => $"{r.DeviceName} {r.DeviceClass} {r.CurrentVersion} {r.CandidateVersion} {r.State} {r.Evidence}",
            ApplicationRow a => $"{a.Name} {a.Publisher} {a.Decision} {a.Source} {a.InstalledVersion} {a.CandidateVersion}",
            _ => ""
        };
        return words.All(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
    }

    private void RefreshWorkspace(UiScanResult scan)
    {
        var previous = _current;
        _current = ScanSummary.From(scan.Inventory, ScanSummary.Summarize(scan.Findings));
        Replace(EarlierScans, scan.History.Scans);
        SelectedBaseline = EarlierScans.FirstOrDefault();
        var recent = SelectedBaseline != null ? Changes.AsEnumerable() : previous?.CompareToCurrent(_current) ?? [];
        foreach (var change in recent.Where(c => c.Category == "Health"))
            AddAudit($"{change.Change}: {change.Item} · {(change.After == "—" ? change.Before : change.After)}");
        var missing = Findings.Count(f => f.Kind == FindingKind.MissingDriver);
        NextStep = missing > 0 ? $"Windows reports {missing} devices without drivers. Start with Health & repair."
            : Findings.Any(f => f.Kind == FindingKind.SystemFile) ? "Protected files need attention. Use Verify Windows in Health & repair."
            : Findings.Any(f => f.Kind != FindingKind.Runtime) ? "Review the findings in Health & repair before updating."
            : scan.LocalOnly ? "Local checks finished. Run a full scan to look for updates."
            : PartialScan ? "Some data is unavailable. Check Activity for details and retry the scan."
            : Offers.Count > 0 ? "Review individual packages in Downloads. Optional runtimes are only needed by some apps."
            : "No package offers from the checked sources. Use Verify Windows for a deeper integrity check.";
        OnPropertyChanged(nameof(FindingCount));
        OnPropertyChanged(nameof(PackageCount));
        OnPropertyChanged(nameof(PartialScan));
        RefreshSearch();
    }

    private Task SaveReportAsync() => RunGuardedAsync(async () =>
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save local report with device names and software versions",
            Filter = "HTML report (*.html)|*.html", FileName = $"SmartUpdate-{DateTime.Now:yyyyMMdd-HHmmss}.html"
        };
        if (dialog.ShowDialog() != true) return;
        var html = ScanReport.Render(_scan!, SelectedBaseline, Changes, SourceStatuses);
        await File.WriteAllTextAsync(dialog.FileName, html);
        StatusText = "Report saved on this device.";
        AddAudit(StatusText);
    });

    private Task UpgradeAsync()
    {
        var app = SelectedOffer?.Application;
        if (app == null || !WinGetUpgrade.IsEligible(app)) return Task.CompletedTask;
        if (!_dialog.Confirm("Install one application update",
            $"{app.Name}\nPackage ID: {app.CandidateId}\nInstalled: {app.ReportedInstalledVersion}\nTarget: {app.Version}\nSource: winget\n\n" +
            "WinGet will download, validate and run the publisher's installer. Save open work first. " +
            "Administrator approval may be requested. SmartUpdate will not request a restart. " +
            "Once installation starts, Stop will wait for verification. Continue?"))
        {
            AddAudit($"Update declined for {app.CandidateId}.");
            return Task.CompletedTask;
        }
        return RunOperationAsync(async token =>
        {
            ClearPlan();
            AddAudit($"Update confirmed for {app.CandidateId} · {app.ReportedInstalledVersion} → {app.Version}.");
            var result = await _updater.RunAsync(app, true, new Progress<string>(text =>
            {
                if (_operationCancellation?.Token == token) DownloadStatus = StatusText = text;
            }), token);
            var severity = result.Outcome switch
            {
                UpgradeOutcome.Verified => AuditSeverity.Info,
                UpgradeOutcome.Failed => AuditSeverity.Error,
                _ => AuditSeverity.Warning
            };
            AddAudit(result.Message, severity);
            if (result.Outcome != UpgradeOutcome.Failed)
            {
                foreach (var old in Offers.Where(o => o.Application?.CandidateId == app.CandidateId).ToArray())
                    Offers.Remove(old);
                SelectedOffer = null;
                NextStep = "Package state changed or needs review. Scan again to refresh the inventory and history.";
            }
            DownloadStatus = StatusText = result.Message;
            RefreshSearch();
        });
    }
}
