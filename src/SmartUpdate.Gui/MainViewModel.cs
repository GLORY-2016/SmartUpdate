using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Text.Json;
using SmartUpdate.Engine.Applications;
using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Intelligence;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Orchestration;

namespace SmartUpdate.Gui;

public sealed partial class MainViewModel : NotifyObject
{
    private readonly SmartUpdateUiService _service;
    private readonly IUiDialogService _dialog;
    private UiScanResult? _scan;
    private OrchestrationPlan? _plan;
    private string _statusText = "Ready. Scan is read-only.";
    private string _lastScanText = "No scan has been run.";
    private string _planState = "Not generated";
    private string _planSummary = "No plan generated.";
    private string _planIntegrityText = "Plan integrity has not been evaluated.";
    private CancellationTokenSource? _operationCancellation;
    private bool _isBusy;
    private int _progressPercent;
    private string _progressText = "Ready";
    private string _auditJson = "[]";
    private string _snapshotText = "Your scan history is stored on this device.";

    public MainViewModel(SmartUpdateUiService service, IUiDialogService? dialog = null)
    {
        _service = service;
        _dialog = dialog ?? new WpfUiDialogService();
        ScanCommand = new AsyncCommand(() => ScanAsync(false), () => !IsBusy);
        GeneratePlanCommand = new AsyncCommand(GeneratePlanAsync, () => !IsBusy && _scan is { LocalOnly: false });
        ExecutePlanCommand = new AsyncCommand(ExecutePlanAsync,
            () => !IsBusy && _plan is { ComponentCount: > 0, IsBlocked: false } && _plan.ValidateIntegrity());
        CancelCommand = new AsyncCommand(CancelAsync, () => IsBusy);
        ExportAuditJsonCommand = new AsyncCommand(ExportAuditJsonAsync);
        InitializeMaintenance();
        InitializeWorkspace();
    }

    public ICommand ScanCommand { get; }
    public ICommand GeneratePlanCommand { get; }
    public ICommand ExecutePlanCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand ExportAuditJsonCommand { get; }
    public ObservableCollection<DriverRow> Drivers { get; } = new();
    public ObservableCollection<DeviceRow> Devices { get; } = new();
    public ObservableCollection<ApplicationRow> Applications { get; } = new();
    public ObservableCollection<string> SafetyMessages { get; } = new();
    public ObservableCollection<string> PlanWarnings { get; } = new();
    public ObservableCollection<string> PlanBlockers { get; } = new();
    public ObservableCollection<string> PlanReasonSummaries { get; } = new();
    public ObservableCollection<string> PlanDetails { get; } = new();
    public ObservableCollection<AuditRow> AuditEntries { get; } = new();
    public ObservableCollection<SourceStatusRow> SourceStatuses { get; } = new();

    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public string LastScanText { get => _lastScanText; private set => Set(ref _lastScanText, value); }
    public string PlanState { get => _planState; private set => Set(ref _planState, value); }
    public string PlanSummary { get => _planSummary; private set => Set(ref _planSummary, value); }
    public string PlanIntegrityText { get => _planIntegrityText; private set => Set(ref _planIntegrityText, value); }
    public bool IsBusy { get => _isBusy; private set => Set(ref _isBusy, value); }
    public int ProgressPercent { get => _progressPercent; private set => Set(ref _progressPercent, value); }
    public string ProgressText { get => _progressText; private set => Set(ref _progressText, value); }
    public string AuditJson { get => _auditJson; private set => Set(ref _auditJson, value); }
    public string SnapshotText { get => _snapshotText; private set => Set(ref _snapshotText, value); }
    public int BlockedComponentCount { get; private set; }
    public string ExecutePlanText { get; private set; } = "Execute plan (explicit confirmation required)";
    public int DeviceCount => _scan?.Inventory.QualityReport.TotalDevices ?? 0;
    public int DriverManagedDeviceCount => _scan?.Inventory.QualityReport.DriverCandidates ?? 0;
    public int ActionableDriverUpdateCount => _scan?.Drivers.Intelligence.Evaluations
        .Count(evaluation => evaluation.BestDecision?.Actionable == true) ?? 0;
    public int InstalledApplicationCount => _scan?.Inventory.QualityReport.Applications ?? 0;
    public int ActionableApplicationUpdateCount => _scan?.ApplicationReport.Decisions
        .Count(decision => decision.Actionable) ?? 0;
    public int ActionableUpdateCount => ActionableDriverUpdateCount + ActionableApplicationUpdateCount;
    public string WindowsSummary => _scan?.Inventory.RawInventory.OperatingSystem.Caption ?? "Unknown";
    public string Architecture => _scan?.Inventory.RawInventory.OperatingSystem.Architecture ?? "Unknown";
    public string ProcessorSummary => _scan?.Inventory.RawInventory.Hardware.Processor ?? "Not reported";
    public string MemorySummary => _scan?.Inventory.RawInventory.Hardware.TotalMemoryBytes is long bytes
        ? $"{bytes / 1024d / 1024 / 1024:0.#} GB" : "Not reported";
    public string BiosSummary => _scan?.Inventory.RawInventory.Hardware.BiosVersion ?? "Not reported";
    public string HardwareSummary => _scan is null ? "Unknown" :
        $"{_scan.Inventory.RawInventory.Hardware.Manufacturer ?? "Unknown"} {_scan.Inventory.RawInventory.Hardware.Model ?? string.Empty}".Trim();

