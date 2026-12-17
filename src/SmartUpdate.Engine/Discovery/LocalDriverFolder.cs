using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SmartUpdate.Engine.Discovery;

/// <summary>An INF hardware-ID observation only. This is never an installation authorization.</summary>
public sealed record LocalDriverMatch(string DeviceInstanceId, string InfPath, string? Version, string HardwareId)
{
    public string? Provider { get; init; }
}

public sealed record LocalFolderResult(
    IReadOnlyList<LocalDriverMatch> Matches, int FilesChecked, int Skipped, bool Limited);

/// <summary>
/// Searches extracted local driver folders without invoking SetupAPI, reading installation payloads
/// or executing directives. A result says nothing about signatures, package completeness or safety.
/// </summary>
public static class LocalDriverFolder
{
    private const int MaxDepth = 16, MaxEntries = 40_000, MaxFiles = 2_000, MaxMatches = 512;
    private const int MaxFileBytes = 2 * 1024 * 1024, MaxTotalBytes = 64 * 1024 * 1024;
    // Also avoid cloud placeholders that would fetch data on open or access.
    private const FileAttributes Excluded = FileAttributes.ReparsePoint | FileAttributes.Offline |
        FileAttributes.Device | (FileAttributes)0x40000 | (FileAttributes)0x400000;
    private static readonly StringComparer IgnoreCase = StringComparer.OrdinalIgnoreCase;

    public static Task<LocalFolderResult> SearchAsync(string folder, IReadOnlyList<DriverFinding> findings,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => Search(folder, findings, cancellationToken), cancellationToken);

