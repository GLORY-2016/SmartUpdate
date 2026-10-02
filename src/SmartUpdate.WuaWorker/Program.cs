using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Installation;
using SmartUpdate.Engine.Matching;

if (!OperatingSystem.IsWindows())
{
    Console.Write(JsonSerializer.Serialize(Failure("Windows Update Agent is only available on Windows.")));
    return 0;
}

if (args.Length >= 2 && string.Equals(args[0], "install", StringComparison.OrdinalIgnoreCase))
{
    try
    {
        Console.Write(JsonSerializer.Serialize(Install(args[1])));
    }
    catch (Exception exception)
    {
        Console.Write(JsonSerializer.Serialize(new WindowsUpdateWorkerInstallResult(
            false, null, false,
            $"Windows Update installation failed: {exception.GetType().Name}: {exception.Message}")));
    }
    return 0;
}

try
{
    var request = JsonSerializer.Deserialize<DriverDiscoveryRequest>(Console.In.ReadToEnd())
        ?? throw new InvalidDataException("Invalid discovery request.");
    var result = Search(request);
    Console.Write(JsonSerializer.Serialize(result));
}
catch (Exception exception)
{
    Console.Write(JsonSerializer.Serialize(Failure(
        $"Windows Update Agent worker failed: {exception.GetType().Name}: {exception.Message}")));
}

return 0;

static MicrosoftProviderResult Failure(string message) =>
    new(DiscoverySourceStatus.SourceUnavailable, Array.Empty<DriverCandidate>(),
        new[] { message }, TimeSpan.Zero);

[SupportedOSPlatform("windows")]
static WindowsUpdateWorkerInstallResult Install(string updateId)
{
    if (string.IsNullOrWhiteSpace(updateId))
        throw new ArgumentException("Windows Update identity is required.", nameof(updateId));

    var sessionType = Type.GetTypeFromProgID("Microsoft.Update.Session")
        ?? throw new InvalidOperationException("Microsoft.Update.Session COM class is unavailable.");
    dynamic session = Activator.CreateInstance(sessionType)
        ?? throw new InvalidOperationException("Could not create Windows Update session.");
    dynamic searcher = session.CreateUpdateSearcher();
    dynamic searchResult = searcher.Search(
        "UpdateID='" + updateId.Replace("'", "''", StringComparison.Ordinal) + "' and IsInstalled=0");
    if ((int)searchResult.Updates.Count == 0)
        throw new InvalidOperationException("The requested Windows Update was not found or is already installed.");

    dynamic downloader = session.CreateUpdateDownloader();
    downloader.Updates = searchResult.Updates;
    dynamic downloadResult = downloader.Download();
    if (!IsSuccessful(downloadResult.ResultCode))
        throw new InvalidOperationException($"Windows Update download failed: {downloadResult.ResultCode}.");

    dynamic installer = session.CreateUpdateInstaller();
    installer.Updates = searchResult.Updates;
    dynamic installationResult = installer.Install();
    var rebootRequired = (bool)installationResult.RebootRequired;
    var succeeded = IsSuccessful(installationResult.ResultCode);
    return new WindowsUpdateWorkerInstallResult(
        succeeded, TryResultCode(installationResult.ResultCode), rebootRequired,
        succeeded
            ? $"WUA IUpdateInstaller completed; RebootRequired={rebootRequired}."
            : $"WUA IUpdateInstaller returned {installationResult.ResultCode}.");
}

static bool IsSuccessful(object resultCode)
{
    var value = resultCode?.ToString();
    return value is "2" or "3" ||
        string.Equals(value, "succeeded", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "succeededWithErrors", StringComparison.OrdinalIgnoreCase);
}

static int? TryResultCode(object resultCode) =>
    int.TryParse(resultCode?.ToString(), out var value) ? value : null;

[SupportedOSPlatform("windows")]
static MicrosoftProviderResult Search(DriverDiscoveryRequest request)
{
    var started = DateTimeOffset.UtcNow;
    var sessionType = Type.GetTypeFromProgID("Microsoft.Update.Session")
        ?? throw new InvalidOperationException("Microsoft.Update.Session COM class is unavailable.");
    dynamic session = Activator.CreateInstance(sessionType)
        ?? throw new InvalidOperationException("Could not create Windows Update session.");
    dynamic searcher = session.CreateUpdateSearcher();
    dynamic result = searcher.Search("IsInstalled=0 and Type='Driver'");
    var candidates = new List<DriverCandidate>();
    for (var index = 0; index < (int)result.Updates.Count; index++)
    {
        dynamic update = result.Updates.Item(index);
        var title = ReadString(() => update.Title);
        var updateId = ReadString(() => update.Identity.UpdateID);
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(updateId))
            continue;

        // These are the documented IWindowsDriverUpdate/IWindowsDriverUpdateEntry
        // properties. DriverVerVersion is not documented and is intentionally unused.
        var hardwareId = ReadString(() => update.DriverHardwareID);
        var normalizedHardwareId = string.IsNullOrWhiteSpace(hardwareId)
            ? Array.Empty<NormalizedHardwareId>()
            : new[] { InventoryNormalizer.ParseHardwareId(hardwareId) };
        var date = ReadString(() => update.DriverVerDate);
        var dateResult = InventoryNormalizer.NormalizeDriverDate(date);
        var candidate = new DriverCandidate("1.0", "wu:" + updateId,
            ReadString(() => update.DriverProvider),
            ReadString(() => update.DriverModel),
            null, null, null, dateResult.Normalized, dateResult.Kind,
            SignatureState.Unknown, WhqlState.Unknown,
            ReadString(() => update.DriverClass), null, request.Architecture,
            request.OsVersion, request.OsBuild, normalizedHardwareId,
            Array.Empty<NormalizedHardwareId>(), "OfficialMicrosoft")
        {
            SourceType = "OfficialMicrosoft",
            SourceIdentifier = updateId,
            SourceUrl = ReadUri(() => update.MoreInfoUrls.Item(0))
        };
        candidates.Add(candidate);
    }
    return new(candidates.Count == 0 ? DiscoverySourceStatus.NotFound : DiscoverySourceStatus.Found,
        candidates, Array.Empty<string>(), DateTimeOffset.UtcNow - started);
}

static string? ReadString(Func<object?> read)
{
    try { return read()?.ToString(); }
    catch (COMException) { return null; }
}

static Uri? ReadUri(Func<object?> read)
{
    var value = ReadString(read);
    return Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
           uri.Scheme is "https" or "http" ? uri : null;
}
