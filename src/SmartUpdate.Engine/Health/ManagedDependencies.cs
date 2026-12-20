using System.Text.Json;

namespace SmartUpdate.Engine.Health;

internal static class ManagedDependencies
{
    private const int Limit = 512 * 1024;

    // Never resolve arbitrary paths from a manifest. Only sibling project assemblies
    // in the active target are evidence. NuGet assets may live in shared stores.
    public static IReadOnlyList<string> Read(string executable)
    {
        try
        {
            var manifest = Path.ChangeExtension(executable, ".deps.json");
            if (manifest.Length > 1024 || manifest.Contains('/') ||
                manifest.Split('\\').Any(part => part.EndsWith('.') || part.EndsWith(' '))) return [];
            for (var parent = Path.GetDirectoryName(manifest); parent != null; parent = Path.GetDirectoryName(parent))
                if (File.GetAttributes(parent).HasFlag(FileAttributes.ReparsePoint)) return [];
            var info = new FileInfo(manifest);
            if (!info.Exists || (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0 ||
                info.Length is <= 0 or > Limit) return [];
            using var stream = new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 or > Limit) return [];
            var buffer = new byte[stream.Length];
            stream.ReadExactly(buffer);
            using var doc = JsonDocument.Parse(buffer, new JsonDocumentOptions { MaxDepth = 24 });
            var root = doc.RootElement;
            var target = root.GetProperty("runtimeTarget").GetProperty("name").GetString();
            if (string.IsNullOrEmpty(target)) return [];
            var libs = root.GetProperty("libraries");
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var library in root.GetProperty("targets").GetProperty(target).EnumerateObject())
            {
                if (!libs.TryGetProperty(library.Name, out var libraryInfo) ||
                    !libraryInfo.TryGetProperty("type", out var type) || type.GetString() != "project" ||
                    !library.Value.TryGetProperty("runtime", out var runtime)) continue;
                foreach (var item in runtime.EnumerateObject())
                {
                    var name = item.Name;
                    if (name.Length is < 5 or > 180 || !name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                        !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') ||
                        !char.IsAsciiLetterOrDigit(name[0]) || name.Contains("..") ||
                        System.Text.RegularExpressions.Regex.IsMatch(name, @"^(?i:CON|AUX|NUL|PRN|COM\d|LPT\d)\.")) continue;
                    files.Add(name);
                    if (files.Count > 32) return [];
                }
            }
            return files.Contains(Path.GetFileNameWithoutExtension(executable) + ".dll") ? files.ToArray() : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            ArgumentException or NotSupportedException or System.Security.SecurityException or
            InvalidOperationException or KeyNotFoundException) { return []; }
    }
}