    private static LocalFolderResult Search(string folder, IReadOnlyList<DriverFinding> findings, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        var root = new DirectoryInfo(Path.GetFullPath(folder));
        if (root.FullName.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(root.Root.FullName).DriveType is not
                (DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram))
            throw new ArgumentException("Choose a local folder or an attached drive.", nameof(folder));
        if (!SafeDirectory(root))
            throw new IOException("Choose an existing local folder without links or cloud placeholders.");

        var ids = findings.Where(f => !string.IsNullOrWhiteSpace(f.Device.DeviceInstanceId))
            .SelectMany(f => f.Device.HardwareIds.Select(id => (Id: id.Raw, f.Device.DeviceInstanceId)))
            .Where(item => item.Id.Length is > 0 and <= 200 && item.Id.Contains('\\'))
            .ToLookup(item => item.Id, item => item.DeviceInstanceId, IgnoreCase);
        var matches = new List<LocalDriverMatch>();
        if (ids.Count == 0) return new(matches, 0, 0, false);
        var folders = new Queue<(DirectoryInfo Directory, int Depth)>();
        folders.Enqueue((root, 0));
        int files = 0, skipped = 0, attempts = 0, entries = 0, bytes = 0;
        bool limited = false;
        while (folders.TryDequeue(out var next))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (!SafeDirectory(next.Directory)) { skipped++; continue; }
                foreach (var entry in next.Directory.EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if (++entries > MaxEntries) return new(matches, files, skipped, true);
                    if ((entry.Attributes & Excluded) != 0) { skipped++; continue; }
                    if (entry is DirectoryInfo directory)
                    {
                        if (next.Depth < MaxDepth) folders.Enqueue((directory, next.Depth + 1));
                        else { skipped++; limited = true; }
                        continue;
                    }
                    if (entry is not FileInfo file || !IgnoreCase.Equals(file.Extension, ".inf")) continue;
                    if (++attempts > MaxFiles) return new(matches, files, skipped, true);
                    try
                    {
                        file.Refresh();
                        if (!file.Exists || (file.Attributes & Excluded) != 0) { skipped++; continue; }
                        if (file.Length > MaxFileBytes) { skipped++; limited = true; continue; }
                        if (!SafeDirectory(next.Directory)) { skipped++; break; }
                        using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                            FileShare.Read, 4096, FileOptions.SequentialScan);
                        // If a parent or file was swapped for a link since enumeration, do not read its target.
                        if (!SamePath(stream.SafeFileHandle, file.FullName)) { skipped++; continue; }
                        var length = stream.Length;
                        if (length > MaxFileBytes) { skipped++; limited = true; continue; }
                        if (length > MaxTotalBytes - bytes) return new(matches, files, skipped, true);
                        var data = new byte[(int)length];
                        bytes += data.Length;
                        stream.ReadExactly(data);
                        var inf = Parse(data, token);
                        if (inf is null) { skipped++; continue; }
                        files++;
                        var seen = new HashSet<string>(IgnoreCase);
                        foreach (var id in inf.HardwareIds)
                        foreach (var device in ids[id])
                        {
                            if (!seen.Add(device)) continue;
                            if (matches.Count >= MaxMatches) return new(matches, files, skipped, true);
                            matches.Add(new LocalDriverMatch(device, file.FullName, inf.Version, id)
                                { Provider = inf.Provider });
                        }
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or DecoderFallbackException)
                    {
                        skipped++;
                    }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                skipped++;
            }
        }
        return new(matches, files, skipped, limited);
    }

    private static bool SafeDirectory(DirectoryInfo directory)
    {
        // Check from the root downward, including parents of a user-selected subfolder.
        var parents = new Stack<DirectoryInfo>();
        for (var current = directory; current != null; current = current.Parent) parents.Push(current);
        while (parents.TryPop(out var part))
        {
            part.Refresh();
            if (!part.Exists || (part.Attributes & Excluded) != 0) return false;
        }
        return true;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder buffer,
        uint capacity, uint flags);

    private static bool SamePath(SafeFileHandle handle, string path)
    {
        var expected = @"\\?\" + path;
        var buffer = new StringBuilder(expected.Length + 1);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        return length == expected.Length && IgnoreCase.Equals(buffer.ToString(), expected);
    }

    private sealed record Inf(string? Version, string? Provider, HashSet<string> HardwareIds);
    private sealed record Entry(string Key, string Value);

    private static Inf? Parse(byte[] data, CancellationToken token)
    {
        if (data.Length < 2 || data[0] == 'M' && data[1] == 'Z') return null;
        using var reader = new StreamReader(new MemoryStream(data), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var sections = new Dictionary<string, List<Entry>>(IgnoreCase);
        List<Entry>? section = null;
        int lineCount = 0;
        while (reader.ReadLine() is { } raw)
        {
            token.ThrowIfCancellationRequested();
            if (++lineCount > 50_000 || raw.Length > 8192 || raw.Contains('\0')) return null;
            var line = raw.Split(';', 2)[0].Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('['))
            {
                if (!line.EndsWith(']') || line.Length > 257) return null;
                var name = line[1..^1].Trim();
                if (!sections.TryGetValue(name, out section)) sections[name] = section = [];
                continue;
            }
            int equals = line.IndexOf('=');
            if (section is null || equals < 1) continue;
            section.Add(new Entry(line[..equals].Trim(), line[(equals + 1)..].Trim()));
        }
        if (!sections.TryGetValue("Version", out var header) ||
            !sections.TryGetValue("Manufacturer", out var manufacturers)) return null;
        string? One(string key) =>
            header.Where(e => IgnoreCase.Equals(e.Key, key)).Select(e => e.Value.Trim('"')).Distinct(IgnoreCase)
                .Take(2).ToArray() is [var value] ? value : null;
        if (!IgnoreCase.Equals(One("Signature"), "$Windows NT$")) return null;

        var strings = sections.GetValueOrDefault("Strings")?.ToLookup(e => e.Key, e => e.Value.Trim('"'), IgnoreCase);
        string? Resolve(string? field)
        {
            if (field is null) return null;
            field = field.Trim().Trim('"');
            if (field.Length > 2 && field[0] == '%' && field[^1] == '%' && strings is not null)
                field = strings[field[1..^1]].Take(2).ToArray() is [var result] ? result : "";
            return field.Length is > 0 and <= 255 && !field.Contains('%') && !field.Contains('\uFFFD') ? field : null;
        }

        var modelSections = new HashSet<string>(IgnoreCase);
        foreach (var m in manufacturers)
        {
            var fields = m.Value.Split(',', StringSplitOptions.TrimEntries);
            if (Resolve(fields[0]) is not { } name) continue;
            if (fields.Length == 1)
            {
                if (RuntimeInformation.OSArchitecture == Architecture.X86) modelSections.Add(name);
                continue;
            }
            var target = fields.Skip(1).Select(s => (Suffix: s, Minimum: MinimumWindows(s)))
                .Where(t => t.Minimum is not null && t.Minimum <= Environment.OSVersion.Version)
                .MaxBy(t => t.Minimum);
            if (target.Minimum is not null) modelSections.Add(name + "." + target.Suffix);
        }
        var ids = new HashSet<string>(IgnoreCase);
        foreach (var name in modelSections)
        {
            if (!sections.TryGetValue(name, out var models)) continue;
            foreach (var entry in models)
            {
                token.ThrowIfCancellationRequested();
                // Field 1 is the installation section, field 2 the primary ID. Later fields are compatible IDs.
                var fields = entry.Value.Split(',', 3, StringSplitOptions.TrimEntries);
                if (fields.Length >= 2 && fields[0].Length > 0 && Resolve(fields[1]) is { } id && id.Contains('\\'))
                    ids.Add(id);
            }
        }
        // DDInstall-specific metadata may override the global version. Do not guess in that case.
        var hasOverride = sections.Any(pair => !IgnoreCase.Equals(pair.Key, "Version") &&
            pair.Value.Any(entry => IgnoreCase.Equals(entry.Key, "DriverVer")));
        var driverVer = hasOverride ? null : One("DriverVer")?.Split(',', StringSplitOptions.TrimEntries);
        var version = driverVer is [var date, var number] &&
                      DateTime.TryParseExact(date.Replace('-', '/'), "MM/dd/yyyy", CultureInfo.InvariantCulture,
                          DateTimeStyles.None, out _) &&
                      Version.TryParse(number, out var parsed) && parsed > new Version(0, 0, 0, 0) &&
                      parsed.Revision >= 0 && parsed.Major < 65535 && parsed.Minor < 65535 &&
                      parsed.Build < 65535 && parsed.Revision < 65535 ? parsed.ToString() : null;
        return new Inf(version, Resolve(One("Provider")), ids);
    }

    // Conservative subset of TargetOSVersion. Do not infer a product type or a suite mask.
    private static Version? MinimumWindows(string suffix)
    {
        var parts = suffix.Split('.');
        var platform = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "NTamd64", Architecture.X86 => "NTx86",
            Architecture.Arm64 => "NTarm64", Architecture.Arm => "NTarm", _ => null
        };
        if (parts.Length > 6 || platform is null || !IgnoreCase.Equals(parts[0], platform) &&
            !(platform == "NTx86" && IgnoreCase.Equals(parts[0], "NT"))) return null;
        if (parts.Length > 3 && parts[3].Length > 0 || parts.Length > 4 && parts[4].Length > 0) return null;
        int Number(int index) => parts.Length <= index || parts[index].Length == 0 ? 0 :
            int.TryParse(parts[index], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1;
        int major = Number(1), minor = Number(2), build = Number(5);
        return major < 0 || minor < 0 || build < 0 ? null : new Version(major, minor, build);
    }
}
