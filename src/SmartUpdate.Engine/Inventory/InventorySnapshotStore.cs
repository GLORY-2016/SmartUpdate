using System.Text.Json;
using SmartUpdate.Engine.Health;

namespace SmartUpdate.Engine.Inventory;

public interface IInventorySnapshotStore
{
    Task<string> SaveAsync(SystemInventory inventory, CancellationToken cancellationToken = default);
}

/// <summary>Persists read-only scan snapshots on this device for local review.</summary>
public sealed class FileInventorySnapshotStore : IScanHistoryStore
{
    private readonly string _directory;
    private readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };

    public FileInventorySnapshotStore(string? directory = null)
    {
        _directory = directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SmartUpdate", "scans");
    }

    public Task<string> SaveAsync(SystemInventory inventory, CancellationToken cancellationToken = default)
        => SaveCoreAsync(inventory, null, cancellationToken);

    public Task<string> SaveWithFindingsAsync(SystemInventory inventory, IReadOnlyList<HealthFinding> findings, CancellationToken token)
        => SaveCoreAsync(inventory, ScanSummary.Summarize(findings), token);

    public async Task<HistoryResult> ReadBeforeAsync(DateTimeOffset before, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var scans = new List<ScanSummary>();
        int skipped = 0;
        if (!Directory.Exists(_directory)) return new(scans, skipped);
        foreach (var path in Directory.EnumerateFiles(_directory, "scan-*.json")
            .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase).Take(32))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(path);
                if (info.Length is <= 0 or > 16 * 1024 * 1024 || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException();
                await using var stream = info.OpenRead();
                var doc = await JsonSerializer.DeserializeAsync<InventorySnapshotDocument>(
                    stream, cancellationToken: token).ConfigureAwait(false);
                if (doc is not { SnapshotSchemaVersion: 1, Inventory: { SchemaVersion: "1.0",
                    RawInventory: { Hardware: not null, OperatingSystem: not null, Applications: not null },
                    NormalizedInventory.Devices: not null, CollectionWarnings: not null } } ||
                    doc.Inventory.CollectedAtUtc == default)
                    throw new InvalidDataException();
                if (doc.Inventory.CollectedAtUtc >= before) continue;
                scans.Add(ScanSummary.From(doc.Inventory, doc.Findings));
                if (scans.Count == 12) break;
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
            { skipped++; }
        }
        return new(scans.OrderByDescending(s => s.Date).ToArray(), skipped);
    }

    private async Task<string> SaveCoreAsync(
        SystemInventory inventory, HistoricalFinding[]? findings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_directory);

        var stamp = inventory.CollectedAtUtc.ToUniversalTime().ToString("yyyyMMdd-HHmmss-fff");
        var destination = Path.Combine(_directory, $"scan-{stamp}-{Guid.NewGuid():N}.json");
        var temporary = destination + ".tmp";
        var localSnapshot = inventory with
        {
            NormalizedInventory = inventory.NormalizedInventory with
            {
                Applications = inventory.NormalizedInventory.Applications.Select(application =>
                    application with { InstallLocation = null, UninstallCommand = null }).ToArray()
            },
            RawInventory = inventory.RawInventory with
            {
                OperatingSystem = inventory.RawInventory.OperatingSystem with { SerialNumber = null },
                Applications = inventory.RawInventory.Applications.Select(application =>
                    application with { InstallLocation = null, UninstallString = null }).ToArray()
            }
        };
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(stream,
                    new InventorySnapshotDocument(1, DateTimeOffset.UtcNow, localSnapshot) { Findings = findings },
                    _jsonOptions, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination);
            return destination;
        }
        catch
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}

public sealed record InventorySnapshotDocument(
    int SnapshotSchemaVersion,
    DateTimeOffset SavedAtUtc,
    SystemInventory Inventory)
{
    public HistoricalFinding[]? Findings { get; init; }
}