    private async Task ScanAsync(bool localOnly) =>
        await RunOperationAsync(async cancellationToken =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            StatusText = localOnly ? "Scanning locally…" : "Scanning inventory and update sources…";
            AddAudit(StatusText);
            var progress = new Progress<UiProgress>(p =>
            {
                if (_operationCancellation?.Token == cancellationToken) UpdateProgress(p);
            });
            IsTransfer = true;
            var scan = await _service.ScanAsync(progress, cancellationToken, localOnly);
            cancellationToken.ThrowIfCancellationRequested();
            LoadScan(scan, clock.Elapsed);
        });

    internal UiScanResult? CurrentScan => _scan;

    internal void LoadScan(UiScanResult scan, TimeSpan? elapsed)
    {
        var localOnly = scan.LocalOnly;
        _scan = scan;
        ResetSearch();
        SelectedDevice = null;
        SnapshotText = _service.SnapshotStatus;
        Devices.Clear();
        foreach (var device in _scan.Inventory.NormalizedInventory.Devices)
            Devices.Add(new DeviceRow(device.Name, device.PnpClass ?? "Other",
                device.Manufacturer ?? "Unknown", device.Driver.Provider ?? "Unknown",
                device.Driver.Version ?? "Unknown", device.Driver.Status ?? "Unknown",
                device.Classification.Updateability, device.HardwareIds.FirstOrDefault()));
        Drivers.Clear();
        foreach (var evaluation in _scan.Drivers.Intelligence.Evaluations)
        {
            var best = evaluation.BestDecision;
            var discovered = evaluation.Decisions.FirstOrDefault(decision =>
                decision.Decision.Compatibility == SmartUpdate.Engine.Matching.CompatibilityStatus.Compatible);
            Drivers.Add(new DriverRow(
                evaluation.DecisionEvaluation.MatchResult.Device.Name ?? "Unknown",
                evaluation.DecisionEvaluation.MatchResult.Device.PnpClass ?? "Unknown",
                evaluation.DecisionEvaluation.MatchResult.InstalledDriver.Driver?.Version ?? "Unknown",
                best?.Decision.Candidate.Version ?? discovered?.Decision.Candidate.Version ?? "Unknown",
                localOnly ? "Not checked" : evaluation.Decisions.Count == 0 && _scan.Drivers.Discovery?.Status == DiscoveryStatus.SourceUnavailable
                    ? "Source unavailable" : UiStateFormatter.DriverState(evaluation),
                best?.RiskLevel.ToString() ?? discovered?.RiskLevel.ToString() ?? "Unknown",
                best?.Importance.ToString() ?? discovered?.Importance.ToString() ?? "Unknown",
                best?.Explanation ?? discovered?.Explanation ?? evaluation.Reason ?? "No candidate discovered."));
        }
        Applications.Clear();
        foreach (var evaluation in _scan.ApplicationEvaluations)
        {
            var application = evaluation.MatchResult.Installed;
            var decision = UiStateFormatter.RelevantApplicationDecision(evaluation);
            Applications.Add(new ApplicationRow(application.ProductName,
                application.Publisher ?? "Unknown", application.Version ?? "Unknown",
                localOnly ? "Not checked" : decision is null
                    ? UiStateFormatter.ApplicationStateWithoutMatch(_scan.ApplicationDiscovery.Status)
                    : UiStateFormatter.FormatApplicationDecision(decision.State),
                decision?.Candidate.Source ?? application.Source ?? "Registry",
                decision?.Candidate.Version ?? "—",
                localOnly ? "Local scan only" : decision?.Explanation ?? UiStateFormatter.ApplicationSafety(_scan.ApplicationDiscovery.Status)));
        }
        SourceStatuses.Clear();
        SourceStatuses.Add(_scan.Inventory.CollectionWarnings.Count > 0
            ? new SourceStatusRow("Local inventory", "Partial inventory", "CHECK ACTIVITY")
            : new SourceStatusRow("Local inventory", "Collected", "READY"));
        var unreadable = _scan.Inventory.UnreadableFileChecks ?? 0;
        SourceStatuses.Add(new SourceStatusRow("Local file checks",
            $"{_scan.CheckedPaths - unreadable} of {_scan.CheckedPaths} paths checked",
            unreadable > 0 ? "PARTIAL" : "READY"));
        if (localOnly)
            SourceStatuses.Add(new SourceStatusRow("Windows Update and WinGet", "Local scan only", "NOT CHECKED"));
        foreach (var warning in _scan.Inventory.CollectionWarnings)
            AddAudit(warning, AuditSeverity.Warning);
        foreach (var source in _scan.Drivers.SourceResults)
            SourceStatuses.Add(new SourceStatusRow(source.SourceName,
                UiStateFormatter.DriverSourceState(source.Status),
                UiStateFormatter.SourceBadge(source.Status)));
        foreach (var source in _scan.ApplicationDiscovery.Sources)
            SourceStatuses.Add(new SourceStatusRow(source.SourceName,
                UiStateFormatter.ApplicationSourceState(source.Status),
                UiStateFormatter.SourceBadge(source.Status)));
        SafetyMessages.Clear();
        SafetyMessages.Add(localOnly ? "Local scan only. Run a full scan to check for updates." :
            $"Application discovery: {UiStateFormatter.ApplicationState(_scan.ApplicationDiscovery.Status)}.");
        SafetyMessages.Add("Normal scanning does not download, execute, install, or reboot.");
        SafetyMessages.Add($"{_scan.Drivers.Intelligence.CandidatesEvaluated} driver candidates were evaluated; this is not an update count.");
        LastScanText = $"{(localOnly ? "Local" : "Full")} scan · {_scan.Inventory.CollectedAtUtc.ToLocalTime():g}" +
            (elapsed.HasValue ? $" · {elapsed.Value.TotalSeconds:0.0} s" : "");
        RefreshMaintenance(_scan);
        RefreshWorkspace(_scan);
        ProgressPercent = 100;
        StatusText = (PartialScan ? "Partial scan" : "Scan complete") +
            $" · {Findings.Count} health notes · {Offers.Count} download options";
        AddAudit(StatusText);
        foreach (var warning in _scan.ApplicationDiscovery.Warnings.Concat(
            _scan.Drivers.SourceResults.SelectMany(s => s.Warnings)))
            AddAudit(warning, AuditSeverity.Warning);
        OnPropertyChanged(nameof(DeviceCount));
        OnPropertyChanged(nameof(DriverManagedDeviceCount));
        OnPropertyChanged(nameof(ActionableDriverUpdateCount));
        OnPropertyChanged(nameof(InstalledApplicationCount));
        OnPropertyChanged(nameof(ActionableApplicationUpdateCount));
        OnPropertyChanged(nameof(ActionableUpdateCount));
        OnPropertyChanged(nameof(WindowsSummary));
        OnPropertyChanged(nameof(Architecture));
        OnPropertyChanged(nameof(HardwareSummary));
        OnPropertyChanged(nameof(ProcessorSummary));
        OnPropertyChanged(nameof(MemorySummary));
        OnPropertyChanged(nameof(BiosSummary));
        ((AsyncCommand)GeneratePlanCommand).RaiseCanExecuteChanged();
    }

    private Task GeneratePlanAsync()
    {
        if (_scan is null) return Task.CompletedTask;
        _plan = _service.BuildPlan(_scan);
        PlanState = _plan.IsBlocked ? "Blocked" :
            _plan.ComponentCount == 0 ? "No executable updates" : "Review required";
        PlanSummary = _plan.ComponentCount == 0
            ? "No executable updates in this plan."
            : $"{_plan.DriverIntents.Count} driver updates, {_plan.ApplicationIntents.Count} application updates. " +
              $"Order: {string.Join(" → ", _plan.Ordering.Select(id => id.StartsWith("driver:", StringComparison.OrdinalIgnoreCase) ? "Drivers" : "Applications"))}";
        PlanIntegrityText = _plan.ValidateIntegrity()
            ? $"Integrity valid ({_plan.IntegrityHash})."
            : "Integrity failure. Execution is blocked.";
        Replace(PlanWarnings, _plan.Warnings);
        Replace(PlanBlockers, _plan.BlockingReasons);
        Replace(PlanReasonSummaries, UiStateFormatter.PlanReasons(_plan));
        Replace(PlanDetails, _plan.Warnings.Concat(_plan.BlockingReasons).Distinct(StringComparer.Ordinal));
        BlockedComponentCount = _plan.BlockingReasons.Count;
        ExecutePlanText = _plan.ComponentCount == 0
            ? "No executable updates"
            : "Execute plan (explicit confirmation required)";
        OnPropertyChanged(nameof(BlockedComponentCount));
        OnPropertyChanged(nameof(ExecutePlanText));
        AddAudit($"Plan generated: {_plan.PlanId}; integrity valid={_plan.ValidateIntegrity()}.");
        RefreshCommands();
        StatusText = "Plan generated read-only. Explicit confirmation is required before execution.";
        ((AsyncCommand)ExecutePlanCommand).RaiseCanExecuteChanged();
        return Task.CompletedTask;
    }

    private async Task ExecutePlanAsync()
    {
        if (_plan is null) return;
        if (!_plan.ValidateIntegrity())
        {
            MessageBox.Show("The plan integrity check failed. Execution was blocked.",
                "SmartUpdate", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!_dialog.Confirm("Confirm SmartUpdate execution", BuildConfirmationText(_plan)))
        {
            AddAudit("Execution confirmation declined.", AuditSeverity.Warning);
            return;
        }
        await RunOperationAsync(async cancellationToken =>
        {
            StatusText = "Executing through existing installation engines...";
            AddAudit($"Explicit authorization granted for plan {_plan.PlanId}.");
            var result = await _service.ExecutePlanAsync(_plan,
                new Progress<UiProgress>(UpdateProgress), cancellationToken);
            AddAudit($"Execution result: {result.State}.");
            foreach (var item in result.Items)
                AddAudit($"{item.IntentId}: {item.State}.",
                    item.State is OrchestrationResultState.Failed or OrchestrationResultState.Blocked
                        ? AuditSeverity.Error : AuditSeverity.Info);
            StatusText = result.State == OrchestrationResultState.WaitingForReboot
                ? "Restart required. SmartUpdate will not restart automatically."
                : $"Execution finished: {result.State}.";
            if (result.State == OrchestrationResultState.WaitingForReboot)
                AddAudit("Restart required; SmartUpdate will not restart automatically.", AuditSeverity.Warning);
            PlanState = result.State.ToString();
        });
    }

    private Task CancelAsync()
    {
        _operationCancellation?.Cancel();
        StatusText = "Stop requested. Active installers and repairs finish their current step.";
        return Task.CompletedTask;
    }

    private async Task RunOperationAsync(Func<CancellationToken, Task> action)
    {
        if (IsBusy) return;
        using var cancellation = new CancellationTokenSource();
        _operationCancellation = cancellation;
        IsBusy = true;
        ProgressPercent = 0;
        ProgressText = "Working";
        RefreshCommands();
        try
        {
            await RunGuardedAsync(() => action(cancellation.Token));
        }
        finally
        {
            if (ReferenceEquals(_operationCancellation, cancellation))
                _operationCancellation = null;
            IsBusy = false;
            IsTransfer = false;
            ProgressText = "Idle";
            RefreshSearch();
            RefreshCommands();
        }
    }

    private async Task RunGuardedAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException)
        {
            StatusText = "Operation cancelled.";
            AddAudit("Operation cancelled.", AuditSeverity.Warning);
        }
        catch (Exception exception)
        {
            StatusText = "Operation failed; see audit.";
            AddAudit($"Engine error: {exception.GetType().Name}: {exception.Message}", AuditSeverity.Error);
            _dialog.ShowError(exception.Message);
        }
    }

    private void AddAudit(string message, AuditSeverity severity = AuditSeverity.Info) =>
        AuditEntries.Insert(0, new AuditRow(DateTimeOffset.Now, severity, message));

    private void UpdateProgress(UiProgress progress)
    {
        if (!IsBusy) return;
        ProgressText = progress.Status;
        ProgressPercent = Math.Clamp(progress.Percent, 0, 100);
    }

    private Task ExportAuditJsonAsync()
    {
        AuditJson = _service.ExportAuditJson(AuditEntries);
        return Task.CompletedTask;
    }

    public string BuildConfirmationText(OrchestrationPlan plan)
    {
        var lines = plan.DriverIntents.Select(intent =>
            $"Driver: {intent.Package.Device.Name} -> {intent.Package.CandidateId} " +
            $"({intent.Package.Match?.Candidate.Version ?? "unknown"})")
            .Concat(plan.ApplicationIntents.Select(intent =>
                $"Application: {intent.Manifest.Name} -> {intent.Manifest.CandidateId} " +
                $"({intent.Manifest.Version})"));
        return $"The following {plan.ComponentCount} update(s) will be installed in order:\n\n" +
            string.Join("\n", lines) +
            "\n\nSmartUpdate will not restart the computer automatically.";
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> values)
    {
        target.Clear();
        foreach (var value in values) target.Add(value);
    }

}

