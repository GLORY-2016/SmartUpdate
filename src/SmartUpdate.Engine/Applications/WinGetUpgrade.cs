namespace SmartUpdate.Engine.Applications;

public enum UpgradeOutcome { Blocked, Failed, Verified, Unverified }
public sealed record UpgradeResult(UpgradeOutcome Outcome, string Message);

/// <summary>WinGet owns artifact selection, validation and the install process. Never accepts a file path.</summary>
public sealed class WinGetUpgrade(Func<string[], CancellationToken, Task<string>>? run = null)
{
    private readonly Func<string[], CancellationToken, Task<string>> _run = run ?? WinGetPackageActions.RunAsync;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static bool IsEligible(ApplicationCandidate? app) =>
        app is { Source: "WinGet", PackageManagerId: { } id, ReportedInstalledVersion: { } previous }
        && app.CandidateId == id && WinGetPackageActions.ValidId(id)
        && WinGetPackageActions.ValidVersion(app.Version) && WinGetPackageActions.ValidVersion(previous)
        && ApplicationVersionComparer.Compare(previous, app.Version) == ApplicationVersionRelationship.Newer
        && !string.IsNullOrWhiteSpace(app.Name) && !app.Name.Any(char.IsControl) && !app.Name.Contains('…');

    public async Task<UpgradeResult> RunAsync(ApplicationCandidate app, bool confirmed,
        IProgress<string>? progress, CancellationToken token)
    {
        if (!confirmed || !IsEligible(app))
            return new(UpgradeOutcome.Blocked, "An exact WinGet ID, newer numeric version and confirmation are required.");
        if (!await Gate.WaitAsync(0, token).ConfigureAwait(false))
            return new(UpgradeOutcome.Blocked, "Another application update is in progress.");
        var id = app.CandidateId;
        var started = false;
        try
        {
            progress?.Report("Checking installed version");
            var before = await InspectAsync(id, true, token).ConfigureAwait(false);
            if (before == null || before.Name != app.Name || before.Version != app.Version ||
                before.ReportedInstalledVersion != app.ReportedInstalledVersion)
                return new(UpgradeOutcome.Blocked, "Package identity or version changed. Scan again before updating.");
            token.ThrowIfCancellationRequested();
            started = true;
            progress?.Report("Updating through WinGet");
            // Do not kill an active installer or skip verification on a late stop request.
            await _run(["upgrade", "--id", id, "--exact", "--version", app.Version],
                CancellationToken.None).ConfigureAwait(false);
            progress?.Report("Verifying installed version");
            try
            {
                var after = await InspectAsync(id, false, CancellationToken.None).ConfigureAwait(false);
                if (after != null && after.Version == app.Version)
                    return new(UpgradeOutcome.Verified, $"{id} · verified {app.ReportedInstalledVersion} → {app.Version}.");
                return new(UpgradeOutcome.Unverified,
                    $"WinGet finished. Expected {app.Version}, found {after?.Version ?? "no unique match"}. Scan again.");
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException)
            {
                return new(UpgradeOutcome.Unverified, $"WinGet finished but verification was unavailable for {id}. Scan again.");
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            return new(started ? UpgradeOutcome.Failed : UpgradeOutcome.Blocked, ex.Message);
        }
        finally { Gate.Release(); }
    }

    private async Task<ApplicationCandidate?> InspectAsync(string id, bool preview, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            var output = await _run(["list", "--id", id, "--exact"], limit.Token).ConfigureAwait(false);
            var installed = WinGetOutputParser.Parse(output, installedOnly: true);
            if (installed.Count != 1 || installed[0].PackageManagerId != id) return null;
            if (!preview) return installed[0];
            var offers = WinGetOutputParser.Parse(output);
            return offers.Count == 1 && offers[0].PackageManagerId == id &&
                offers[0].ReportedInstalledVersion == installed[0].Version ? offers[0] : null;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException("WinGet version lookup timed out."); }
    }
}
