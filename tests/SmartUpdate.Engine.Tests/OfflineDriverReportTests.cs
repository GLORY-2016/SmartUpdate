using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Reports;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class OfflineDriverReportTests
{
    private const string ProductId = @"PCI\VEN_8086&DEV_15F3";

    [Fact]
    public async Task ReportContainsOfficialLinksAndPublicIdsButNoInstancePathsOrAppInventory()
    {
        var inventory = Example();
        // No providers — simulate a machine with a missing network driver, entirely offline.
        var scan = await new DriverScanPipeline([]).RunAsync(inventory);
        var findings = DriverDiagnostics.Analyze(inventory, scan);
        var report = OfflineDriverReport.Render(inventory, findings, "en");

        Assert.Contains("https://www.dell.com/support/", report);
        Assert.Contains("https://www.intel.com/", report);
        Assert.Contains("https://www.catalog.update.microsoft.com/Search.aspx?q=PCI%5CVEN_8086%26DEV_15F3", report);
        Assert.Contains(@"PCI\VEN_8086&amp;DEV_15F3", report);
        Assert.Contains("Missing driver", report);
        Assert.Contains("Network &lt;script&gt; &amp; test", report);
        Assert.Contains("Laptop &amp; tablet", report);
        Assert.Contains("default-src 'none'", report);
        Assert.DoesNotContain("<script", report);
        Assert.DoesNotContain("PRIVATE", report);
    }

    [Fact]
    public async Task RejectsFabricatedUrlsAndPrivateOrMismatchedSearchIds()
    {
        var inventory = Example();
        var scan = await new DriverScanPipeline([]).RunAsync(inventory);
        var finding = Assert.Single(DriverDiagnostics.Analyze(inventory, scan)) with { ComponentUrl = new Uri("https://example.org/") };
        DriverFinding[] rows =
        [
            finding with { SupportUrl = new Uri("https://www.dell.com.example.org/"), HardwareId = ProductId + @"\PRIVATE" },
            finding with { SupportUrl = new Uri("javascript:alert(1)"), CatalogUrl = new Uri("https://example.org/") },
            finding with { SupportUrl = new Uri("http://www.dell.com/"), HardwareId = @"USB\VID_1234&PID_5678" }
        ];

        var report = OfflineDriverReport.Render(inventory, rows, "en");
        Assert.DoesNotContain("href=", report);
        Assert.DoesNotContain("PRIVATE", report);
        Assert.DoesNotContain("javascript:", report);
    }

    [Theory]
    [InlineData("ar-TN", "ar", "rtl", "تقرير التعريفات")]
    [InlineData("fr-FR", "fr", "ltr", "Rapport de pilotes")]
    [InlineData("invalid", "en", "ltr", "Offline driver report")]
    public void EmptyReportUsesSelectedLanguageOrSafeFallback(string language, string code, string direction, string title)
    {
        var report = OfflineDriverReport.Render(Example(), [], language);
        Assert.Contains($"<html lang=\"{code}\" dir=\"{direction}\">", report);
        Assert.Contains(title, report);
        Assert.DoesNotContain("<article>", report);
    }

    [Fact]
    public async Task NetworkProblemsComeFirstAndPersonalBluetoothNamesAreExcluded()
    {
        var inventory = Example();
        var scan = await new DriverScanPipeline([]).RunAsync(inventory);
        var missing = Assert.Single(DriverDiagnostics.Analyze(inventory, scan));
        var peripheral = missing with
        {
            Device = missing.Device with { PnpClass = "Bluetooth", Name = "PRIVATE phone" },
            Status = DriverFindingStatus.Unavailable,
            Evidence = "PRIVATE evidence",
            HardwareId = null, CatalogUrl = null, SupportUrl = null
        };
        var report = OfflineDriverReport.Render(inventory, [peripheral, missing], "en");

        Assert.Contains("Source unavailable", report);
        Assert.True(report.IndexOf("Missing driver", StringComparison.Ordinal) <
            report.IndexOf("Source unavailable", StringComparison.Ordinal));
        Assert.DoesNotContain("PRIVATE", report);
    }

    private static SystemInventory Example() => new InventoryNormalizer().Normalize(
        new OperatingSystemInfo("Windows", "10.0", "26200", "x64", null, "PRIVATE Windows serial"),
        new HardwareInfo("Dell Inc.", "Laptop & tablet", null, null, null, null, null),
        [new RawDevice("Network <script> & test", "Net", "Intel", ProductId + @"\PRIVATE",
            [ProductId], [], null, null, null, null, null, null, null, "Error", 28, null, "Test")],
        [new RawApplication("PRIVATE app", "Vendor", "2.0", @"C:\Users\PRIVATE", null, "64-bit",
            "x64", null, null, "Registry", "PRIVATE key", "PRIVATE app")], DateTimeOffset.UnixEpoch);
}
