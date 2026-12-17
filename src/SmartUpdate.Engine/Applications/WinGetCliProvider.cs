using System.Diagnostics;
using System.Text.Json;

namespace SmartUpdate.Engine.Applications;

public sealed class WinGetCliProvider : IWinGetProvider
{
    private readonly string _executable;
    private readonly TimeSpan _timeout;

    public WinGetCliProvider(string? executable = null, TimeSpan? timeout = null)
    {
        _executable = executable ?? "winget";
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
    }

    public bool IsAvailable => ResolveExecutable(_executable) is not null;

    public async Task<IReadOnlyList<ApplicationCandidate>> SearchAsync(
        ApplicationDiscoveryRequest request, CancellationToken cancellationToken = default)
    {
        var executable = ResolveExecutable(_executable);
        if (executable is null)
            throw new IOException("WinGet executable was not found.");

        using var timeout = new CancellationTokenSource(_timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, timeout.Token);
        var arguments = new List<string> { "search" };
        var query = request.Query ?? request.InstalledApplication?.PackageManagerId ??
            request.InstalledApplication?.Name;
        if (!string.IsNullOrWhiteSpace(query))
            arguments.Add(query);
        // A read-only scan must not accept third-party terms on the user's behalf.
        arguments.Add("--disable-interactivity");
        try
        {
            // Newer WinGet builds support machine-readable output. Older builds
            // reject the switch, so retry with the stable table format.
            var machineArguments = arguments.Append("--output").Append("json").ToArray();
            var machine = await RunAsync(executable, machineArguments, linked.Token).ConfigureAwait(false);
            if (machine.ExitCode == 0)
                return WinGetOutputParser.Parse(machine.Output);
            var table = await RunAsync(executable, arguments, linked.Token).ConfigureAwait(false);
            if (table.ExitCode != 0)
                throw new IOException($"WinGet search failed with exit code {table.ExitCode}.");
            return WinGetOutputParser.Parse(table.Output);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("WinGet search timed out.");
        }
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(
        string executable, IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo
        {
            FileName = executable, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new IOException("WinGet could not be started.");
        try
        {
            var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            _ = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return (process.ExitCode, await outputTask.ConfigureAwait(false));
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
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
    public static IReadOnlyList<ApplicationCandidate> Parse(string output)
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
                return rows.Select(ParseJson).Where(candidate => candidate is not null)
                    .Cast<ApplicationCandidate>().ToArray();
            }
            catch (JsonException) { }
        }

        var lines = output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd()).ToArray();
        var separator = Array.FindIndex(lines, line => line.Count(c => c == '-') >= 3);
        if (separator < 1) return Array.Empty<ApplicationCandidate>();
        var headers = SplitColumns(lines[separator - 1]);
        var tableResults = new List<ApplicationCandidate>();
        foreach (var line in lines.Skip(separator + 1))
        {
            var columns = SplitColumns(line);
            if (columns.Count < 3) continue;
            var name = GetColumn(columns, headers, "Name", 0);
            var id = GetColumn(columns, headers, "Id", 1);
            var version = GetColumn(columns, headers, "Version", 2);
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(id) ||
                string.IsNullOrWhiteSpace(version) || id.Contains("No package", StringComparison.OrdinalIgnoreCase))
                continue;
            tableResults.Add(new ApplicationCandidate(id, name, null, version,
                ApplicationInstallerType.Unknown, "unknown", id, null, "WinGet", null,
                Warnings: new[] { "WinGet metadata does not provide a trusted installer hash." }));
        }
        return tableResults;
    }

    private static ApplicationCandidate? ParseJson(JsonElement row)
    {
        string? Value(string name) => row.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var id = Value("Id") ?? Value("id") ?? Value("PackageIdentifier") ?? Value("PackageId");
        var name = Value("Name") ?? Value("name") ?? Value("PackageName");
        var version = Value("Version") ?? Value("version") ?? Value("LatestVersion");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) ||
            string.IsNullOrWhiteSpace(version)) return null;
        return new ApplicationCandidate(id, name, Value("Publisher") ?? Value("publisher"),
            version, ApplicationIdentityNormalizer.ParseInstallerType(Value("InstallerType")),
            Value("Architecture") ?? "unknown", id, null, "WinGet", null);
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

    private static List<string> SplitColumns(string line) =>
        line.Split(new[] { "  " }, StringSplitOptions.RemoveEmptyEntries)
            .Select(value => value.Trim()).ToList();

    private static string GetColumn(IReadOnlyList<string> columns, IReadOnlyList<string> headers,
        string header, int fallback)
    {
        var index = headers.Select((value, index) => (value, index))
            .FirstOrDefault(pair => pair.value.Equals(header, StringComparison.OrdinalIgnoreCase)).index;
        return columns.ElementAtOrDefault(index >= 0 && index < columns.Count ? index : fallback) ?? "";
    }
}

public static class ApplicationProviderFactory
{
    public static IReadOnlyList<IApplicationDiscoverySource> CreateDiscoverySources() =>
        new IApplicationDiscoverySource[] { new WinGetApplicationDiscoverySource(new WinGetCliProvider()) };
}
