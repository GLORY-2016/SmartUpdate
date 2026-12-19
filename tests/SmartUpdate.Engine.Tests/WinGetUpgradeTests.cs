using SmartUpdate.Engine.Applications;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class WinGetUpgradeTests
{
    private const string Preview = """
        Name                 Id                  Version     Available    Source
        --------------------------------------------------------------------------
        Example Utility      Example.Utility     1.0.0       2.0.0        winget
        """;
    private const string After = """
        Name                 Id                  Version     Source
        ----------------------------------------------------------
        Example Utility      Example.Utility     2.0.0       winget
        """;

    private static ApplicationCandidate Offer => Assert.Single(WinGetOutputParser.ParsePreview(Preview));

    [Fact]
    public async Task UpgradeRequiresExplicitConfirmationAndNeverRunsOnCancellation()
    {
        var engine = new WinGetUpgrade((_, _) => throw new InvalidOperationException("No process expected"));
        Assert.Equal(UpgradeOutcome.Blocked, (await engine.RunAsync(Offer, false, null, default)).Outcome);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            engine.RunAsync(Offer, true, null, new CancellationToken(true)));
    }

    [Theory]
    [InlineData(null, "2.0")]
    [InlineData("1.0", "1.0")]
    [InlineData("3.0", "2.0")]
    [InlineData("1.0", "--all")]
    [InlineData("1.0", "2.0-beta")]
    public void UnsafeOrUncertainOffersHaveNoUpdateAction(string? installed, string target)
    {
        Assert.False(WinGetUpgrade.IsEligible(Offer with { ReportedInstalledVersion = installed, Version = target }));
    }

    [Fact]
    public async Task RunsOnePinnedUpdateBetweenTwoExactReadOnlyChecks()
    {
        var calls = new List<string>();
        var result = await new WinGetUpgrade((args, _) =>
        {
            calls.Add(string.Join(" ", args));
            return Task.FromResult(calls.Count switch { 1 => Preview, 2 => "Done", _ => After });
        }).RunAsync(Offer, true, null, default);
        Assert.Equal(UpgradeOutcome.Verified, result.Outcome);
        Assert.Equal(new[] { "list --id Example.Utility --exact",
            "upgrade --id Example.Utility --exact --version 2.0.0", "list --id Example.Utility --exact" }, calls);
    }

    [Theory]
    [InlineData("Example.Utility", "Example.Other01")]
    [InlineData("1.0.0", "1.1.0")]
    [InlineData("2.0.0", "2.0.1")]
    [InlineData("Example Utility", "Another Product")]
    public async Task RecheckMismatchPreventsAnUpdate(string oldValue, string replacement)
    {
        var updater = new WinGetUpgrade((args, _) =>
        {
            Assert.Equal("list", args[0]);
            return Task.FromResult(Preview.Replace(oldValue, replacement));
        });
        Assert.Equal(UpgradeOutcome.Blocked, (await updater.RunAsync(Offer, true, null, default)).Outcome);
    }

    [Fact]
    public async Task LateStopDoesNotInterruptAnInstallerAndUnchangedVersionIsNotSuccess()
    {
        using var token = new CancellationTokenSource();
        var calls = 0;
        var result = await new WinGetUpgrade((args, ct) =>
        {
            calls++;
            if (args[0] == "upgrade") token.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(Preview);
        }).RunAsync(Offer, true, null, token.Token);
        Assert.Equal(3, calls);
        Assert.Equal(UpgradeOutcome.Unverified, result.Outcome);
    }

    [Fact]
    public void MalformedAndAmbiguousResponsesCannotBeInterpretedAsCleanOrInstallable()
    {
        Assert.Throws<IOException>(() => WinGetOutputParser.ParsePreview("failed to resolve source"));
        Assert.Throws<IOException>(() => WinGetOutputParser.ParsePreview(After));
        var duplicates = Preview + "\n" + Preview.Split('\n').Last();
        Assert.False(WinGetUpgrade.IsEligible(Assert.Single(WinGetOutputParser.ParsePreview(duplicates))));
        Assert.Empty(WinGetOutputParser.ParsePreview("No available upgrade found."));
    }
}
