using System.Text.RegularExpressions;

namespace SmartUpdate.Engine.Applications;

// Operations are bound to the built-in source and to a single, unambiguous package.
public static class WinGetPackageActions
{
    public static bool ValidId(string? id) => id is { Length: > 2 and <= 128 } &&
        Regex.IsMatch(id, @"\A[A-Za-z0-9][A-Za-z0-9_+-]*(?:\.[A-Za-z0-9_+-]+)+\z");

    public static bool ValidVersion(string? version) => version is { Length: > 0 and <= 80 } &&
        Regex.IsMatch(version, @"\A[0-9][A-Za-z0-9_.+-]*\z");

    public static async Task<string> DownloadAsync(string id, string version, bool confirmed,
        CancellationToken token)
    {
        if (!confirmed || !ValidId(id) || !ValidVersion(version))
            throw new InvalidOperationException("Confirm a specific WinGet package and version first.");
        token.ThrowIfCancellationRequested();
        var folder = Path.Combine(DownloadFolder, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        await RunAsync(["download", "--id", id, "--exact", "--version", version,
            "--download-directory", folder, "--skip-dependencies"], token).ConfigureAwait(false);
        var files = Directory.EnumerateFiles(folder, "*", new EnumerationOptions {
            RecurseSubdirectories = true, MaxRecursionDepth = 4, AttributesToSkip = FileAttributes.ReparsePoint });
        if (!files.Any(path => (Path.GetExtension(path).ToLowerInvariant() is
            ".msi" or ".exe" or ".msix" or ".msixbundle" or ".appx" or ".appxbundle" or ".zip") &&
            new FileInfo(path).Length > 0))
            throw new IOException("WinGet did not save a package.");
        return folder;
    }

    public static string DownloadFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SmartUpdate", "downloads");

    public static async Task<string> ResolveInstalledIdAsync(string name, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(name) || name.TrimStart().StartsWith('-') ||
            name.Length > 200 || name.Any(char.IsControl))
            throw new InvalidOperationException("Invalid application name.");
        var output = await RunAsync(["list", "--name", name, "--exact"], token).ConfigureAwait(false);
        var ids = WinGetOutputParser.Parse(output, installedOnly: true)
            .Where(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && ValidId(c.PackageManagerId))
            .Select(c => c.PackageManagerId!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return ids.Length == 1 ? ids[0] : throw new InvalidOperationException(
            "No unique installed package. Use the publisher's original installer.");
    }

    public static async Task RepairAsync(string id, bool confirmed, CancellationToken token)
    {
        if (!confirmed || !ValidId(id))
            throw new InvalidOperationException("A confirmed WinGet package ID is required.");
        var current = await RunAsync(["list", "--id", id, "--exact"], token).ConfigureAwait(false);
        var matches = WinGetOutputParser.Parse(current, installedOnly: true);
        if (matches.Count != 1 || matches[0].PackageManagerId != id)
            throw new InvalidOperationException("Repair stopped. Could not confirm a unique installed package.");
        token.ThrowIfCancellationRequested();
        // Do not terminate a running installer. The UI waits for the current repair to finish.
        await RunAsync(["repair", "--id", id, "--exact"], CancellationToken.None).ConfigureAwait(false);
    }

    internal static async Task<string> RunAsync(string[] args, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var executable = WinGetCliProvider.WindowsAlias;
        if (!File.Exists(executable))
            throw new IOException("Install or update Microsoft App Installer to enable WinGet.");
        var result = await WinGetCliProvider.RunAsync(executable,
            [.. args, "--source", "winget", "--disable-interactivity"], token).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new IOException($"WinGet {args[0]} failed (0x{result.ExitCode:X8}). " +
                "Check App Installer, connectivity, agreements and package support.");
        return result.Output;
    }
}
