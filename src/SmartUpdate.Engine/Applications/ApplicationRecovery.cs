using SmartUpdate.Engine.Health;

namespace SmartUpdate.Engine.Applications;

public sealed record RecoveryTarget(string Id, string Name, string Version, string Path);
public enum RecoveryOutcome { AlreadyPresent, Restored, Downloaded, Unknown }
public sealed record RecoveryResult(RecoveryOutcome Outcome, string? Folder = null);

/// <summary>One confirmed package. Never execute an installer downloaded as a fallback.</summary>
public sealed class ApplicationRecovery(
    Func<string[], CancellationToken, Task<string>>? run = null,
    Func<string, string, bool, CancellationToken, Task<string>>? download = null,
    Func<string, PathState>? probe = null)
{
    private readonly Func<string[], CancellationToken, Task<string>> _run = run ?? WinGetPackageActions.RunAsync;
    private readonly Func<string, string, bool, CancellationToken, Task<string>> _download =
        download ?? WinGetPackageActions.DownloadAsync;
    private readonly Func<string, PathState> _probe = probe ?? DeviceHealth.Probe;

    public async Task<RecoveryTarget> PrepareAsync(HealthFinding issue, CancellationToken token)
    {
        if (issue.Kind is not (FindingKind.ApplicationFile or FindingKind.ApplicationFolder) ||
            string.IsNullOrWhiteSpace(issue.LocalPath) || !WinGetPackageActions.ValidVersion(issue.InstalledVersion) ||
            string.IsNullOrWhiteSpace(issue.Item) || issue.Item.TrimStart().StartsWith('-') ||
            issue.Item.Length > 200 || issue.Item.Any(char.IsControl) || issue.Item.Contains('…'))
            throw new InvalidOperationException("Cannot identify a specific installed version. Use the publisher's installer.");

        var byId = WinGetPackageActions.ValidId(issue.PackageId);
        var row = await FindAsync(byId ? "--id" : "--name", byId ? issue.PackageId! : issue.Item, token)
            .ConfigureAwait(false);
        if (!row.Name.Equals(issue.Item, StringComparison.OrdinalIgnoreCase) ||
            row.Version != issue.InstalledVersion || (byId && row.PackageManagerId != issue.PackageId))
            throw new InvalidOperationException("WinGet did not confirm the installed name, ID and version.");
        return new(row.PackageManagerId!, row.Name, row.Version, issue.LocalPath);
    }

    public async Task<RecoveryResult> RunAsync(RecoveryTarget target, bool confirmed,
        IProgress<string>? progress, CancellationToken token)
    {
        if (!confirmed || !WinGetPackageActions.ValidId(target.Id) ||
            !WinGetPackageActions.ValidVersion(target.Version))
            throw new InvalidOperationException("Select and confirm one installed package.");
        await RevalidateAsync(target, token).ConfigureAwait(false);
        var state = _probe(target.Path);
        if (state != PathState.Missing)
            return new(state == PathState.Present ? RecoveryOutcome.AlreadyPresent : RecoveryOutcome.Unknown);

        token.ThrowIfCancellationRequested();
        progress?.Report($"WinGet repair · {target.Id} · {target.Version}");
        var completed = false;
        try
        {
            // Let a running installer finish even if later steps have been cancelled.
            await _run(["repair", "--id", target.Id, "--exact"], CancellationToken.None).ConfigureAwait(false);
            completed = true;
        }
        catch (IOException ex) { progress?.Report(ex.Message); }

        token.ThrowIfCancellationRequested();
        var after = _probe(target.Path);
        if (after == PathState.Present && completed) return new(RecoveryOutcome.Restored);
        if (after != PathState.Missing) return new(RecoveryOutcome.Unknown);
        await RevalidateAsync(target, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        progress?.Report($"WinGet download · {target.Id} · {target.Version}");
        var folder = await _download(target.Id, target.Version, true, token).ConfigureAwait(false);
        return new(RecoveryOutcome.Downloaded, folder);
    }

    private async Task RevalidateAsync(RecoveryTarget target, CancellationToken token)
    {
        var current = await FindAsync("--id", target.Id, token).ConfigureAwait(false);
        if (current.PackageManagerId != target.Id || current.Name != target.Name || current.Version != target.Version)
            throw new InvalidOperationException("Application changed. Scan again before proceeding.");
    }

    private async Task<ApplicationCandidate> FindAsync(string option, string value, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        string list;
        try { list = await _run(["list", option, value, "--exact"], timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException("WinGet could not verify the installed package in time."); }
        var rows = WinGetOutputParser.Parse(list, installedOnly: true);
        if (rows.Count != 1 || !WinGetPackageActions.ValidId(rows[0].PackageManagerId))
            throw new InvalidOperationException("No unique installed package. Use the publisher's original installer.");
        return rows[0];
    }
}
