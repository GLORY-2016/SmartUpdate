using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using SmartUpdate.Engine.Acquisition;
using SmartUpdate.Engine.Applications;
using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Health;
using SmartUpdate.Engine.Installation;

namespace SmartUpdate.Gui;

public partial class MainWindow
{
    private sealed record HealthLine(string Name, string Detail, HealthFinding Issue);

    private void ShowHealth()
    {
        var active = _work == Work.Care;
        StopOperation.Visibility = CareStatus.Visibility = Visible(active);
        StopOperation.IsEnabled = _operation?.IsCancellationRequested != true;
        StopOperation.Content = T("StopCareLabel");
        VerifyWindows.IsEnabled = RepairWindows.IsEnabled = _work == Work.Idle;
        LocalScan.IsEnabled = _work is Work.Idle or Work.Devices;
        LocalScan.Content = T(_work == Work.Devices ? "Stop" : "LocalCheck");
        var previous = (HealthList.SelectedItem as HealthLine)?.Issue;
        var findings = _scan?.Findings ?? [];
        HealthSummary.Text = _work == Work.Devices ? T("Working") : _scan == null ? T("InspectHint") :
            $"{T("Observations")}  {findings.Count}    ·    {T("PathChecks")}  {_scan.CheckedPaths}    ·    " +
            $"{T("Unreadable")}  {_scan.Inventory.UnreadableFileChecks ?? 0}";
        HealthTab.Content = T("Health") + (findings.Count > 0 ? $"  ·  {findings.Count}" : "");
        var rows = findings.OrderBy(f => f.Kind == FindingKind.Runtime)
            .Select(f => new HealthLine(f.Item, f.Kind switch
            {
                FindingKind.ApplicationFolder => T("MissingAppFolder"),
                FindingKind.ApplicationFile => $"{T("MissingAppFile")}  ·  {Path.GetFileName(f.LocalPath)}",
                FindingKind.SystemFile => T("MissingWindows"),
                FindingKind.Runtime => $"{T("RuntimeFiles")}  ·  {f.Evidence.Split(':').Last().Trim()}",
                FindingKind.MissingInf => $"{T("MissingInfLabel")}  ·  {f.Evidence.Split(' ')[0]}",
                _ => f.Evidence
            }, f)).ToArray();
        HealthList.ItemsSource = rows;
        HealthList.SelectedItem = rows.FirstOrDefault(r => r.Issue == previous) ?? rows.FirstOrDefault();
        HealthButtons();
    }

    private void HealthSelected(object sender, SelectionChangedEventArgs e) => HealthButtons();

    private void HealthButtons()
    {
        var issue = (HealthList.SelectedItem as HealthLine)?.Issue;
        var (action, hint) = issue?.Kind switch
        {
            FindingKind.ApplicationFolder or FindingKind.ApplicationFile => ("FixApp", "FixHint"),
            FindingKind.Runtime => ("RuntimeDownload", "RuntimeHint"),
            FindingKind.Device or FindingKind.MissingDriver or FindingKind.MissingInf => ("DeviceDetails", "DeviceHint"),
            _ => ("RepairOs", "WindowsHintCare")
        };
        RepairButton.Visibility = Visible(issue != null && issue.Kind != FindingKind.SystemFile);
        RepairButton.IsEnabled = _work == Work.Idle;
        RepairButton.Content = T(action);
        HealthHint.Text = T(hint);
    }

    private void StopCare(object? sender, RoutedEventArgs e)
    {
        if (_work != Work.Care) return;
        _operation?.Cancel();
        StopOperation.IsEnabled = false;
        CareStatus.Text = T("FinishingCare");
    }

