using System.Text.Json;
using SmartUpdate.Engine.Inventory;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class InventorySnapshotStoreTests
{
    [Fact]
    public async Task SavesVersionedInventorySnapshotLocally()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"smartupdate-snapshots-{Guid.NewGuid():N}");
        try
        {
            var inventory = new InventoryNormalizer().Normalize(
                new OperatingSystemInfo("Windows", "10.0", "26200", "x64", null, "private-serial"),
                new HardwareInfo("Test", "Model", "x64", "1.0", "CPU", 8, 16_000_000_000),
                Array.Empty<RawDevice>(), new[] {
                    new RawApplication("Example", "Vendor", "1", @"C:\private-location",
                        "private-command", "64", "x64", null, null, null, "key", "Example")
                }, DateTimeOffset.UtcNow);

            var store = new FileInventorySnapshotStore(directory);
            var paths = await Task.WhenAll(store.SaveAsync(inventory), store.SaveAsync(inventory));
            Assert.NotEqual(paths[0], paths[1]);
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
            Assert.Equal("private-command", Assert.Single(inventory.NormalizedInventory.Applications).UninstallCommand);
            foreach (var saved in paths)
                Assert.DoesNotContain("private-", File.ReadAllText(saved));
            var path = paths[0];
            var document = JsonSerializer.Deserialize<InventorySnapshotDocument>(File.ReadAllText(path));

            Assert.True(File.Exists(path));
            Assert.Equal(1, document?.SnapshotSchemaVersion);
            Assert.Equal("Model", document?.Inventory.RawInventory.Hardware.Model);
            Assert.Null(document?.Inventory.RawInventory.OperatingSystem.SerialNumber);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
