using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace SmartUpdate.Engine.Installation;

public sealed record WindowsUpdateOffer(
    string UpdateId, int Revision, string Title, string? Kb, long DownloadBytes);

public static class WindowsUpdateOutcome
{
    // WUA 3 means "succeeded with errors". It is not a complete installation.
    public static bool Succeeded(int operationCode, int itemCode, int operationHResult, int itemHResult) =>
        operationCode == 2 && itemCode == 2 && operationHResult >= 0 && itemHResult >= 0;
}

public sealed record WindowsUpdateScan(
    bool Available, IReadOnlyList<WindowsUpdateOffer> Offers, string? Error)
{
    // This flag describes the machine, not a promise about an individual offer.
    public bool? RebootRequired { get; init; }

    public static WindowsUpdateScan Unavailable(string error) =>
        new(false, Array.Empty<WindowsUpdateOffer>(), error);

    public static WindowsUpdateScan FromSearch(int resultCode, IEnumerable<WindowsUpdateOffer> offers)
    {
        // An incomplete search must never turn into an "up to date" verdict.
        if (resultCode != 2)
            return Unavailable($"Windows Update search did not complete (result {resultCode}).");
        var unique = new Dictionary<(Guid, int), WindowsUpdateOffer>();
        foreach (var offer in offers)
        {
            if (!Guid.TryParseExact(offer.UpdateId, "D", out var id) || id == Guid.Empty ||
                offer.Revision < 0 || string.IsNullOrWhiteSpace(offer.Title) || offer.DownloadBytes < 0)
                return Unavailable("Windows Update returned incomplete update information. Try again.");
            unique.TryAdd((id, offer.Revision), offer);
        }
        return new(true, unique.Values.OrderBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToArray(), null);
    }
}

/// <summary>
/// Scans through an isolated read-only process. The Settings handoff never sends a
/// package, command, URL or update ID supplied by an inventory or network provider.
/// Windows owns final selection, licensing, installation, elevation and restart.
/// </summary>
public static class WindowsUpdateCenter
{
    public static async Task<WindowsUpdateScan> ScanAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            return WindowsUpdateScan.Unavailable("Windows Update is only available on Windows.");
        var worker = Path.Combine(AppContext.BaseDirectory, "SmartUpdate.WuaWorker.exe");
        if (!File.Exists(worker))
            return WindowsUpdateScan.Unavailable("The Windows Update worker is missing. Extract the entire application folder.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo(worker)
                {
                    ArgumentList = { "software-scan" },
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            if (!process.Start())
                return WindowsUpdateScan.Unavailable("The Windows Update worker could not start.");
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                try { if (!process.HasExited) process.Kill(); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
                cancellationToken.ThrowIfCancellationRequested();
                return WindowsUpdateScan.Unavailable("Windows Update timed out. Check the connection and try again.");
            }
            await Task.WhenAll(output, errors).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                return WindowsUpdateScan.Unavailable($"Windows Update worker stopped (exit code {process.ExitCode}).");
            var result = JsonSerializer.Deserialize<WindowsUpdateScan>(await output.ConfigureAwait(false));
            if (result?.Offers is null)
                return WindowsUpdateScan.Unavailable("The Windows Update response was empty.");
            return result.Available
                ? WindowsUpdateScan.FromSearch(2, result.Offers) with { RebootRequired = result.RebootRequired }
                : WindowsUpdateScan.Unavailable(result.Error ?? "Windows Update is unavailable.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or JsonException
            or UnauthorizedAccessException or Win32Exception)
        {
            return WindowsUpdateScan.Unavailable($"Windows Update is unavailable. {ex.Message}");
        }
    }

    public static bool OpenSettings(bool drivers = false)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (drivers && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) &&
            Launch("ms-settings:windowsupdate-optionalupdates")) return true;
        return Launch("ms-settings:windowsupdate");
    }

    private static bool Launch(string uri)
    {
        try
        {
            // Shell activation can legitimately return null for an existing Settings process.
            using var process = Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException
            or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }
}
