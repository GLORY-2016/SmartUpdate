using System.Text.RegularExpressions;
using SmartUpdate.Engine.Decision;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;

namespace SmartUpdate.Engine.Discovery;

public enum DriverFindingStatus { Missing, Problem, Newer, OfficialOffer, NoOffer, Unavailable, Uncertain }

/// <summary>A diagnostic observation. It does not authorize downloading or installing a package.</summary>
public sealed record DriverFinding(
    NormalizedDevice Device,
    DriverFindingStatus Status,
    DriverCandidate? Candidate,
    string Evidence,
    string? HardwareId,
    Uri? CatalogUrl,
    Uri? SupportUrl,
    string? SupportName)
{
    public Uri? ComponentUrl { get; init; }
    public string? ComponentName { get; init; }
}

public static class DriverDiagnostics
{
    public static IReadOnlyList<DriverFinding> Analyze(SystemInventory inventory, DriverScanPipelineResult scan)
    {
        var evaluations = scan.Decisions.Evaluations.ToLookup(
            item => item.MatchResult.Device.DeviceInstanceId, StringComparer.OrdinalIgnoreCase);
        var available = scan.SourceResults.Any(result =>
            result.Status is DiscoverySourceStatus.Found or DiscoverySourceStatus.NotFound);
        var complete = available && scan.SourceResults.All(result =>
            result.Status is DiscoverySourceStatus.Found or DiscoverySourceStatus.NotFound);
        var offers = scan.SourceResults
            .Where(source => source.Status == DiscoverySourceStatus.Found &&
                source.SourceName == WindowsUpdateDriverDiscoverySource.Name)
            .SelectMany(source => source.Candidates).ToHashSet();
        var findings = new List<DriverFinding>();
        var hardware = inventory.RawInventory.Hardware;
        var computer = Lookup(hardware.Manufacturer);
        if (hardware.Manufacturer?.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase) == true &&
            hardware.Model?.StartsWith("Surface", StringComparison.OrdinalIgnoreCase) == true)
            computer = Lookup("Microsoft Surface");

