using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using SmartUpdate.Engine.Acquisition;
using SmartUpdate.Engine.Applications;
using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Health;
using SmartUpdate.Engine.Installation;
using SmartUpdate.Engine.Matching;

namespace SmartUpdate.Gui;

public sealed record DownloadOption(string Name, string Source, string Details,
    VendorPackage? Vendor = null, ApplicationCandidate? Application = null, DriverCandidate? Driver = null)
{
    public bool CanDownload => Vendor != null || Application != null || Driver != null;
    public IReadOnlyList<string> MatchedDeviceIds { get; init; } = [];

    public bool RelatesTo(HealthFinding issue) => issue.Kind switch
    {
        FindingKind.Runtime => issue.RuntimeArchitecture is "x86" or "x64" &&
            Vendor?.RuntimeArchitecture == issue.RuntimeArchitecture,
        FindingKind.ApplicationFile or FindingKind.ApplicationFolder =>
            WinGetPackageActions.ValidId(issue.PackageId) && Application?.PackageManagerId == issue.PackageId,
        FindingKind.Device or FindingKind.MissingDriver or FindingKind.MissingInf =>
            Driver != null && !string.IsNullOrWhiteSpace(issue.DeviceInstanceId) &&
            MatchedDeviceIds.Contains(issue.DeviceInstanceId, StringComparer.OrdinalIgnoreCase),
        _ => false
    };
}

public sealed record SupportLink(string Name, string Url);

