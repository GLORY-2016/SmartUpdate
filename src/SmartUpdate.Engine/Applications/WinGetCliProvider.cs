using System.Diagnostics;
using System.Text.Json;

namespace SmartUpdate.Engine.Applications;

public sealed class WinGetCliProvider : IWinGetProvider
{
    private readonly string? _executable;
    private readonly TimeSpan _timeout;

    public WinGetCliProvider(string? executable = null, TimeSpan? timeout = null)
    {
        _executable = executable;
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
    }

    public bool IsAvailable => ResolveExecutable(_executable ?? WindowsAlias) is not null;

    internal static string WindowsAlias
    {
        get
        {
            var alias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WindowsApps", "winget.exe");
            if (File.Exists(alias)) return alias;
            // Ask Windows for this user's signed App Installer package. Do not
            // search the working directory or arbitrary PATH entries for a fallback.
            try
            {
                const string family = "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe";
                var manager = new Windows.Management.Deployment.PackageManager();
                foreach (var package in manager.FindPackagesForUser(string.Empty, family))
                {
                    if (package.Id.FamilyName != family || !package.Status.VerifyIsOK() ||
                        package.SignatureKind is not (Windows.ApplicationModel.PackageSignatureKind.Store
                            or Windows.ApplicationModel.PackageSignatureKind.System)) continue;
                    var file = Path.Combine(package.InstalledLocation.Path, "winget.exe");
                    if (Path.IsPathFullyQualified(file) && File.Exists(file)) return file;
                }
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or
                UnauthorizedAccessException or InvalidOperationException or NotSupportedException or
                IOException or ArgumentException or TypeLoadException) { }
            return alias;
        }
    }

