using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Globalization;
using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Installation;
using SmartUpdate.Engine.Matching;

if (!OperatingSystem.IsWindows())
{
    Console.Write(JsonSerializer.Serialize(Failure("Windows Update Agent is only available on Windows.")));
    return 0;
}

if (args is ["--verify-package"])
{
    // No COM session, inventory, downloads or installs in the packaging check.
    Console.Write("SmartUpdate.Worker.Ready");
    return 0;
}

if (args is ["software-scan"])
{
    try
    {
        Console.Write(JsonSerializer.Serialize(SearchSoftware()));
    }
    catch (Exception exception)
    {
        Console.Write(JsonSerializer.Serialize(WindowsUpdateScan.Unavailable(
            $"Windows Update search failed (0x{exception.HResult:X8}). {exception.Message}")));
    }
    return 0;
}

if (args is ["download", _, _] || args.Length == 2 && string.Equals(args[0], "install", StringComparison.OrdinalIgnoreCase))
{
    try
    {
        int? revision = args[0] == "download" ? int.Parse(args[2], NumberStyles.None, CultureInfo.InvariantCulture) : null;
        if (revision is < 1) throw new ArgumentException("Invalid driver revision.");
        Console.Write(JsonSerializer.Serialize(ProcessDriver(args[1], revision)));
    }
    catch (Exception exception)
    {
        Console.Write(JsonSerializer.Serialize(new WindowsUpdateWorkerInstallResult(
            false, null, false,
            $"Windows Update operation failed: {exception.GetType().Name}: {exception.Message}")));
    }
    return 0;
}

if (args.Length != 0)
{
    Console.Error.Write("Unknown Windows Update worker request.");
    return 1;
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
static dynamic NewSession()
{
    var sessionType = Type.GetTypeFromProgID("Microsoft.Update.Session")
        ?? throw new InvalidOperationException("Microsoft.Update.Session COM class is unavailable.");
    dynamic session = Activator.CreateInstance(sessionType)
        ?? throw new InvalidOperationException("Could not create Windows Update session.");
    session.ClientApplicationID = "SmartUpdate";
    return session;
}

[SupportedOSPlatform("windows")]
static WindowsUpdateScan SearchSoftware()
{
    dynamic session = NewSession();
    dynamic searcher = session.CreateUpdateSearcher();
    dynamic result = searcher.Search("IsInstalled=0 and IsHidden=0 and Type='Software'");
    int code = (int)result.ResultCode;
    var offers = new List<WindowsUpdateOffer>();
    if (code != 2) return WindowsUpdateScan.FromSearch(code, offers);
    for (var index = 0; index < (int)result.Updates.Count; index++)
    {
        dynamic update = result.Updates.Item(index);
        if ((int)update.Type != 1 || (bool)update.IsHidden || (bool)update.IsInstalled)
            return WindowsUpdateScan.Unavailable("Windows Update returned inconsistent software update metadata.");
        var articles = new List<string>();
        dynamic kbIds = update.KBArticleIDs;
        for (var i = 0; i < (int)kbIds.Count; i++)
        {
            string kb = (string)kbIds.Item(i);
            if (!string.IsNullOrWhiteSpace(kb))
                articles.Add(kb.StartsWith("KB", StringComparison.OrdinalIgnoreCase) ? kb : "KB" + kb);
        }
        offers.Add(new WindowsUpdateOffer((string)update.Identity.UpdateID,
            (int)update.Identity.RevisionNumber, (string)update.Title,
            articles.Count == 0 ? null : string.Join(", ", articles), (long)update.MaxDownloadSize));
    }
    return WindowsUpdateScan.FromSearch(code, offers) with { RebootRequired = PendingRestart() };
}

[SupportedOSPlatform("windows")]
static bool? PendingRestart()
{
    try
    {
        var type = Type.GetTypeFromProgID("Microsoft.Update.SystemInfo");
        if (type is null) return null;
        dynamic? info = Activator.CreateInstance(type);
        return info is null ? null : (bool)info.RebootRequired;
    }
    catch (COMException) { return null; }
    catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return null; }
}