public static class UiStateFormatter
{
    public static ApplicationDecision? RelevantApplicationDecision(ApplicationDecisionResult evaluation)
    {
        var bestMatch = evaluation.MatchResult.BestMatch;
        return bestMatch is null ? null : evaluation.Decisions.FirstOrDefault(decision =>
            string.Equals(decision.CandidateId, bestMatch.CandidateId,
                StringComparison.OrdinalIgnoreCase));
    }

    public static string DriverState(DriverIntelligenceEvaluation evaluation)
    {
        var best = evaluation.BestDecision;
        if (best is not null)
            return best.Decision.Compatibility.ToString() switch
            {
                "Incompatible" => "Incompatible",
                _ when !best.Actionable && best.State == DriverIntelligenceState.NotEligible => "Blocked",
                _ when best.Actionable => "Actionable update",
                _ => best.Decision.State.ToString()
            };
        if (evaluation.Decisions.Count == 0)
            return "No candidate discovered";
        if (evaluation.Decisions.All(decision =>
                decision.Decision.Compatibility == SmartUpdate.Engine.Matching.CompatibilityStatus.Incompatible))
            return "No compatible candidate";
        if (evaluation.Decisions.Any(decision =>
                decision.Decision.State == SmartUpdate.Engine.Decision.DecisionState.Unknown))
            return "Candidate found; version unknown";
        if (evaluation.Warnings.Any(warning =>
                warning.Contains("unavailable", StringComparison.OrdinalIgnoreCase) ||
                warning.Contains("source", StringComparison.OrdinalIgnoreCase)))
            return "Source unavailable";
        return "Unknown";
    }

