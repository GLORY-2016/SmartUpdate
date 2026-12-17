using System.Runtime.InteropServices;
using System.Text;
using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Inventory;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class LocalDriverFolderTests : IDisposable
{
    private const string HardwareId = @"PCI\VEN_8086&DEV_15F3";
    private const string Other = @"PCI\VEN_8086&DEV_1470";
    private static readonly string Platform = RuntimeInformation.OSArchitecture switch
    {
        Architecture.Arm64 => "NTarm64", Architecture.Arm => "NTarm",
        Architecture.X86 => "NTx86", _ => "NTamd64"
    };
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("smartupdate-inf-");

    [Fact]
    public async Task ReadsUnicodeProviderAndVersionFromNestedInfWithoutExecutingAnything()
    {
        var directory = _fixture.CreateSubdirectory("network");
        var path = Path.Combine(directory.FullName, "ethernet.INF");
        var contents = Header + $"""

            [Manufacturer]
            %Vendor% = Network, {Platform}
            [Network.{Platform}]
            %Adapter% = Install, {HardwareId.ToLowerInvariant()} ; hardware ID
            %Duplicate% = Install, {HardwareId}
            [Strings]
            Vendor = "شركة اختبار"
            """;
        File.WriteAllText(path, contents, Encoding.Unicode);
        File.WriteAllText(Path.Combine(directory.FullName, "ignored.exe"), contents);
        var result = await LocalDriverFolder.SearchAsync(_fixture.FullName, [Device()], CancellationToken.None);

        Assert.Equal(1, result.FilesChecked);
        Assert.Equal(0, result.Skipped);
        Assert.False(result.Limited);
        var match = Assert.Single(result.Matches);
        Assert.Equal(path, match.InfPath);
        Assert.Equal("1.2.3.4", match.Version);
        Assert.Equal("شركة اختبار", match.Provider);
        Assert.Equal(HardwareId, match.HardwareId, ignoreCase: true);
        Assert.Equal("DEVICE", match.DeviceInstanceId);
        Assert.Equal(contents, File.ReadAllText(path));
    }

    [Fact]
    public async Task IgnoresUnrelatedSectionsCompatibleIdsSubstringsAndOtherPlatforms()
    {
        var wrong = Platform == "NTx86" ? "NTarm64" : "NTx86";
        Write("siblings.inf", Header + $"""

            [Manufacturer]
            %Vendor% = Devices,{Platform},{wrong}
            [Devices.{Platform}]
            Item = Install, {Other},{HardwareId}
            OtherItem = Install, {HardwareId}&SUBSYS_00000000
            ;Comment = Install, {HardwareId}
            [Devices.{wrong}]
            Item = Install, {HardwareId}
            [Unused.{Platform}]
            Item = Install, {HardwareId}
            [Strings]
            Item = Install, {HardwareId}
            """);
        var result = await LocalDriverFolder.SearchAsync(_fixture.FullName, [Device()]);
        Assert.Equal(1, result.FilesChecked);
        Assert.Empty(result.Matches);
    }

    [Fact]
    public async Task PrefersTheMostSpecificApplicableSectionAndSkipsFutureBuilds()
    {
        Write("specific.inf", Header + $"""

            [Manufacturer]
            Vendor = Devices,{Platform},{Platform}.6.1,{Platform}.10.0...2147483647
            [Devices.{Platform}]
            Item = Install, {HardwareId}
            [Devices.{Platform}.6.1]
            Item = Install, {Other}
            [Devices.{Platform}.10.0...2147483647]
            Item = Install, {HardwareId}
            """);

        var result = await LocalDriverFolder.SearchAsync(_fixture.FullName, [Device()]);
        Assert.Empty(result.Matches);
    }

    [Fact]
    public async Task SkipsOversizeAndExecutableContentAndReportsLimits()
    {
        Write("large.inf", new string(' ', 2 * 1024 * 1024 + 1));
        Write("binary.inf", "MZ\0" + Header);
        var result = await LocalDriverFolder.SearchAsync(_fixture.FullName, [Device()]);
        Assert.Equal(2, result.Skipped);
        Assert.True(result.Limited);
        Assert.Empty(result.Matches);
    }

    [Fact]
    public async Task DoesNotClaimVersionWhenAnInstallSectionOverridesTheInfHeader()
    {
        Write("override.inf", Header + $"""

            [Manufacturer]
            Vendor = Devices,{Platform}
            [Devices.{Platform}]
            Item = Install, {HardwareId}
            [Install]
            DriverVer=01/02/2025,4.3.2.1
            """);
        var match = Assert.Single((await LocalDriverFolder.SearchAsync(_fixture.FullName, [Device()])).Matches);
        Assert.Null(match.Version);
        Assert.Null(match.Provider);
    }

    [Fact]
    public async Task StopsOnDepthLimitWithoutOpeningNestedFiles()
    {
        var folder = _fixture;
        for (var i = 0; i < 17; i++) folder = folder.CreateSubdirectory("d");
        File.WriteAllText(Path.Combine(folder.FullName, "nested.inf"), Header);
        var result = await LocalDriverFolder.SearchAsync(_fixture.FullName, [Device()]);
        Assert.True(result.Limited);
        Assert.Equal(0, result.FilesChecked);
        Assert.Equal(1, result.Skipped);
    }

    [Fact]
    public async Task RejectsNetworkPathsBeforeEnumerationAndHonorsCancellation()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            LocalDriverFolder.SearchAsync(@"\\server.invalid\drivers", [Device()]));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LocalDriverFolder.SearchAsync(_fixture.FullName, [Device()], new CancellationToken(true)));
    }

    private const string Header = """
        [Version]
        Signature="$Windows NT$"
        DriverVer=12/16/2026, 1.2.3.4
        Provider=%Vendor%
        """;

    private static DriverFinding Device()
    {
        var raw = new RawDevice("Network", "Net", "Intel", "DEVICE", [HardwareId], [Other],
            null, null, null, null, null, null, null, "Error", 28, null, "Test");
        var inventory = new InventoryNormalizer().Normalize(
            new OperatingSystemInfo("Windows", null, null, null, null, null),
            new HardwareInfo(null, null, null, null, null, null, null), [raw], [], DateTimeOffset.UnixEpoch);
        return new DriverFinding(Assert.Single(inventory.NormalizedInventory.Devices),
            DriverFindingStatus.Missing, null, "Test", HardwareId, null, null, null);
    }

    private void Write(string name, string content) => File.WriteAllText(Path.Combine(_fixture.FullName, name), content);

    public void Dispose()
    {
        if (_fixture.Name.StartsWith("smartupdate-inf-", StringComparison.Ordinal) &&
            string.Equals(_fixture.Parent?.FullName, Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())),
                StringComparison.OrdinalIgnoreCase))
            _fixture.Delete(recursive: true);
    }
}