public sealed partial class MainViewModel
{
    private readonly WindowsMaintenance _maintenance = new();
    private readonly ModelCatalog _catalog = new();
    private HealthFinding? _finding;
    private DownloadOption? _offer;
    private DeviceRow? _selectedDevice;
    private string _healthStatus = "Run a device scan for local checks.";
    private string _catalogStatus = "Scan first to identify your PC manufacturer.";
    private string _downloadStatus = "Select an item to review its source and target.";
    private string _windowsStatus = "Windows integrity has not been checked.";
    private bool _isTransfer;
    public ObservableCollection<HealthFinding> Findings { get; } = [];
    public ObservableCollection<DownloadOption> Offers { get; } = [];
    public ObservableCollection<string> FileEvidence { get; } = [];
    public IReadOnlyList<SupportLink> SupportSites { get; } =
    [
        new("Intel · Driver & Support Assistant", "https://www.intel.com/content/www/us/en/support/detect.html"),
        new("AMD · Drivers and support", "https://www.amd.com/en/support/download/drivers.html"),
        new("NVIDIA · Driver search", "https://www.nvidia.com/en-us/drivers/"),
        new("Lenovo · PC support", "https://pcsupport.lenovo.com/"),
        new("Dell · Drivers and downloads", "https://www.dell.com/support/home/en-us?app=drivers"),
        new("HP · Software and drivers", "https://support.hp.com/us-en/drivers"),
        new("Microsoft · Update Catalog", "https://www.catalog.update.microsoft.com/")
    ];
    public SupportLink? SelectedSite { get; set; }
    public DeviceRow? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            Set(ref _selectedDevice, value);
            OnPropertyChanged(nameof(DeviceSupportText));
            RefreshCommands();
        }
    }
    public string DeviceSupportText => SelectedDevice?.ComponentVendor is { } vendor ?
        $"Open {vendor} support" : "Component support";
    public string HealthStatus { get => _healthStatus; private set => Set(ref _healthStatus, value); }
    public string CatalogStatus { get => _catalogStatus; private set => Set(ref _catalogStatus, value); }
    public string DownloadStatus { get => _downloadStatus; private set => Set(ref _downloadStatus, value); }
    public string WindowsStatus { get => _windowsStatus; private set => Set(ref _windowsStatus, value); }
    public bool IsTransfer { get => _isTransfer; private set => Set(ref _isTransfer, value); }
    public HealthFinding? SelectedFinding
    {
        get => _finding;
        set { Set(ref _finding, value); RefreshCommands(); }
    }
    public DownloadOption? SelectedOffer
    {
        get => _offer;
        set { Set(ref _offer, value); RefreshCommands(); }
    }

    public AsyncCommand CheckCommand { get; private set; } = null!;
    public AsyncCommand RepairCommand { get; private set; } = null!;
    public AsyncCommand DownloadCommand { get; private set; } = null!;
    public AsyncCommand RepairAppCommand { get; private set; } = null!;
    public AsyncCommand RepairFolderCommand { get; private set; } = null!;
    public AsyncCommand CatalogCommand { get; private set; } = null!;
    public AsyncCommand HardwareCommand { get; private set; } = null!;
    public AsyncCommand DeviceCatalogCommand { get; private set; } = null!;
    public AsyncCommand ComponentCommand { get; private set; } = null!;
    public AsyncCommand SiteCommand { get; private set; } = null!;
    public AsyncCommand FolderCommand { get; private set; } = null!;

    private void InitializeMaintenance()
    {
        SelectedSite = SupportSites[^1];
        CheckCommand = new(() => RunWindowsAsync(false), () => !IsBusy);
        RepairCommand = new(() => RunWindowsAsync(true), () => !IsBusy);
        DownloadCommand = new(DownloadAsync, () => !IsBusy && SelectedOffer?.CanDownload == true);
        RepairAppCommand = new(() => RepairAppAsync(false), () => !IsBusy && SelectedOffer?.Application != null);
        RepairFolderCommand = new(() => RepairAppAsync(true),
            () => !IsBusy && SelectedFinding?.Kind is FindingKind.ApplicationFolder or FindingKind.ApplicationFile);
        CatalogCommand = new(SearchCatalogAsync, () => !IsBusy && _scan != null &&
            ModelCatalog.Manufacturer(_scan.Inventory.RawInventory.Hardware) != null);
        HardwareCommand = new(() => SearchHardwareAsync(SelectedFinding?.HardwareId),
            () => !IsBusy && !string.IsNullOrWhiteSpace(SelectedFinding?.HardwareId));
        DeviceCatalogCommand = new(() => SearchHardwareAsync(SelectedDevice?.Hardware?.Raw),
            () => !IsBusy && !string.IsNullOrWhiteSpace(SelectedDevice?.Hardware?.Raw));
        ComponentCommand = new(() => RunGuardedAsync(() =>
        {
            var link = SupportSites.First(s => s.Name.StartsWith(SelectedDevice!.ComponentVendor! + " ", StringComparison.Ordinal));
            return OpenAsync(link.Url);
        }), () => !IsBusy && SelectedDevice?.ComponentVendor != null);
        SiteCommand = new(() => RunGuardedAsync(() => SelectedSite is { } site && SupportSites.Contains(site)
            ? OpenAsync(site.Url) : Task.CompletedTask));
        FolderCommand = new(() => RunGuardedAsync(() =>
        {
            Directory.CreateDirectory(WinGetPackageActions.DownloadFolder);
            return OpenAsync(WinGetPackageActions.DownloadFolder);
        }));
    }

    private Task SearchHardwareAsync(string? id) => RunGuardedAsync(() =>
    {
        if (string.IsNullOrEmpty(id) || !_dialog.Confirm("Search Microsoft Update Catalog",
            $"Open a browser and send this hardware ID to Microsoft?\n\n{id}")) return Task.CompletedTask;
        return OpenAsync("https://www.catalog.update.microsoft.com/Search.aspx?q=" + Uri.EscapeDataString(id));
    });

    private static Task OpenAsync(string target)
    {
        using var process = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        return Task.CompletedTask;
    }

    private void RefreshCommands()
    {
        foreach (var command in new[] { ScanCommand, GeneratePlanCommand, ExecutePlanCommand, CancelCommand,
            CheckCommand, RepairCommand, DownloadCommand, RepairAppCommand, RepairFolderCommand, CatalogCommand,
            HardwareCommand, DeviceCatalogCommand, ComponentCommand, LocalScanCommand, SaveReportCommand, UpgradeCommand,
            RelatedPackagesCommand })
            ((AsyncCommand)command).RaiseCanExecuteChanged();
    }

    private void ClearPlan()
    {
        _plan = null;
        PlanState = "Not generated";
        PlanSummary = "No plan generated.";
        PlanIntegrityText = "Plan integrity has not been evaluated.";
        PlanDetails.Clear();
        PlanWarnings.Clear();
        PlanBlockers.Clear();
        PlanReasonSummaries.Clear();
        ExecutePlanText = "Execute plan (explicit confirmation required)";
        BlockedComponentCount = 0;
        OnPropertyChanged(nameof(ExecutePlanText));
        OnPropertyChanged(nameof(BlockedComponentCount));
    }

    private void RefreshMaintenance(UiScanResult scan)
    {
        ClearPlan();
        SelectedFinding = null;
        SelectedOffer = null;
        Replace(Findings, scan.Findings);
        HealthStatus = Findings.Count == 0 ? "No issues detected by local checks. Verify Windows for a deeper check."
            : $"{Findings.Count} findings · Optional runtimes are only needed by some applications.";
        var maker = ModelCatalog.Manufacturer(scan.Inventory.RawInventory.Hardware);
        if (scan.Inventory.CollectionWarnings.Count > 0)
            HealthStatus = $"Partial inventory · {Findings.Count} findings. Review Activity for skipped sources.";
        if (scan.Inventory.UnreadableFileChecks is > 0 and var unreadable)
            HealthStatus = $"{Findings.Count} findings · {unreadable} of {scan.CheckedPaths} paths inaccessible. See Activity.";
        CatalogStatus = maker == null ? "Use the support sites below for this model."
            : $"Check the {maker} catalog for deployment packs. Model matches require release review.";
        SelectedSite = SupportSites.FirstOrDefault(s => maker != null && s.Name.StartsWith(maker, StringComparison.Ordinal))
            ?? SupportSites[^1];
        OnPropertyChanged(nameof(SelectedSite));
        Offers.Clear();
        foreach (var issue in Findings.Where(f => f.RuntimeArchitecture != null))
            Offers.Add(new(issue.Item, "Microsoft", "Optional runtime · signature required",
                VendorPackage.VisualCpp(issue.RuntimeArchitecture!)));
        var matchedDrivers = from result in scan.Drivers.Matching.Results
                             from match in result.Candidates
                             let driver = match.Candidate
                             where match.Compatibility == CompatibilityStatus.Compatible && match.Category == MatchCategory.ExactMatch &&
                                   driver.SourceType == "OfficialMicrosoft" && driver.UpdateRevision > 0 &&
                                   Guid.TryParse(driver.SourceIdentifier, out _)
                             group new { driver, result.Device.DeviceInstanceId } by
                                 new { driver.SourceIdentifier, driver.UpdateRevision };
        foreach (var group in matchedDrivers)
        {
            var driver = group.First().driver;
            Offers.Add(new(driver.UpdateTitle ?? driver.CandidateId, "Windows Update",
                $"Exact hardware ID · revision {driver.UpdateRevision} · Windows cache only", Driver: driver)
                { MatchedDeviceIds = group.Select(x => x.DeviceInstanceId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() });
        }
        foreach (var app in scan.ApplicationDiscovery.Candidates.Where(a =>
            a.Source == "WinGet" && WinGetPackageActions.ValidId(a.PackageManagerId) &&
            WinGetPackageActions.ValidVersion(a.Version)).OrderByDescending(WinGetUpgrade.IsEligible))
            Offers.Add(new(app.Name, "WinGet",
                $"{app.PackageManagerId} · {app.ReportedInstalledVersion ?? "unknown"} → {app.Version}" +
                (WinGetUpgrade.IsEligible(app) ? "" : " · review only"), Application: app));
        DownloadStatus = Offers.Count == 0 ? "No package options from this scan. Review source status on Overview."
            : "Select a package to review the available actions.";
        if (scan.LocalOnly) DownloadStatus = "Local scan. Run a full scan for WinGet and Windows Update results.";
    }

    private Task SearchCatalogAsync() => RunOperationAsync(async token =>
    {
        ResetSearch();
        var inventory = _scan!.Inventory;
        StatusText = "Checking the manufacturer's catalog…";
        CatalogStatus = "Matching the public catalog locally…";
        SelectedOffer = null;
        foreach (var pack in Offers.Where(o => o.Source == "Model catalog").ToArray()) Offers.Remove(pack);
        CatalogResult result;
        try { result = await _catalog.SearchAsync(inventory, token); }
        catch { CatalogStatus = "Catalog check incomplete. Check Activity."; throw; }
        CatalogStatus = result.Summary;
        foreach (var pack in result.Packs.Reverse())
            Offers.Insert(0, new(pack.Model, "Model catalog", $"{pack.Target} · {pack.Reference} · " +
                (pack.Package != null ? "Full deployment pack" : "Reference only · use vendor site"), pack.Package));
        StatusText = "Catalog check finished.";
        AddAudit(CatalogStatus);
    });

    private Task RunWindowsAsync(bool repair)
    {
        var prompt = repair
            ? "Run DISM /RestoreHealth and SFC /scannow as administrator? Windows may download repair files and replace protected files."
            : "Run DISM /ScanHealth and SFC /verifyonly as administrator? This may take several minutes. No repair is requested.";
        if (!_dialog.Confirm(repair ? "Repair Windows" : "Verify Windows",
            prompt + "\n\nWindows may prompt twice. Stop takes effect between tools. No automatic restart."))
            return Task.CompletedTask;
        return RunOperationAsync(async token =>
        {
            FileEvidence.Clear();
            if (repair) ClearPlan();
            WindowsStatus = "Waiting for Windows…";
            AddAudit(repair ? "Windows repair confirmed." : "Windows verification confirmed.");
            var progress = new Progress<string>(message =>
            {
                if (IsBusy) StatusText = WindowsStatus = message;
            });
            try
            {
                var report = await Task.Run(() => _maintenance.RunAsync(repair, true, progress, token), token);
                Replace(FileEvidence, report.Evidence);
                StatusText = WindowsStatus = report.Summary;
                AddAudit(report.Summary);
                foreach (var line in report.Evidence) AddAudit(line);
            }
            catch { WindowsStatus = "Operation incomplete. See Activity."; throw; }
        });
    }

    private Task RepairAppAsync(bool fromFinding)
    {
        var name = fromFinding ? SelectedFinding!.Item : SelectedOffer!.Name;
        var packageId = fromFinding ? null : SelectedOffer!.Application!.PackageManagerId;
        return RunOperationAsync(async token =>
        {
            StatusText = "Checking installed package…";
            var id = packageId ?? await WinGetPackageActions.ResolveInstalledIdAsync(name, token);
            if (!_dialog.Confirm("Repair application", $"Run WinGet repair for {name}?\n\nExact ID: {id}\n" +
                "This may download files and run the publisher's repair program. An active repair will finish before cancellation."))
            {
                StatusText = "Repair declined.";
                return;
            }
            ClearPlan();
            StatusText = $"Repairing {id}…";
            AddAudit($"Repair confirmed for {id}.");
            await WinGetPackageActions.RepairAsync(id, true, token);
            StatusText = "WinGet completed. Scan again to check the application.";
            AddAudit(StatusText);
        });
    }

    private Task DownloadAsync()
    {
        var offer = SelectedOffer!;
        if (!Offers.Contains(offer) || !offer.CanDownload || !_dialog.Confirm("Confirm download",
            $"{offer.Name}\n{offer.Source} · {offer.Details}\n\n" +
            (offer.Source == "Model catalog" ? "This is a full driver pack and may be several GB.\n" : "") +
            "Download only? No installer will be run.")) return Task.CompletedTask;
        return RunOperationAsync(async token =>
        {
            StatusText = $"Downloading {offer.Name}…";
            DownloadStatus = "Waiting for source…";
            AddAudit($"Download confirmed: {offer.Name} · {offer.Source}.");
            try
            {
                if (offer.Vendor is { } vendor)
                {
                    var manager = new VerifiedDownloadManager(WinGetPackageActions.DownloadFolder,
                        vendor.RuntimeArchitecture != null);
                    var progress = new Progress<DownloadProgress>(state =>
                    {
                        if (_operationCancellation?.Token != token) return;
                        IsTransfer = state.Total > 0;
                        ProgressPercent = state.Total > 0 ? (int)(state.Received * 100 / state.Total.Value) : 0;
                        ProgressText = $"Try {state.Attempt} · {state.Received / 1048576d:N1} MB";
                        DownloadStatus = $"{ProgressText} · {ProgressPercent}% · Verification required before release.";
                    });
                    var receipt = await Task.Run(() => manager.DownloadAsync(vendor, true, progress, token), token);
                    DownloadStatus = $"Verified {receipt.Publisher} · {Path.GetFileName(receipt.Path)}";
                    AddAudit($"SHA-256: {receipt.Sha256}");
                }
                else if (offer.Application is { } app)
                {
                    var path = await WinGetPackageActions.DownloadAsync(app.PackageManagerId!, app.Version, true, token);
                    DownloadStatus = $"WinGet saved {app.PackageManagerId} in {path}";
                }
                else if (offer.Driver is { } driver)
                {
                    var result = await new ProcessWindowsUpdateWorkerClient().DownloadAsync(
                        Guid.Parse(driver.SourceIdentifier!), driver.UpdateRevision!.Value, true, token);
                    if (!result.Succeeded) throw new IOException(result.Message);
                    DownloadStatus = result.Message;
                }
                StatusText = "Download finished. Nothing installed.";
                AddAudit(DownloadStatus);
            }
            catch { DownloadStatus = "Download incomplete. See Activity. Retry supported direct downloads to resume."; throw; }
            finally { IsTransfer = false; }
        });
    }
}
