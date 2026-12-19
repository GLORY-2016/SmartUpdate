using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Xml;
using System.Xml.Linq;
using SmartUpdate.Engine.Acquisition;
using SmartUpdate.Engine.Inventory;

namespace SmartUpdate.Engine.Discovery;

public sealed record ModelPack(string Model, string Target, string Reference, VendorPackage? Package);
public sealed record CatalogResult(string Summary, IReadOnlyList<ModelPack> Packs);

/// <summary>Model packs are deployment resources, never individual driver match evidence.</summary>
public sealed class ModelCatalog
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
        { MaxResponseContentBufferSize = 16 * 1024 * 1024 };
    private readonly Func<Uri, CancellationToken, Task<byte[]>> _load;
    private readonly TimeProvider _clock;
    private (string Key, DateTimeOffset Until, CatalogResult Value)? _cache;

    public ModelCatalog(Func<Uri, CancellationToken, Task<byte[]>>? load = null, TimeProvider? clock = null)
        => (_load, _clock) = (load ?? LoadAsync, clock ?? TimeProvider.System);

    public static string? Manufacturer(HardwareInfo pc)
    {
        var maker = pc.Manufacturer?.Trim().ToUpperInvariant();
        if (maker == "LENOVO") return "Lenovo";
        if (maker is "DELL INC." or "DELL" or "DELL COMPUTER CORPORATION") return "Dell";
        if (maker is "HP" or "HP INC." or "HEWLETT-PACKARD") return "HP";
        return null;
    }

    public async Task<CatalogResult> SearchAsync(SystemInventory inventory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pc = inventory.RawInventory.Hardware;
        var maker = Manufacturer(pc);
        var model = pc.Model?.Trim();
        var os = inventory.RawInventory.OperatingSystem;
        if (maker is null || string.IsNullOrWhiteSpace(model) ||
            !int.TryParse(os.Build, out var build) || build < 10240 ||
            RuntimeInformation.OSArchitecture != Architecture.X64 ||
            os.Caption?.Contains("Server", StringComparison.OrdinalIgnoreCase) == true)
            return new("No supported x64 PC catalog for this inventory. Use the vendor links.", []);
        var target = build >= 22000 ? "11" : "10";
        var key = $"{maker}|{model}|{build}";
        if (_cache is { } cache && cache.Key == key && cache.Until > _clock.GetUtcNow())
            return cache.Value with { Summary = cache.Value.Summary + " (cached for up to 15 minutes)" };
        var endpoint = new Uri(maker switch
        {
            "Lenovo" => "https://download.lenovo.com/cdrt/td/catalogv2.xml",
            "Dell" => "https://downloads.dell.com/catalog/DriverPackCatalog.cab",
            "HP" => "https://hpia.hpcloud.hp.com/downloads/driverpackcatalog/HPClientDriverPackCatalog.cab",
            _ => throw new InvalidOperationException()
        });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            var xml = await _load(endpoint, timeout.Token).ConfigureAwait(false);
            using var reader = XmlReader.Create(new MemoryStream(xml), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 48 * 1024 * 1024
            });
            var document = XDocument.Load(reader);
            var packs = Parse(document, maker, model, target).Distinct().Take(40).ToArray();
            timeout.Token.ThrowIfCancellationRequested();
            var result = new CatalogResult($"{maker} · {packs.Length} model packs for Windows {target}. Check the release before using a pack.", packs);
            _cache = (key, _clock.GetUtcNow().AddMinutes(15), result);
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return new($"{maker} catalog timed out. Retry when connected.", []); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or
            XmlException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { return new($"{maker} catalog unavailable: {ex.Message}", []); }
    }

    private static IEnumerable<ModelPack> Parse(XDocument doc, string maker, string model, string target)
    {
        static bool Same(string? a, string b) => string.Equals(a?.Trim(), b, StringComparison.OrdinalIgnoreCase);
        static string Field(XElement node, string name) =>
            (node.Attribute(name)?.Value ?? node.Element(name)?.Value ?? "").Trim();
        var nodeName = maker switch { "Lenovo" => "Model", "Dell" => "DriverPackage", _ => "ProductOSDriverPack" };
        var nodes = doc.Descendants().Where(e => e.Name.LocalName == nodeName).ToArray();
        if (nodes.Length == 0) throw new InvalidDataException("Unexpected catalog format.");
        foreach (var node in nodes)
        {
            if (maker == "Lenovo")
            {
                if (model.Length < 4 || !node.Descendants("Type").SelectMany(e => e.Value.Split(','))
                    .Any(t => Same(t, model[..4]))) continue;
                foreach (var item in node.Elements("SCCM").Where(e => Same(Field(e, "os"), "win" + target)))
                {
                    var name = Field(node, "name");
                    var release = $"Windows {target} · {Field(item, "version")}";
                    var digest = Field(item, "crc");
                    VendorPackage? package = null;
                    if (Uri.TryCreate(item.Value.Trim(), UriKind.Absolute, out var url) &&
                        url is { Scheme: "https", Host: "download.lenovo.com", IsDefaultPort: true } &&
                        url.AbsolutePath.StartsWith("/pccbbs/", StringComparison.OrdinalIgnoreCase) &&
                        url.AbsolutePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                        digest.Length == 64 && digest.All(Uri.IsHexDigit))
                        package = new($"{name} · {release}", url, digest);
                    var reference = url is { Scheme: "https", Host: "download.lenovo.com" }
                        ? Path.GetFileName(url.AbsolutePath) : "Unverified URL";
                    yield return new(name, release, $"{Field(item, "date")} {reference}".Trim(), package);
                }
            }
            else if (maker == "Dell")
            {
                if (Same(Field(node, "type"), "WinPE") ||
                    !node.Descendants().Any(e => e.Name.LocalName == "Model" && Same(Field(e, "name"), model)) ||
                    !node.Descendants().Any(e => e.Name.LocalName == "OperatingSystem" &&
                        Same(Field(e, "osCode"), "Windows" + target) &&
                        (Same(Field(e, "osArch"), "x64") || Same(Field(e, "osArch"), "amd64")))) continue;
                yield return new(model, $"Windows {target} x64", Field(node, "releaseID") + " " + Field(node, "dellVersion"), null);
            }
            else
            {
                var os = Field(node, "OSName");
                if (!Same(Field(node, "SystemName"), model) ||
                    !os.Contains("Windows " + target, StringComparison.OrdinalIgnoreCase) ||
                    os.Contains("32-bit", StringComparison.OrdinalIgnoreCase)) continue;
                yield return new(model, os, Field(node, "SoftPaqId"), null);
            }
        }
    }

    private static async Task<byte[]> LoadAsync(Uri endpoint, CancellationToken token)
    {
        var bytes = await Client.GetByteArrayAsync(endpoint, token).ConfigureAwait(false);
        if (bytes.Length > 16 * 1024 * 1024) throw new InvalidDataException("Catalog is too large.");
        if (endpoint.AbsolutePath.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) return bytes;
        var temp = Directory.CreateTempSubdirectory("SmartUpdateCatalog-");
        var cab = Path.Combine(temp.FullName, "pack.cab");
        var xml = Path.Combine(temp.FullName, "pack.xml");
        try
        {
            await File.WriteAllBytesAsync(cab, bytes, token).ConfigureAwait(false);
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "expand.exe"))
                { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = temp.FullName };
            start.ArgumentList.Add(cab);
            start.ArgumentList.Add(xml);
            using var process = Process.Start(start) ?? throw new IOException("Cannot read the catalog archive.");
            try { await process.WaitForExitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill();
                await process.WaitForExitAsync().ConfigureAwait(false);
                throw;
            }
            if (process.ExitCode != 0 || !File.Exists(xml) || new FileInfo(xml).Length > 48 * 1024 * 1024)
                throw new InvalidDataException("Invalid or oversized driver pack catalog.");
            return await File.ReadAllBytesAsync(xml, token).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(xml);
            File.Delete(cab);
            temp.Delete();
        }
    }
}
