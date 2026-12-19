using SmartUpdate.Engine.Applications;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class WinGetParserTests
{
    [Fact]
    public async Task UnlaunchableWinGetReportsAnIoFailure()
    {
        var path = Path.Combine(Path.GetTempPath(), $"invalid-winget-{Guid.NewGuid():N}.exe");
        try
        {
            await File.WriteAllTextAsync(path, "Invalid executable");
            var provider = new WinGetCliProvider(path);
            Assert.True(provider.IsAvailable);
            var error = await Assert.ThrowsAsync<IOException>(() =>
                provider.SearchAsync(new ApplicationDiscoveryRequest()));
            Assert.IsType<System.ComponentModel.Win32Exception>(error.InnerException);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ParsesCurrentTableOutput()
    {
        const string sample = """
            Name                         Id                         Version     Source
            -------------------------------------------------------------------------------
            7-Zip                        7zip.7zip                  24.09       winget
            Git                           Git.Git                    2.46.0      winget
            """;

        var candidates = WinGetOutputParser.Parse(sample);

        Assert.Equal(2, candidates.Count);
        Assert.Equal("7zip.7zip", candidates[0].PackageManagerId);
        Assert.Equal("24.09", candidates[0].Version);
    }

    [Fact]
    public void ParsesOlderTableWithDifferentSpacing()
    {
        const string sample = """
            Name                Id                         Version
            --------------------------------------------------------
            VLC media player    VideoLAN.VLC                3.0.21
            """;

        var candidates = WinGetOutputParser.Parse(sample);

        Assert.Single(candidates);
        Assert.Equal("VideoLAN.VLC", candidates[0].PackageManagerId);
        Assert.Equal("3.0.21", candidates[0].Version);
    }

    [Fact]
    public void ParsesAvailableUpgradeVersionInsteadOfInstalledVersion()
    {
        const string sample = """
            Name                         Id                         Version      Available    Source
            -------------------------------------------------------------------------------------
            Contoso Tool                 Contoso.Tool               1.4.0        2.0.0        winget
            """;

        var candidates = WinGetOutputParser.Parse(sample);

        Assert.Single(candidates);
        Assert.Equal("2.0.0", candidates[0].Version);
        Assert.Equal("Contoso.Tool", candidates[0].PackageManagerId);
    }

    [Fact]
    public void ParsesMachineReadableRowsWhenAvailable()
    {
        const string sample = """
            [{"Name":"Contoso Tool","Id":"Contoso.Tool","Version":"2.0","Publisher":"Contoso"}]
            """;

        var candidates = WinGetOutputParser.Parse(sample);

        Assert.Single(candidates);
        Assert.Equal("Contoso.Tool", candidates[0].PackageManagerId);
        Assert.Equal("Contoso", candidates[0].Publisher);
    }
}
