using SmartUpdate.Cli;
using SmartUpdate.Engine.Applications;
using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Gui;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class CanonicalPipelineTests
{
    [Fact]
    public async Task CliScanAndPlanUseTheInjectedCanonicalPipeline()
    {
        var spy = new SpyPipeline();
        var output = Path.Combine(Path.GetTempPath(), $"smartupdate-{Guid.NewGuid():N}.json");
        try
        {
            var cli = new CliApplication(new EmptyCollector(), scanPipeline: spy);

            Assert.Equal(0, await cli.RunAsync(new[] { "scan" }));
            Assert.Equal(0, await cli.RunAsync(new[] { "plan", "--output", output }));
            Assert.Equal(2, spy.Calls);
        }
        finally
        {
            if (File.Exists(output))
                File.Delete(output);
        }
    }

    [Fact]
    public async Task GuiScanUsesTheInjectedCanonicalPipeline()
    {
        var spy = new SpyPipeline();
        var service = new SmartUpdateUiService(new EmptyCollector(), spy, new MemorySnapshotStore());

        await service.ScanAsync();

        Assert.Equal(1, spy.Calls);
    }

    private sealed class SpyPipeline : IScanPipeline
    {
        private readonly IScanPipeline _inner = new ScanPipeline(
            new EmptyCollector(),
            Array.Empty<IDriverDiscoverySource>(),
            Array.Empty<IApplicationDiscoverySource>());

        public int Calls { get; private set; }

        public async Task<SystemScanResult> RunAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return await _inner.RunAsync(cancellationToken);
        }
    }

    private sealed class EmptyCollector : IInventoryCollector
    {
        public Task<SystemInventory> CollectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new InventoryNormalizer().Normalize(
                new OperatingSystemInfo("Windows", "10.0", "26200", "x64", null, null),
                new HardwareInfo("Test", "Test", "x64", null, null, 0, 0),
                Array.Empty<RawDevice>(),
                Array.Empty<RawApplication>(),
                DateTimeOffset.UtcNow));
    }

    private sealed class MemorySnapshotStore : IInventorySnapshotStore
    {
        public Task<string> SaveAsync(SystemInventory inventory, CancellationToken cancellationToken = default) =>
            Task.FromResult("memory://scan");
    }
}