        foreach (var device in inventory.NormalizedInventory.Devices)
        {
            if (device.Classification.Updateability != "Candidate" && device.Driver.ProblemCode is not > 0)
                continue;

            var matches = evaluations[device.DeviceInstanceId].Take(2).ToArray();
            var evaluation = matches.Length == 1 && !string.IsNullOrWhiteSpace(device.DeviceInstanceId)
                ? matches[0] : null;
            var (state, candidate, evidence) = Assess(device, evaluation, offers, available, complete);
            if (device.Driver.ProblemCode is > 0 and var code)
            {
                state = code == 28 ? DriverFindingStatus.Missing : DriverFindingStatus.Problem;
                var reason = code switch
                {
                    10 => "Device cannot start.",
                    14 => "A restart is required.",
                    22 => "Device is disabled.",
                    28 => "Driver is not installed.",
                    43 => "Windows stopped this device after it reported a problem.",
                    45 => "Device is disconnected.",
                    _ => "Windows reported a device problem."
                };
                evidence = $"Code {code}: {reason} {evidence}";
            }
            var id = device.HardwareIds.Select(h => h.Raw).FirstOrDefault(IsPublicHardwareId);
            var component = ComponentFor(device);
            var support = computer ?? component;
            if (support == component) component = null;
            findings.Add(new DriverFinding(device, state, candidate, evidence, id,
                id is null ? null : CatalogSearch(id), support?.Url, support?.Name)
            {
                ComponentUrl = component?.Url,
                ComponentName = component?.Name
            });
        }
        return findings;
    }

    private static (DriverFindingStatus, DriverCandidate?, string) Assess(NormalizedDevice device,
        DriverUpdateEvaluation? evaluation, HashSet<DriverCandidate> offers, bool available, bool complete)
    {
        if (evaluation is null || !device.HardwareIds.Any(id => !string.IsNullOrWhiteSpace(id.Raw)))
            return (DriverFindingStatus.Uncertain, null, "A unique device and hardware ID could not be verified.");
        if (!available)
            return (DriverFindingStatus.Unavailable, null, "No driver source completed the search.");

        // Never turn a shared vendor name, PCI family, or compatible class into
        // an offer for a specific device. Enforce the matching engine's gate.
        var exact = evaluation.Decisions.Where(item =>
            item.MatchCategory == MatchCategory.ExactMatch &&
            item.Compatibility == CompatibilityStatus.Compatible &&
            item.Candidate.Signature != SignatureState.Unsigned).ToArray();
        var newer = exact.FirstOrDefault(item =>
            item.EligibleForUpdateConsideration && item.VersionRelationship == VersionRelationship.NewerVersion &&
            !string.IsNullOrWhiteSpace(device.Driver.Provider) &&
            string.Equals(item.Candidate.Provider?.Trim(), device.Driver.Provider.Trim(), StringComparison.OrdinalIgnoreCase));
        if (newer is not null)
            return (DriverFindingStatus.Newer, newer.Candidate,
                "Exact hardware ID and same provider. The offered driver version is newer.");
        var offer = exact.FirstOrDefault(item =>
            item.VersionRelationship is not (VersionRelationship.SameVersion or VersionRelationship.OlderVersion) &&
            item.Candidate.SourceType == "OfficialMicrosoft" && offers.Contains(item.Candidate) &&
            Guid.TryParse(item.Candidate.SourceIdentifier, out var updateId) && updateId != Guid.Empty);
        if (offer is not null)
            return (DriverFindingStatus.OfficialOffer, offer.Candidate,
                "Windows Update offers an exact hardware ID match. A newer version could not be confirmed.");
        if (!complete || evaluation.Decisions.Any(item =>
                (item.Compatibility == CompatibilityStatus.Compatible &&
                 item.VersionRelationship is VersionRelationship.Unknown or VersionRelationship.NewerVersion) ||
                (item.Compatibility == CompatibilityStatus.Unknown &&
                 (string.IsNullOrWhiteSpace(item.Candidate.PnpClass) ||
                  string.IsNullOrWhiteSpace(device.PnpClass) ||
                  string.Equals(device.PnpClass, item.Candidate.PnpClass, StringComparison.OrdinalIgnoreCase)))))
            return (DriverFindingStatus.Uncertain, null, "The search or compatibility evidence was incomplete.");
        return (DriverFindingStatus.NoOffer, null, "No matching upgrade was offered by the sources checked.");
    }

    // Only product-level IDs can be sent to the Catalog on a user's click.
    // Never send a Windows instance path, serial number or Bluetooth address.
    private const string Catalog = "https://www.catalog.update.microsoft.com/Search.aspx?q=";
    private static Uri CatalogSearch(string hardwareId) => new(Catalog + Uri.EscapeDataString(hardwareId));
    private static bool IsPublicHardwareId(string value) =>
        value.Length is > 0 and <= 200 && Regex.IsMatch(value,
            @"\A(?:(?:PCI|HDAUDIO|INTELAUDIO)\\(?:FUNC_[0-9A-F]{2}&)?VEN_[0-9A-F]{4}&DEV_[0-9A-F]{4}|(?:HID|USB)\\VID_[0-9A-F]{4}&PID_[0-9A-F]{4})(?:&(?:REV|SUBSYS|CC|MI|COL)_?[0-9A-F]{1,8})*\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // Links are for manual review. Hardware metadata can select a portal but
    // can never define a hostname, a path, or an executable.
    private sealed record Portal(string Name, Uri Url, params string[] Aliases);
    private static readonly Portal[] Portals =
    [
        new("Dell", new("https://www.dell.com/support/home/en-us?app=drivers"), "Alienware"),
        new("HP", new("https://support.hp.com/us-en/drivers"), "Hewlett-Packard", "Hewlett Packard"),
        new("Lenovo", new("https://pcsupport.lenovo.com/")),
        new("ASUS", new("https://www.asus.com/support/download-center/"), "ASUSTeK"),
        new("Acer", new("https://www.acer.com/us-en/support/drivers-and-manuals")),
        new("MSI", new("https://www.msi.com/support/download"), "Micro-Star"),
        new("Gigabyte", new("https://www.gigabyte.com/Support")),
        new("Microsoft Surface", new("https://support.microsoft.com/en-us/surface/drivers-firmware/download-drivers-and-firmware-for-surface")),
        new("Realtek", new("https://www.realtek.com/Download/Index?lang=en")),
        new("Logitech", new("https://support.logi.com/hc/en-us")),
        new("Intel", new("https://www.intel.com/content/www/us/en/download-center/home.html")),
        new("AMD", new("https://www.amd.com/en/support/download/drivers.html"), "Advanced Micro Devices"),
        new("NVIDIA", new("https://www.nvidia.com/en-us/drivers/"))
    ];

    private static Portal? ComponentFor(NormalizedDevice device)
    {
        var id = device.HardwareIds.FirstOrDefault(id => id.VendorId is not null);
        var component = (id?.Bus, id?.VendorId) switch
        {
            ("PCI", "8086") or ("USB", "8087") => "Intel",
            ("PCI", "1002" or "1022") => "AMD",
            ("PCI", "10DE") => "NVIDIA",
            ("PCI" or "HDAUDIO" or "INTELAUDIO", "10EC") or ("USB" or "HID", "0BDA") => "Realtek",
            ("USB" or "HID", "046D") => "Logitech",
            _ => device.Manufacturer
        };
        return Lookup(component) ?? Lookup(device.Driver.Provider);
    }

    private static Portal? Lookup(string? manufacturer) => string.IsNullOrWhiteSpace(manufacturer) ? null :
        Portals.FirstOrDefault(portal => portal.Aliases.Prepend(portal.Name).Any(name =>
            manufacturer.Trim().Equals(name, StringComparison.OrdinalIgnoreCase) ||
            manufacturer.Trim().StartsWith(name + " ", StringComparison.OrdinalIgnoreCase)));

    public static bool IsSupportLink(Uri? url)
    {
        if (url is not { IsAbsoluteUri: true } || url.Scheme != Uri.UriSchemeHttps ||
            url.UserInfo.Length != 0 || !url.IsDefaultPort || url.Fragment.Length != 0)
            return false;
        if (Portals.Any(portal => portal.Url.AbsoluteUri == url.OriginalString)) return true;
        if (!url.OriginalString.StartsWith(Catalog, StringComparison.Ordinal) || url.OriginalString.Length > 700)
            return false;
        var id = Uri.UnescapeDataString(url.OriginalString[Catalog.Length..]);
        return IsPublicHardwareId(id) && CatalogSearch(id).OriginalString == url.OriginalString;
    }
}
