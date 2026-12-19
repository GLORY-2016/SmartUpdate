using SmartUpdate.Engine.Applications;
using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Health;
using SmartUpdate.Gui;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class ScanHistoryTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("smartupdate-history-").FullName;
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-10T00:00:00Z");
    private static SystemInventory Inventory(int n, int problem = 0) =>
        new InventoryNormalizer().Normalize(new("Windows 11", "10.0", "26200", "x64", null, "private-serial"),
            new("Test & Test", "<b>model</b>", "x64", "1.0", "CPU", 4, 1000),
            [new("Audio", "Sound", "Test", "private-instance", [@"PCI\VEN_1234&DEV_4567"], [], "Test",
                n + ".1", null, null, null, null, null, "OK", problem, null, "fixture")],
            [new("<script>alert(1)</script>", "Publisher", n + ".0", @"C:\private-path", "private-uninstall",
                "64", "x64", "MSI", null, "Registry", "private-key", "Tool")],
            Now.AddMinutes(n));

    [Fact]
    public async Task HistoryPersistsAcrossSessionsAndExcludesCurrentAndFutureScans()
    {
        var archive = new FileInventorySnapshotStore(_folder);
        await archive.SaveAsync(Inventory(1));
        var path = await archive.SaveWithFindingsAsync(Inventory(2, 28),
            [new(FindingKind.MissingDriver, "Audio", "Code 28", "Try update", "private-hardware")], default);
        await archive.SaveAsync(Inventory(3));
        await archive.SaveAsync(Inventory(4));
        Assert.DoesNotContain("private-hardware", File.ReadAllText(path));
        var history = await new FileInventorySnapshotStore(_folder).ReadBeforeAsync(Now.AddMinutes(3), default);
        Assert.Equal(2, history.Scans.Count);
        Assert.Null(history.Scans[1].Findings);
        var current = ScanSummary.From(Inventory(3), []);
        var changes = history.Scans[0].CompareToCurrent(current);
        Assert.Contains(changes, c => c.Category == "App" && c.Before == "2.0" && c.After == "3.0");
        Assert.Contains(changes, c => c.Category == "Driver" && c.Before == "2.1" && c.After == "3.1");
        Assert.Contains(changes, c => c.Before == "Code 28" && c.After == "OK");
        Assert.Contains(changes, c => c.Category == "Health" && c.Change == "No longer reported");
    }

    [Fact]
    public async Task CorruptSnapshotsAreSkippedAndTheReadLimitDoesNotDeleteFiles()
    {
        var store = new FileInventorySnapshotStore(_folder);
        for (var n = 0; n < 14; n++) await store.SaveAsync(Inventory(n));
        await File.WriteAllTextAsync(Path.Combine(_folder, "scan-invalid.json"), "{bad");
        await File.WriteAllTextAsync(Path.Combine(_folder, "scan-incomplete.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(_folder, "scan-current.json.tmp"), "partial");
        var history = await store.ReadBeforeAsync(Now.AddDays(1), default);
        Assert.Equal(12, history.Scans.Count);
        Assert.Equal(2, history.Skipped);
        Assert.Equal(17, Directory.GetFiles(_folder).Length);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.ReadBeforeAsync(Now.AddDays(1), new CancellationToken(true)));
    }

    [Fact]
    public void IncompleteInventoryCannotSuggestRepairOrUninstallation()
    {
        var previous = ScanSummary.From(Inventory(1, 28), [new("Device", "Audio", "Code 28")]);
        var unknown = previous with { Partial = true, Devices = [], Applications = [], Findings = [] };
        Assert.Empty(previous.CompareToCurrent(unknown));
        Assert.Empty(unknown.CompareToCurrent(previous));
        var clean = unknown with { Partial = false };
        Assert.Equal(3, previous.CompareToCurrent(clean).Count);
        Assert.Equal(3, clean.CompareToCurrent(previous).Count);
    }

    [Fact]
    public async Task MissingAccessIsReportedAndCannotMasqueradeAsAFileRecovery()
    {
        var store = new FileInventorySnapshotStore(_folder);
        var service = new SmartUpdateUiService(new LocalCollector(), new ForbiddenOnlinePipeline(), store,
            new DeviceHealth(path => Path.GetFileName(path) == "kernel32.dll" ? PathState.Unknown : PathState.Present));
        var local = await service.ScanAsync(null, localOnly: true);
        Assert.True(local.CheckedPaths > 1);
        Assert.Equal(1, local.Inventory.UnreadableFileChecks);
        Assert.Contains(local.Inventory.CollectionWarnings, w => w.Contains("1 of"));
        Assert.Empty(local.Findings);
        var saved = Assert.Single((await store.ReadBeforeAsync(Now.AddDays(1), default)).Scans);
        var prior = ScanSummary.From(Inventory(2), [new("SystemFile", "kernel32.dll", "Missing")]);
        Assert.True(saved.Partial);
        Assert.Empty(prior.CompareToCurrent(saved));
    }

    [Fact]
    public void MissingDeviceDataDoesNotHideKnownApplicationOrFileChanges()
    {
        var before = ScanSummary.From(Inventory(2), [new("ApplicationFile", "Tool", "Missing")]);
        var inventory = Inventory(2) with
        {
            ApplicationInventoryComplete = true, UnreadableFileChecks = 0,
            CollectionWarnings = ["Driver inventory incomplete"]
        };
        var after = ScanSummary.From(inventory, []) with { Applications = [], Devices = [] };
        var changes = before.CompareToCurrent(after);
        Assert.Contains(changes, c => c.Category == "App" && c.Change == "No longer seen");
        Assert.Contains(changes, c => c.Category == "Health");
        Assert.DoesNotContain(changes, c => c.Category == "Driver");
    }

    [Fact]
    public void VersionInARegistryDisplayNameDoesNotLookLikeAnUninstall()
    {
        static ScanSummary Scan(int n)
        {
            var inventory = Inventory(n);
            var app = inventory.RawInventory.Applications.Single() with { Name = $"7-Zip {n}.0 (x64 edition)" };
            return ScanSummary.From(inventory with
                { RawInventory = inventory.RawInventory with { Applications = [app] } }, []);
        }
        var change = Assert.Single(Scan(1).CompareToCurrent(Scan(2)), c => c.Category == "App");
        Assert.Equal("Version changed", change.Change);
        Assert.Equal("2.0", change.After);
    }

    [Fact]
    public async Task LocalScanAvoidsBothOnlineSourcesAndReportUsesOnlyEscapedDisplayFields()
    {
        var store = new FileInventorySnapshotStore(_folder);
        await store.SaveAsync(Inventory(1));
        var service = new SmartUpdateUiService(new LocalCollector(), new ForbiddenOnlinePipeline(),
            store, new DeviceHealth(_ => PathState.Present));
        var local = await service.ScanAsync(null, localOnly: true);
        Assert.True(local.LocalOnly);
        Assert.Empty(local.ApplicationDiscovery.Sources);
        Assert.Empty(local.Drivers.SourceResults);
        Assert.Single(local.ApplicationEvaluations);
        var previous = Assert.Single(local.History.Scans);
        var html = ScanReport.Render(local, previous, previous.CompareToCurrent(ScanSummary.From(local.Inventory, [])), []);
        Assert.DoesNotContain("private-", html);
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("Test &amp; Test", html);
        Assert.Contains("Local scan only", html);
        Assert.Contains("Version changed", html);
    }

    [Fact]
    public void SearchesRequireAllTermsAndIncludeHardwareIds()
    {
        var row = new DeviceRow("Adapter", "Net", "Test", "Vendor", "1.0", "OK", "Candidate",
            InventoryNormalizer.ParseHardwareId(@"PCI\VEN_8086&DEV_1111"));
        Assert.True(MainViewModel.MatchesSearch(row, ["intel", "DEV_1111", "NET"]));
        Assert.False(MainViewModel.MatchesSearch(row, ["intel", "AMD"]));
    }

    private sealed class LocalCollector : IInventoryCollector
    {
        public Task<SystemInventory> CollectAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Inventory(2));
    }
    private sealed class ForbiddenOnlinePipeline : IScanPipeline
    {
        public Task<SystemScanResult> RunAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Online discovery should not run");
    }
    public void Dispose() => Directory.Delete(_folder, true);
}