    public static string ApplicationState(ApplicationSourceStatus status) =>
        status switch
        {
            ApplicationSourceStatus.SourceUnavailable => "Source unavailable",
            ApplicationSourceStatus.NotFound => "No updates",
            ApplicationSourceStatus.Found => "Candidate found",
            ApplicationSourceStatus.Failed => "Source unavailable",
            ApplicationSourceStatus.Cancelled => "Cancelled",
            _ => "Unknown"
        };

    public static string FormatApplicationDecision(ApplicationDecisionState state) =>
        state switch
        {
            ApplicationDecisionState.Update => "Update available",
            ApplicationDecisionState.NoUpdate => "Up to date",
            ApplicationDecisionState.Downgrade => "Older candidate",
            ApplicationDecisionState.Blocked => "Blocked",
            _ => "Version unknown"
        };

    public static string ApplicationStateWithoutMatch(ApplicationSourceStatus status) =>
        status switch
        {
            ApplicationSourceStatus.SourceUnavailable => "Source unavailable",
            ApplicationSourceStatus.Failed => "Source unavailable",
            ApplicationSourceStatus.Cancelled => "Cancelled",
            _ => "No update found for this application"
        };

    public static string DriverSourceState(DiscoverySourceStatus status) =>
        status switch
        {
            DiscoverySourceStatus.Found => "Candidate found",
            DiscoverySourceStatus.NotFound => "No updates",
            DiscoverySourceStatus.SourceUnavailable or DiscoverySourceStatus.NetworkError
                or DiscoverySourceStatus.Timeout => "Source unavailable",
            DiscoverySourceStatus.Cancelled => "Cancelled",
            _ => "Unknown"
        };