[SupportedOSPlatform("windows")]
static WindowsUpdateWorkerInstallResult ProcessDriver(string updateId, int? downloadRevision)
{
    if (!downloadRevision.HasValue && !new WindowsInstallationEnvironment().IsElevated)
        throw new InvalidOperationException("Driver installation requires administrator privileges.");
    if (!Guid.TryParseExact(updateId, "D", out var id) || id == Guid.Empty)
        throw new ArgumentException("A Windows Update driver GUID is required.", nameof(updateId));
    dynamic session = NewSession();
    dynamic searcher = session.CreateUpdateSearcher();
    string criteria = $"UpdateID='{id:D}' and IsInstalled=0 and IsHidden=0 and Type='Driver'";
    dynamic searchResult = searcher.Search(criteria);
    if ((int)searchResult.ResultCode != 2 || (int)searchResult.Updates.Count != 1)
        throw new InvalidOperationException("Windows Update could not confirm one applicable driver.");
    dynamic update = searchResult.Updates.Item(0);
    if (!Guid.TryParse((string)update.Identity.UpdateID, out Guid returnedId) || returnedId != id ||
        (int)update.Type != 2 || (bool)update.IsInstalled || (bool)update.IsHidden ||
        !(bool)update.EulaAccepted || (bool)update.InstallationBehavior.CanRequestUserInput ||
        string.IsNullOrWhiteSpace((string?)update.DriverHardwareID) ||
        string.IsNullOrWhiteSpace((string?)update.DriverClass) ||
        string.Equals((string?)update.DriverClass, "Firmware", StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Review this update manually in Windows Update.");
    int revision = (int)update.Identity.RevisionNumber;
    if (revision < 0 || downloadRevision.HasValue && revision != downloadRevision.Value)
        throw new InvalidOperationException("Windows Update returned an invalid revision.");
    string hardwareId = (string)update.DriverHardwareID;
    string driverClass = (string)update.DriverClass;
    var baseline = ResolveTarget(hardwareId, driverClass)
        ?? throw new InvalidOperationException("A unique physical device could not be confirmed. Review in Windows Update.");
    dynamic installer = session.CreateUpdateInstaller();
    if ((bool)installer.IsBusy || (bool)installer.RebootRequiredBeforeInstallation || PendingRestart() == true)
        throw new InvalidOperationException("Another installation or a pending restart blocks this driver.");

    dynamic downloader = session.CreateUpdateDownloader();
    downloader.Updates = searchResult.Updates;
    dynamic downloadResult = downloader.Download();
    dynamic downloaded = downloadResult.GetUpdateResult(0);
    if (!WindowsUpdateOutcome.Succeeded((int)downloadResult.ResultCode, (int)downloaded.ResultCode,
            (int)downloadResult.HResult, (int)downloaded.HResult))
        throw new InvalidOperationException($"Windows Update download incomplete (result {downloadResult.ResultCode}, 0x{(int)downloaded.HResult:X8}).");

    // A new revision published while downloading is a different transaction.
    dynamic refreshed = searcher.Search(criteria + " and RevisionNumber=" + revision.ToString(CultureInfo.InvariantCulture));
    if ((int)refreshed.ResultCode != 2 || (int)refreshed.Updates.Count != 1)
        throw new InvalidOperationException("The selected update was changed or withdrawn. Rescan before installing.");
    dynamic selected = refreshed.Updates.Item(0);
    if ((int)selected.Identity.RevisionNumber != revision ||
        !string.Equals((string)selected.Identity.UpdateID, id.ToString("D"), StringComparison.OrdinalIgnoreCase) ||
        !string.Equals((string)selected.DriverHardwareID, hardwareId, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals((string)selected.DriverClass, driverClass, StringComparison.OrdinalIgnoreCase) ||
        !(bool)selected.IsDownloaded || !(bool)selected.EulaAccepted || (bool)installer.IsBusy ||
        (bool)installer.RebootRequiredBeforeInstallation || PendingRestart() == true ||
        ResolveTarget(hardwareId, driverClass) != baseline)
        throw new InvalidOperationException("The downloaded driver could not be revalidated.");
    if (downloadRevision.HasValue)
        return new WindowsUpdateWorkerInstallResult(true, 2, false,
            "Driver downloaded to the Windows Update cache. Nothing was installed.");
    installer.Updates = refreshed.Updates;
    dynamic installationResult = installer.Install();
    dynamic installed = installationResult.GetUpdateResult(0);
    var rebootRequired = (bool)installationResult.RebootRequired || (bool)installed.RebootRequired;
    var succeeded = WindowsUpdateOutcome.Succeeded((int)installationResult.ResultCode, (int)installed.ResultCode,
        (int)installationResult.HResult, (int)installed.HResult);
    if (succeeded && !rebootRequired)
    {
        var after = ResolveTarget(hardwareId, driverClass);
        if (after is null || after.ProblemCode != 0 || after == baseline ||
            !string.Equals(after.InstanceId, baseline.InstanceId, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(after.DriverVersion))
            return new WindowsUpdateWorkerInstallResult(false, (int)installationResult.ResultCode, false,
                "Windows Update completed but the device change could not be verified. Rescan before retrying.");
    }
    return new WindowsUpdateWorkerInstallResult(
        succeeded, (int)installationResult.ResultCode, rebootRequired,
        succeeded
            ? $"WUA IUpdateInstaller completed; RebootRequired={rebootRequired}."
            : $"WUA install incomplete (result {installationResult.ResultCode}, item {installed.ResultCode}, 0x{(int)installed.HResult:X8}).");
}

[SupportedOSPlatform("windows")]
static WindowsDriverTarget? ResolveTarget(string hardwareId, string driverClass)
{
    var inventory = new WindowsInventoryCollector().CollectAsync().GetAwaiter().GetResult();
    return WindowsDriverTarget.Resolve(inventory.RawInventory.Devices, hardwareId, driverClass);
}

[SupportedOSPlatform("windows")]
static MicrosoftProviderResult Search(DriverDiscoveryRequest request)
{
    var started = DateTimeOffset.UtcNow;
    dynamic session = NewSession();
    dynamic searcher = session.CreateUpdateSearcher();
    dynamic result = searcher.Search("IsInstalled=0 and IsHidden=0 and Type='Driver'");
    if ((int)result.ResultCode != 2)
        return Failure($"Windows Update driver search did not complete (result {result.ResultCode}).");
    var candidates = new List<DriverCandidate>();
    var skipped = 0;
    for (var index = 0; index < (int)result.Updates.Count; index++)
    {
        dynamic update = result.Updates.Item(index);
        var title = ReadString(() => update.Title);
        var updateId = ReadString(() => update.Identity.UpdateID);
        if (!int.TryParse(ReadString(() => update.Identity.RevisionNumber), out int revision) ||
            string.IsNullOrWhiteSpace(title) || !Guid.TryParseExact(updateId, "D", out var id) ||
            id == Guid.Empty || revision < 0)
        {
            skipped++;
            continue;
        }

        // These are the documented IWindowsDriverUpdate/IWindowsDriverUpdateEntry
        // properties. DriverVerVersion is not documented and is intentionally unused.
        var hardwareIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddId(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && value.Length <= 512 && !value.Any(char.IsControl))
                hardwareIds.Add(value.Trim());
        }
        AddId(ReadString(() => update.DriverHardwareID));
        var driverClass = ReadString(() => update.DriverClass);
        if (int.TryParse(ReadString(() => update.WindowsDriverUpdateEntries.Count), out var count))
        {
            for (var i = 0; i < Math.Min(count, 128); i++)
            {
                var entryClass = ReadString(() => update.WindowsDriverUpdateEntries.Item(i).DriverClass);
                if (string.IsNullOrWhiteSpace(driverClass) ||
                    !string.Equals(entryClass, driverClass, StringComparison.OrdinalIgnoreCase)) continue;
                AddId(ReadString(() => update.WindowsDriverUpdateEntries.Item(i).DriverHardwareID));
            }
        }
        var normalizedHardwareId = hardwareIds.Select(idValue => InventoryNormalizer.ParseHardwareId(idValue)).ToArray();
        var date = ReadString(() => update.DriverVerDate);
        var dateResult = InventoryNormalizer.NormalizeDriverDate(date);
        var candidate = new DriverCandidate("1.0", "wu:" + updateId,
            ReadString(() => update.DriverProvider),
            ReadString(() => update.DriverManufacturer),
            null, null, null, dateResult.Normalized, dateResult.Kind,
            SignatureState.Unknown, WhqlState.Unknown,
            driverClass, null, request.Architecture,
            request.OsVersion, request.OsBuild, normalizedHardwareId,
            Array.Empty<NormalizedHardwareId>(), "OfficialMicrosoft")
        {
            SourceType = "OfficialMicrosoft",
            SourceIdentifier = updateId,
            UpdateRevision = revision,
            UpdateTitle = title,
            SourceUrl = ReadUri(() => (int)update.MoreInfoUrls.Count > 0 ? update.MoreInfoUrls.Item(0) : null)
        };
        candidates.Add(candidate);
    }
    if (candidates.Count == 0 && skipped != 0)
        return Failure("Windows Update returned incomplete driver information.");
    return new(candidates.Count == 0 ? DiscoverySourceStatus.NotFound : DiscoverySourceStatus.Found,
        candidates, skipped == 0 ? [] : [$"Skipped {skipped} incomplete driver offer(s)."],
        DateTimeOffset.UtcNow - started);
}

static string? ReadString(Func<object?> read)
{
    try
    {
        var item = read();
        return item is DateTime date ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : item?.ToString();
    }
    catch (COMException) { return null; }
    catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return null; }
}

static Uri? ReadUri(Func<object?> read)
{
    var value = ReadString(read);
    return Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
           uri.Scheme is "https" or "http" ? uri : null;
}