    public async Task<IReadOnlyList<ApplicationCandidate>> SearchAsync(
        ApplicationDiscoveryRequest request, CancellationToken cancellationToken = default)
    {
        var executable = ResolveExecutable(_executable ?? WindowsAlias);
        if (executable is null)
            throw new IOException("WinGet executable was not found.");

        using var timeout = new CancellationTokenSource(_timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, timeout.Token);
        // Keep discovery incapable of executing an installer, even with a specific query.
        var arguments = new List<string> { "list", "--upgrade-available" };
        var query = request.Query ?? request.InstalledApplication?.PackageManagerId ??
            request.InstalledApplication?.Name;
        IReadOnlyList<ApplicationCandidate> Filter(string output) =>
            WinGetOutputParser.ParsePreview(output).Where(c => string.IsNullOrWhiteSpace(query) ||
                c.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                c.CandidateId.Equals(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        arguments.AddRange(["--source", "winget"]);
        arguments.Add("--disable-interactivity");
        try
        {
            var table = await RunAsync(executable, arguments, linked.Token).ConfigureAwait(false);
            if (table.ExitCode == 0)
            {
                try { return Filter(table.Output); }
                catch (IOException) { /* Try the plain installed-package table below. */ }
            }
            // Older clients lack --upgrade-available. Reuse the same overall time budget.
            var full = await RunAsync(executable, ["list", "--source", "winget", "--disable-interactivity"],
                linked.Token).ConfigureAwait(false);
            if (full.ExitCode != 0)
                throw new IOException($"WinGet list failed (0x{full.ExitCode:X8}). Check App Installer, network and source agreements.");
            return Filter(full.Output);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("WinGet search timed out.");
        }
    }

    internal static async Task<(int ExitCode, string Output)> RunAsync(
        string executable, IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo
        {
            FileName = executable, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) throw new IOException("WinGet could not be started.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new IOException($"WinGet could not be started (Windows error {ex.NativeErrorCode}).", ex);
        }
        try
        {
            var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await errorTask.ConfigureAwait(false);
            return (process.ExitCode, await outputTask.ConfigureAwait(false));
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            throw;
        }
    }

    private static string? ResolveExecutable(string executable)
    {
        if (Path.IsPathRooted(executable))
            return File.Exists(executable) ? executable : null;
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
            return null;
        foreach (var directory in path.Split(Path.PathSeparator))
        {
            var candidate = Path.Combine(directory, executable);
            if (File.Exists(candidate)) return candidate;
            if (!Path.HasExtension(candidate))
            {
                candidate += ".exe";
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }
}

public static class WinGetOutputParser
{
    public static IReadOnlyList<ApplicationCandidate> ParsePreview(string output)
    {
        var rows = Parse(output);
        if (rows.Count == 0)
        {
            var trimmed = output.Trim();
            if (trimmed is "[]" or "No available upgrade found." or "No applicable upgrade found." or
                "No installed package found matching input criteria." or "Aucune mise à niveau disponible.")
                return [];
            throw new IOException("WinGet did not return a recognizable upgrade list. Check its output or update App Installer.");
        }
        if (rows.All(c => c.ReportedInstalledVersion is null))
            throw new IOException("WinGet returned no available-version column.");
        return rows.Where(c => c.ReportedInstalledVersion != null && c.Version != c.ReportedInstalledVersion)
            .GroupBy(c => c.CandidateId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Count() == 1 ? g.First() : g.First() with
            {
                ReportedInstalledVersion = null,
                Warnings = ["Multiple installed versions. Review only."]
            }).ToArray();
    }

    public static IReadOnlyList<ApplicationCandidate> Parse(string output, bool installedOnly = false)
    {
        if (string.IsNullOrWhiteSpace(output)) return Array.Empty<ApplicationCandidate>();
        var trimmed = output.Trim();
        if (trimmed.StartsWith("[", StringComparison.Ordinal) ||
            trimmed.StartsWith("{", StringComparison.Ordinal))
        {
            try
            {
                using var document = JsonDocument.Parse(trimmed);
                var rows = document.RootElement.ValueKind == JsonValueKind.Array
                    ? document.RootElement.EnumerateArray()
                    : TryGetArray(document.RootElement, "Data", out var data)
                        ? data.EnumerateArray()
                        : TryGetArray(document.RootElement, "Results", out var jsonResults)
                            ? jsonResults.EnumerateArray()
                            : Enumerable.Empty<JsonElement>();
                return rows.Select(row => ParseJson(row, installedOnly)).Where(candidate => candidate is not null)
                    .Cast<ApplicationCandidate>().ToArray();
            }
            catch (JsonException) { }
        }

        output = System.Text.RegularExpressions.Regex.Replace(output, @"\x1B\[[0-9;?]*[A-Za-z]", "");
        var lines = output.Split(new[] { "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd()).ToArray();
        var separator = Array.FindIndex(lines, line => line.Length >= 3 && line.All(c => c == '-'));
        if (separator < 1) return Array.Empty<ApplicationCandidate>();
        var headerLine = lines[separator - 1];
        var headerMatches = System.Text.RegularExpressions.Regex.Matches(headerLine, @"\S+");
        if (headerMatches.Count < 3) return Array.Empty<ApplicationCandidate>();
        var headers = headerMatches.Select(match => match.Value).ToArray();
        var starts = headerMatches.Select(match => match.Index).ToArray();
        var tableResults = new List<ApplicationCandidate>();
        foreach (var line in lines.Skip(separator + 1))
        {
            var columns = starts.Select((start, index) =>
            {
                var end = index + 1 < starts.Length ? starts[index + 1] : line.Length;
                return start >= line.Length ? string.Empty : line[start..Math.Min(end, line.Length)].Trim();
            }).ToArray();
            if (columns.Length < 3) continue;
            var name = GetColumn(columns, headers, "Name", 0);
            var id = GetColumn(columns, headers, "Id", 1);
            var hasUpgrade = headers.Length >= 5 || headers.Length == 4 &&
                !headers[3].Equals("Source", StringComparison.OrdinalIgnoreCase);
            var version = installedOnly || !hasUpgrade ? columns[2] : columns[3];
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(id) ||
                string.IsNullOrWhiteSpace(version) || !WinGetPackageActions.ValidId(id) ||
                version.Contains(' ') || version.Contains('…') || (installedOnly && name.Contains('…')))
                continue;
            tableResults.Add(new ApplicationCandidate(id, name, null, version,
                ApplicationInstallerType.Unknown, "unknown", id, null, "WinGet", null,
                Warnings: new[] { "WinGet metadata does not provide a trusted installer hash." })
                { ReportedInstalledVersion = installedOnly || hasUpgrade ? columns[2] : null });
        }
        return tableResults;
    }

    private static ApplicationCandidate? ParseJson(JsonElement row, bool installedOnly)
    {
        if (row.ValueKind != JsonValueKind.Object) return null;
        string? Value(string name) => row.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var id = Value("Id") ?? Value("id") ?? Value("PackageIdentifier") ?? Value("PackageId");
        var name = Value("Name") ?? Value("name") ?? Value("PackageName");
        var available = Value("AvailableVersion") ?? Value("Available") ?? Value("LatestVersion");
        var installed = Value("InstalledVersion") ?? Value("Version") ?? Value("version");
        var version = installedOnly ? installed : available ?? installed;
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) ||
            string.IsNullOrWhiteSpace(version)) return null;
        return new ApplicationCandidate(id, name, Value("Publisher") ?? Value("publisher"),
            version, ApplicationIdentityNormalizer.ParseInstallerType(Value("InstallerType")),
            Value("Architecture") ?? "unknown", id, null, "WinGet", null)
            { ReportedInstalledVersion = installedOnly || available != null ? installed : null };
    }

    private static bool TryGetArray(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Array)
            return true;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.Array)
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string GetColumn(IReadOnlyList<string> columns, IReadOnlyList<string> headers,
        string header, int fallback)
    {
        var index = Array.FindIndex(headers.ToArray(), value =>
            value.Equals(header, StringComparison.OrdinalIgnoreCase));
        if (index < 0) index = fallback;
        return index >= 0 && index < columns.Count ? columns[index] : "";
    }
}

public static class ApplicationProviderFactory
{
    public static IReadOnlyList<IApplicationDiscoverySource> CreateDiscoverySources() =>
        new IApplicationDiscoverySource[] { new WinGetApplicationDiscoverySource(new WinGetCliProvider()) };
}