    public static string ApplicationSourceState(ApplicationSourceStatus status) =>
        ApplicationState(status);

    public static string SourceBadge(object status) =>
        status.ToString() switch
        {
            "Found" => "FOUND",
            "NotFound" => "NO UPDATES",
            "SourceUnavailable" or "NetworkError" or "Timeout" or "Failed" => "UNAVAILABLE",
            "Cancelled" => "CANCELLED",
            _ => "UNKNOWN"
        };

    public static string ApplicationSafety(ApplicationSourceStatus status) =>
        status == ApplicationSourceStatus.SourceUnavailable
            ? "Discovery source unavailable; not treated as up to date."
            : "No candidate evaluated.";

    public static IEnumerable<string> PlanReasons(OrchestrationPlan plan)
    {
        yield return $"Blocked components: {plan.BlockingReasons.Count}";
        if (plan.ComponentCount == 0)
            yield return "No validated update candidate";
        if (plan.Warnings.Any(warning => warning.Contains("unavailable", StringComparison.OrdinalIgnoreCase)))
            yield return "Discovery source unavailable";
        if (plan.Warnings.Any(warning => warning.Contains("excluded", StringComparison.OrdinalIgnoreCase)))
            yield return "Component not eligible";
        if (plan.BlockingReasons.Any(reason => reason.Contains("Unknown", StringComparison.OrdinalIgnoreCase)))
            yield return "Unknown state";
    }
}

