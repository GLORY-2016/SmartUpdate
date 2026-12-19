using SmartUpdate.Engine.Applications;
using SmartUpdate.Engine.Health;

namespace SmartUpdate.Engine.Inventory;

public sealed record ScanChange(string Category, string Item, string Change, string Before, string After);
public sealed record HistoricalFinding(string Kind, string Item, string Evidence);
public sealed record ScanEntry(string Key, string Name, string? Version, int? Problem = null);
public sealed record HistoryResult(IReadOnlyList<ScanSummary> Scans, int Skipped);

/// <summary>History is evidence for display only. It cannot supply installation or download requests.</summary>
public sealed record ScanSummary(DateTimeOffset Date, string? Build, string? Bios, bool Partial,
    ScanEntry[] Devices, ScanEntry[] Applications, HistoricalFinding[]? Findings)
{
    private bool? AppInventoryComplete { get; init; }
    private bool? FileChecksComplete { get; init; }
    private bool CoversApps => AppInventoryComplete ?? !Partial;
    private bool CoversFinding(HistoricalFinding f) => f.Kind switch
    {
        nameof(FindingKind.Runtime) or nameof(FindingKind.SystemFile) => FileChecksComplete ?? !Partial,
        nameof(FindingKind.ApplicationFolder) or nameof(FindingKind.ApplicationFile) =>
            CoversApps && (FileChecksComplete ?? !Partial),
        _ => !Partial
    };

    public string Label => $"{Date.ToLocalTime():yyyy-MM-dd  HH:mm:ss}   ·   {Devices.Length} devices   ·   {Applications.Length} app entries" +
        (Partial ? "   ·   partial" : "");

    public static HistoricalFinding[] Summarize(IEnumerable<HealthFinding> findings) =>
        findings.Select(f => new HistoricalFinding(f.Kind.ToString(), f.Item, f.Evidence)).Distinct().ToArray();

    public static ScanSummary From(SystemInventory inventory, HistoricalFinding[]? findings)
    {
        var raw = inventory.RawInventory;
        var devices = inventory.NormalizedInventory.Devices;
        if (devices.Any(d => d?.Driver == null || string.IsNullOrWhiteSpace(d.Name)) ||
            raw.Applications.Any(a => a == null || string.IsNullOrWhiteSpace(a.Name)) ||
            findings?.Any(f => f?.Evidence == null || f.Item == null) == true)
            throw new InvalidDataException("Incomplete history record.");
        return new(inventory.CollectedAtUtc, raw.OperatingSystem.Build, raw.Hardware.BiosVersion,
            inventory.CollectionWarnings.Count > 0,
            devices.Select(d => new ScanEntry(d.DeviceInstanceId, d.Name, d.Driver.Version, d.Driver.ProblemCode)).ToArray(),
            raw.Applications.Select(a => new ScanEntry(
                string.IsNullOrWhiteSpace(a.PackageManagerIdentity)
                    ? $"{a.RegistryView}|{a.Architecture}|name|{a.Publisher}|{ApplicationIdentityNormalizer.InstalledDisplayName(ApplicationIdentityNormalizer.Normalize(a))}"
                    : $"{a.RegistryView}|{a.Architecture}|id|{a.PackageManagerIdentity}",
                a.Name, a.Version)).ToArray(), findings)
        {
            AppInventoryComplete = inventory.ApplicationInventoryComplete,
            FileChecksComplete = inventory.UnreadableFileChecks is int count ? count == 0 : null
        };
    }

    public IReadOnlyList<ScanChange> CompareToCurrent(ScanSummary current)
    {
        var rows = new List<ScanChange>();
        void Version(string category, string name, string? before, string? after)
        {
            if (string.IsNullOrWhiteSpace(before) || string.IsNullOrWhiteSpace(after) || before == after) return;
            rows.Add(new(category, name, "Version changed", before, after));
        }
        Version("System", "Windows build", Build, current.Build);
        Version("System", "BIOS", Bios, current.Bios);
        void CompareItems(string category, ScanEntry[] oldItems, ScanEntry[] newItems, bool hadCoverage, bool hasCoverage)
        {
            var then = oldItems.ToLookup(e => e.Key, StringComparer.OrdinalIgnoreCase);
            var now = newItems.ToLookup(e => e.Key, StringComparer.OrdinalIgnoreCase);
            foreach (var key in then.Select(g => g.Key).Union(now.Select(g => g.Key), StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(key) || then[key].Count() > 1 || now[key].Count() > 1) continue;
                var a = then[key].FirstOrDefault();
                var b = now[key].FirstOrDefault();
                if (a == null && b != null && hadCoverage)
                    rows.Add(new(category, b.Name, "Newly seen", "—", b.Version ?? "Present"));
                if (a != null && b == null && hasCoverage)
                    rows.Add(new(category, a.Name, "No longer seen", a.Version ?? "Present", "—"));
                if (a == null || b == null) continue;
                Version(category, b.Name, a.Version, b.Version);
                if (a.Problem is int x && b.Problem is int y && x != y)
                    rows.Add(new(category, b.Name, "Device status", x == 0 ? "OK" : $"Code {x}", y == 0 ? "OK" : $"Code {y}"));
            }
        }
        CompareItems("Driver", Devices, current.Devices, !Partial, !current.Partial);
        CompareItems("App", Applications, current.Applications, CoversApps, current.CoversApps);
        if (Findings != null && current.Findings != null)
        {
            foreach (var f in current.Findings.Except(Findings).Where(CoversFinding))
                rows.Add(new("Health", f.Item, "New finding", "—", f.Evidence));
            foreach (var f in Findings.Except(current.Findings).Where(current.CoversFinding))
                rows.Add(new("Health", f.Item, "No longer reported", f.Evidence, "—"));
        }
        return rows.OrderByDescending(r => r.Category == "Health" || r.Change == "Device status")
            .ThenBy(r => r.Category).ThenBy(r => r.Item).ToArray();
    }
}

public interface IScanHistoryStore : IInventorySnapshotStore
{
    Task<HistoryResult> ReadBeforeAsync(DateTimeOffset before, CancellationToken token);
    Task<string> SaveWithFindingsAsync(SystemInventory inventory, IReadOnlyList<HealthFinding> findings, CancellationToken token);
}