    private bool ConfirmCare(string message) => MessageBox.Show(this, message, "SmartUpdate",
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void ReportCare(string message, bool warning = false)
    {
        Log(message, warning ? AuditSeverity.Warning : AuditSeverity.Info);
        MessageBox.Show(this, message, "SmartUpdate", MessageBoxButton.OK,
            warning ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    private IProgress<string> CareProgress(CancellationToken token) => new Progress<string>(message =>
    {
        if (_operation?.Token != token) return;
        Log(message);
        if (!token.IsCancellationRequested) CareStatus.Text = message;
    });

    private async Task RecheckAsync(CancellationToken token, bool localOnly = true)
    {
        token.ThrowIfCancellationRequested();
        CareStatus.Text = T("Working");
        var next = await _service.ScanAsync(null, token, localOnly);
        token.ThrowIfCancellationRequested();
        ApplyInventory(next, DriverDiagnostics.Analyze(next.Inventory, next.Drivers));
    }

    private async void InspectLocal(object sender, RoutedEventArgs e) =>
        await RunAsync(Work.Devices, token => RecheckAsync(token));

    private async void RepairSelected(object sender, RoutedEventArgs e)
    {
        if (_work != Work.Idle || HealthList.SelectedItem is not HealthLine { Issue: { } issue }) return;
        if (issue.Kind is FindingKind.Device or FindingKind.MissingDriver or FindingKind.MissingInf)
        {
            SelectFilter(Filter.All);
            var device = DeviceList.Items.Cast<DeviceLine>().FirstOrDefault(r =>
                !string.IsNullOrWhiteSpace(issue.DeviceInstanceId) &&
                string.Equals(r.Finding.Device.DeviceInstanceId, issue.DeviceInstanceId, StringComparison.OrdinalIgnoreCase));
            if (device != null)
            {
                DeviceList.SelectedItem = device;
                DeviceList.ScrollIntoView(device);
            }
            else
            {
                DeviceList.SelectedItem = null;
                Details.Visibility = Visibility.Collapsed;
                ReportCare(issue.NextStep, true);
            }
            return;
        }
        if (issue.Kind == FindingKind.Runtime && issue.RuntimeArchitecture is "x64" or "x86")
        {
            if (!ConfirmCare($"{issue.Item}\n\n{T("RuntimeHint")}\n{T("RuntimeDownload")}?")) return;
            await RunAsync(Work.Care, async token =>
            {
                var manager = new VerifiedDownloadManager(WinGetPackageActions.DownloadFolder, true);
                var progress = new Progress<DownloadProgress>(state =>
                {
                    if (_operation?.Token == token && !token.IsCancellationRequested)
                        CareStatus.Text = $"{state.Received / 1048576d:N1} MB   ·   #{state.Attempt}";
                });
                var package = VendorPackage.VisualCpp(issue.RuntimeArchitecture);
                var receipt = await Task.Run(() => manager.DownloadAsync(package, true, progress, token), token);
                ReportCare($"{T("SavedCare")}\n{receipt.Publisher}\n{receipt.Path}");
            });
            return;
        }
        if (issue.Kind is not (FindingKind.ApplicationFolder or FindingKind.ApplicationFile)) return;
        await RunAsync(Work.Care, async token =>
        {
            CareStatus.Text = T("CheckPackage");
            var recovery = new ApplicationRecovery();
            var target = await recovery.PrepareAsync(issue, token);
            token.ThrowIfCancellationRequested();
            if (!ConfirmCare($"{target.Name}\n{target.Id}   ·   {target.Version}\n\n{T("ConfirmRecovery")}")) return;
            _offersInvalidated = true;
            try
            {
                var result = await recovery.RunAsync(target, true, CareProgress(token), token);
                ReportCare(result.Outcome switch
                {
                    RecoveryOutcome.Downloaded => $"{T("SavedCare")}\n{result.Folder}",
                    RecoveryOutcome.Unknown => T("PathUnknown"),
                    _ => T("PathRestored")
                }, result.Outcome == RecoveryOutcome.Unknown);
            }
            finally { if (!token.IsCancellationRequested) await RecheckAsync(token); }
        });
    }

    private async void VerifyClick(object sender, RoutedEventArgs e) => await MaintainWindowsAsync(false);
    private async void RepairClick(object sender, RoutedEventArgs e) => await MaintainWindowsAsync(true);

    private async Task MaintainWindowsAsync(bool repair)
    {
        var commands = repair ? "DISM /RestoreHealth  →  sfc /scannow" : "DISM /ScanHealth  →  sfc /verifyonly";
        if (_work != Work.Idle || !ConfirmCare($"{T(repair ? "RepairOs" : "VerifyOs")}?\n{commands}\n\n{T("WindowsHintCare")}")) return;
        await RunAsync(Work.Care, async token =>
        {
            var result = await new WindowsMaintenance().RunAsync(repair, true, CareProgress(token), token);
            foreach (var line in result.Evidence) Log(line);
            ReportCare(result.Summary, result.RestartRequired);
            if (repair && !result.RestartRequired) await RecheckAsync(token);
        });
    }

    private async void CacheSelected(object sender, RoutedEventArgs e)
    {
        if (_work != Work.Idle || Selected?.Candidate is not { SourceType: "OfficialMicrosoft", UpdateRevision: int revision } driver ||
            !Guid.TryParse(driver.SourceIdentifier, out var id) || id == Guid.Empty || revision < 0 ||
            !ConfirmCare($"{driver.UpdateTitle}\n{id}   ·   {revision}\n\n{T("CacheConfirm")}")) return;
        await RunAsync(Work.Care, async token =>
        {
            CareStatus.Text = T("CacheDriver");
            var result = await new ProcessWindowsUpdateWorkerClient().DownloadAsync(id, revision, true, token);
            ReportCare(result.Message, !result.Succeeded);
        });
    }

    private void OpenDownloads(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = Directory.CreateDirectory(WinGetPackageActions.DownloadFolder).FullName;
            using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { ReportCare(T("OpenFailed"), true); }
    }
}
