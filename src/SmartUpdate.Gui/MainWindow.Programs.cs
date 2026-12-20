using System.Windows;
using System.Windows.Controls;
using SmartUpdate.Engine.Applications;
using SmartUpdate.Engine.Inventory;

namespace SmartUpdate.Gui;

public partial class MainWindow
{
    private sealed record ProgramLine(string Name, string Detail, string Publisher, ApplicationCandidate? Offer);
    private bool _offersInvalidated;

    private void FilterPrograms(object sender, RoutedEventArgs e) => ShowPrograms();

    private void ShowPrograms()
    {
        var previous = AppList.SelectedItem as ProgramLine;
        var query = AppQuery.Text.Trim();
        var installed = _scan?.Inventory.NormalizedInventory.Applications ?? [];
        var offers = _scan is { LocalOnly: false } && !_offersInvalidated
            ? _scan.ApplicationDiscovery.Candidates.Where(c => c.Source == "WinGet").ToArray() : [];
        var complete = _scan?.ApplicationDiscovery.Status is ApplicationSourceStatus.Found or ApplicationSourceStatus.NotFound;
        var summary = _offersInvalidated ? T("CareRescan") : _scan?.LocalOnly == true ? T("LocalHint") :
            !complete ? T("AppUnavailable") : $"{T("AvailableApps")}   {offers.Length}";
        AppsSummary.Text = _work == Work.Devices ? T("Working") : _scan is null ? T("Before") :
            $"{T("AppsHint")}   {installed.Count}   ·   {summary}";
        AppsTab.Content = T("Apps") + (offers.Length > 0 ? $"  ·  {offers.Length}" : "");
        AppScan.IsEnabled = _work is Work.Devices or Work.Idle;
        AppScan.Content = T(_work == Work.Devices ? "Stop" : "Start");
        var rows = new List<ProgramLine>();
        var represented = new HashSet<NormalizedApplication>();
        foreach (var offer in offers.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            // Name matching is for display only. Actions always use the live WinGet ID.
            var matches = installed.Where(a => a.Version == offer.ReportedInstalledVersion &&
                (string.IsNullOrWhiteSpace(a.PackageManagerIdentity)
                    ? string.Equals(a.ProductName, offer.Name, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(a.PackageManagerIdentity, offer.PackageManagerId, StringComparison.OrdinalIgnoreCase)))
                .Take(2).ToArray();
            var app = matches.Length == 1 ? matches[0] : null;
            if (app != null) represented.Add(app);
            var publisher = string.IsNullOrWhiteSpace(app?.Publisher) ? "" : $"   ·   {app.Publisher}";
            rows.Add(new(offer.Name, $"{offer.ReportedInstalledVersion ?? "?"}  →  {offer.Version}",
                $"WinGet   ·   {offer.CandidateId}{publisher}", offer));
        }
        if (OnlyUpdates.IsChecked != true)
            rows.AddRange(installed.Where(a => !represented.Contains(a))
                .OrderBy(a => a.ProductName, StringComparer.CurrentCultureIgnoreCase)
                .Select(a => new ProgramLine(a.ProductName, a.Version ?? "—", a.Publisher ?? "—", null)));
        var filtered = rows.Where(r => Contains(r.Name, query) || Contains(r.Publisher, query) ||
            Contains(r.Detail, query)).ToArray();
        AppList.ItemsSource = filtered;
        AppList.SelectedItem = filtered.FirstOrDefault(r => r == previous) ?? filtered.FirstOrDefault();
        UpdateProgramButtons();
    }

    private void ProgramSelected(object sender, SelectionChangedEventArgs e) => UpdateProgramButtons();

    private void UpdateProgramButtons()
    {
        var offer = (AppList.SelectedItem as ProgramLine)?.Offer;
        var eligible = WinGetUpgrade.IsEligible(offer);
        UpgradeButton.IsEnabled = _work == Work.Idle && eligible && !_offersInvalidated;
        AppActionHint.Text = offer == null ? T("SelectApp") : !eligible ? T("ReviewOnly") :
            $"{offer.CandidateId}   ·   {offer.ReportedInstalledVersion} → {offer.Version}";
    }

    private async void UpgradeSelected(object sender, RoutedEventArgs e)
    {
        if (_work != Work.Idle || _offersInvalidated || AppList.SelectedItem is not ProgramLine { Offer: { } app } ||
            !WinGetUpgrade.IsEligible(app) || !ConfirmCare($"{app.Name}\n{app.CandidateId}   ·   " +
                $"{app.ReportedInstalledVersion} → {app.Version}\n\n{T("ConfirmApp")}")) return;
        await RunAsync(Work.Care, async token =>
        {
            _offersInvalidated = true;
            var result = await new WinGetUpgrade().RunAsync(app, true, CareProgress(token), token);
            ReportCare(result.Message, result.Outcome != UpgradeOutcome.Verified);
            token.ThrowIfCancellationRequested();
            if (result.Outcome != UpgradeOutcome.Blocked)
                await RecheckAsync(token, localOnly: false);
        });
    }
}