public sealed record DriverRow(string DeviceName, string DeviceClass, string CurrentVersion,
    string CandidateVersion, string State, string Risk, string Importance, string Evidence);
public sealed record DeviceRow(string Name, string DeviceClass, string Manufacturer,
    string DriverProvider, string DriverVersion, string DeviceStatus, string SupportState,
    NormalizedHardwareId? Hardware = null)
{
    public string? ComponentVendor => Hardware?.Bus == "PCI" ? Hardware.VendorId switch
    {
        "8086" => "Intel",
        "1002" or "1022" => "AMD",
        "10DE" => "NVIDIA",
        _ => null
    } : null;
}
public sealed record ApplicationRow(string Name, string Publisher, string InstalledVersion,
    string Decision, string Source, string CandidateVersion, string Safety);
public sealed record SourceStatusRow(string Source, string Status, string Badge);
public enum AuditSeverity { Info, Warning, Error }
public sealed record AuditRow(DateTimeOffset Timestamp, AuditSeverity Severity, string Message)
{
    public string Display => $"{Timestamp:u} [{Severity.ToString().ToUpperInvariant()}] {Message}";
}

public abstract class NotifyObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        OnPropertyChanged(name);
    }
}

public sealed class AsyncCommand : ICommand
{
    private readonly Func<Task> _execute;
    private readonly Func<bool>? _canExecute;
    private bool _running;
    public AsyncCommand(Func<Task> execute, Func<bool>? canExecute = null) =>
        (_execute, _canExecute) = (execute, canExecute);
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => !_running && (_canExecute?.Invoke() ?? true);
    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter)) return;
        _running = true;
        RaiseCanExecuteChanged();
        try { await _execute(); }
        finally { _running = false; RaiseCanExecuteChanged(); }
    }
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
