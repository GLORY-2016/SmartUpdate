using SmartUpdate.Engine.Applications;
using SmartUpdate.Engine.Health;
using SmartUpdate.Engine.Inventory;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class RecoveryWorkflowTests
{
    private const string Installed = """[{"Id":"Vendor.Editor","Name":"Editor","Version":"1.2"}]""";
    private static readonly HealthFinding Issue = new(FindingKind.ApplicationFile, "Editor", "missing", "repair")
        { LocalPath = @"C:\Apps\Editor.dll", InstalledVersion = "1.2" };

    [Theory]
    [InlineData(true, PathState.Present, RecoveryOutcome.Restored, 0)]
    [InlineData(true, PathState.Missing, RecoveryOutcome.Downloaded, 1)]
    [InlineData(false, PathState.Missing, RecoveryOutcome.Downloaded, 1)]
    [InlineData(false, PathState.Unknown, RecoveryOutcome.Unknown, 0)]
    [InlineData(false, PathState.Present, RecoveryOutcome.Unknown, 0)]
    public async Task RepairChecksTheFileBeforeDecidingToDownload(bool successful, PathState after,
        RecoveryOutcome expected, int downloads)
    {
        var repairs = 0;
        var saved = 0;
        var lookups = 0;
        var recovery = new ApplicationRecovery((args, ct) =>
        {
            if (args[0] == "list")
            {
                lookups++;
                Assert.Equal("--exact", args[^1]);
                return Task.FromResult(Installed);
            }
            Assert.Equal(new[] { "repair", "--id", "Vendor.Editor", "--exact" }, args);
            Assert.False(ct.CanBeCanceled);
            repairs++;
            if (!successful) throw new IOException("unsupported");
            return Task.FromResult("");
        }, (id, version, confirmed, ct) =>
        {
            Assert.True(confirmed);
            Assert.Equal("Vendor.Editor", id);
            Assert.Equal("1.2", version);
            saved++;
            return Task.FromResult("saved");
        }, path => repairs == 0 ? PathState.Missing : after);
        var target = await recovery.PrepareAsync(Issue, default);
        var result = await recovery.RunAsync(target, true, null, default);
        Assert.Equal(expected, result.Outcome);
        Assert.Equal(1, repairs);
        Assert.Equal(downloads, saved);
        Assert.Equal(2 + downloads, lookups);
    }

    [Fact]
    public async Task CancellationDuringRepairBlocksAllLaterSteps()
    {
        using var source = new CancellationTokenSource();
        var recovery = new ApplicationRecovery((args, ct) =>
        {
            if (args[0] == "repair") source.Cancel();
            return Task.FromResult(Installed);
        }, (_, _, _, _) => throw new Exception("unexpected download"), _ => PathState.Missing);
        var target = await recovery.PrepareAsync(Issue, source.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            recovery.RunAsync(target, true, null, source.Token));
    }

    [Fact]
    public async Task RequiresUniqueLiveIdentityAndConfirmation()
    {
        var current = Installed;
        var recovery = new ApplicationRecovery((args, ct) =>
        {
            Assert.Equal("list", args[0]);
            return Task.FromResult(current);
        }, probe: _ => PathState.Missing);
        var target = await recovery.PrepareAsync(Issue, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.RunAsync(target, false, null, default));
        foreach (var invalid in new[] { "[]", Installed.Replace("1.2", "1.3"), Installed.Replace("Editor", "Other"),
                     $"[{Installed[1..^1]},{Installed[1..^1]}]" })
        {
            current = invalid;
            await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.RunAsync(target, true, null, default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.PrepareAsync(Issue, default));
        }
    }

    [Fact]
    public async Task NoFallbackWhenRepairChangesInstalledVersion()
    {
        var attempted = false;
        var recovery = new ApplicationRecovery((args, ct) =>
        {
            attempted |= args[0] == "repair";
            return Task.FromResult(attempted ? Installed.Replace("1.2", "2.0") : Installed);
        }, (_, _, _, _) => throw new Exception("unexpected download"), _ => PathState.Missing);
        var target = await recovery.PrepareAsync(Issue, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.RunAsync(target, true, null, default));
        Assert.True(attempted);
    }

    [Fact]
    public void OnlySiblingProjectDllsFromActiveManifestAreChecked()
    {
        var dir = Directory.CreateTempSubdirectory("su-manifest-");
        try
        {
            var exe = Path.Combine(dir.FullName, "Editor.exe");
            var manifest = Path.ChangeExtension(exe, ".deps.json");
            File.WriteAllText(exe, "");
            File.WriteAllText(manifest, """
                {"runtimeTarget":{"name":"active"},"libraries":{"Editor/1":{"type":"project"},"Lib/1":{"type":"package"}},
                 "targets":{"active":{"Editor/1":{"runtime":{"Editor.dll":{},"../escape.dll":{},"CON.dll":{},"ui/core.dll":{}}},
                 "Lib/1":{"runtime":{"Framework.dll":{}}}},"other":{"Editor/1":{"runtime":{"Other.dll":{}}}}}}
                """);
            var inventory = new InventoryNormalizer().Normalize(
                new("Windows", "10.0", "22631", "x64", null, null), new("Example", "PC", "x64", null, null, null, null),
                [], [new RawApplication("Editor", "Vendor", "1.2", dir.FullName, null, "64", "x64", null, null,
                null, "key", "Editor") { DisplayIcon = exe }], DateTimeOffset.UtcNow);
            var health = new DeviceHealth(path => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? PathState.Missing : PathState.Present);
            var finding = Assert.Single(health.Inspect(inventory), f => f.Kind == FindingKind.ApplicationFile);
            Assert.Equal(Path.ChangeExtension(exe, ".dll"), finding.LocalPath);
            Assert.Equal("1.2", finding.InstalledVersion);
            Assert.DoesNotContain(dir.FullName, System.Text.Json.JsonSerializer.Serialize(finding));
            File.WriteAllText(manifest, "{ invalid");
            Assert.DoesNotContain(health.Inspect(inventory), f => f.Kind == FindingKind.ApplicationFile);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void FullListOnlyOffersUpgradesAndTruncatedNamesStayReadOnly()
    {
        var rows = WinGetOutputParser.ParsePreview("""
            Name             Id                Version   Available   Source
            -----------------------------------------------------------------
            Unchanged        Vendor.Same       1.1                   winget
            Long name…       Vendor.Editor     1.0       2.0         winget
            """);
        var offer = Assert.Single(rows);
        Assert.Equal("Vendor.Editor", offer.PackageManagerId);
        Assert.False(WinGetUpgrade.IsEligible(offer));
    }
}
