using SmartUpdate.Engine.Inventory;

namespace SmartUpdate.Engine.Matching;

public sealed class DriverMatchingEngine
{
    public const string ContractVersion = "1.0";
    public static readonly IReadOnlyDictionary<string, int> Weights =
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["ExactHardwareId"] = 50, ["HardwareIdWithoutRevision"] = 42,
            ["VendorDeviceSubsystem"] = 38, ["VendorDevice"] = 30,
            ["CompatibleId"] = 22, ["Manufacturer"] = 10,
            ["DeviceClass"] = 8, ["Architecture"] = 10, ["OperatingSystem"] = 10,
            ["Signed"] = 5, ["Whql"] = 3
        };

    private readonly IDriverCandidateSource _source;

    public DriverMatchingEngine(IDriverCandidateSource source) => _source = source;

    public DriverMatchingReport Match(NormalizedInventory inventory, OperatingSystemInfo operatingSystem)
    {
        var results = inventory.Devices
            .Where(device => device.Classification.Updateability == "Candidate")
            .Select(device => MatchDevice(device, operatingSystem))
            .ToArray();
        var matches = results.SelectMany(result => result.Candidates).ToArray();
        return new DriverMatchingReport(results.Length, matches.Length,
            matches.Count(m => m.Category == MatchCategory.ExactMatch),
            matches.Count(m => m.Category == MatchCategory.StrongMatch),
            matches.Count(m => m.Category == MatchCategory.CompatibleMatch),
            matches.Count(m => m.Category == MatchCategory.WeakMatch),
            matches.Count(m => m.Category == MatchCategory.Incompatible),
            results.Count(result => result.BestMatch is null), results);
    }

    public DriverMatchResult MatchDevice(NormalizedDevice device, OperatingSystemInfo os)
    {
        var identity = new DeviceIdentity(device.DeviceInstanceId, device.Name, device.Manufacturer,
            device.PnpClass, device.HardwareIds, device.CompatibleIds,
            os.Architecture ?? string.Empty, os.Version, os.Build)
        {
            Importance = device.Importance
        };
        var installed = new InstalledDriver(ToInstalledCandidate(device));
        var matches = _source.GetCandidates(identity)
            .Select(candidate => Evaluate(identity, candidate))
            .OrderByDescending(match => match.Compatibility == CompatibilityStatus.Compatible)
            .ThenByDescending(match => match.Score)
            .ThenBy(match => match.CandidateId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var best = matches.FirstOrDefault(match => match.Compatibility == CompatibilityStatus.Compatible &&
                                                    match.Category != MatchCategory.Unknown);
        return new DriverMatchResult(ContractVersion, identity, installed, matches, best,
            best is null ? "No sufficiently reliable driver match" : null);
    }

    public DriverMatchResult MatchDevice(
        NormalizedDevice device, OperatingSystemInfo os, IReadOnlyList<DriverCandidate> candidates)
    {
        var identity = new DeviceIdentity(device.DeviceInstanceId, device.Name, device.Manufacturer,
            device.PnpClass, device.HardwareIds, device.CompatibleIds,
            os.Architecture ?? string.Empty, os.Version, os.Build)
        {
            Importance = device.Importance
        };
        var installed = new InstalledDriver(ToInstalledCandidate(device));
        var matches = candidates
            .Select(candidate => Evaluate(identity, candidate))
            .OrderByDescending(match => match.Compatibility == CompatibilityStatus.Compatible)
            .ThenByDescending(match => match.Score)
            .ThenBy(match => match.CandidateId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var best = matches.FirstOrDefault(match => match.Compatibility == CompatibilityStatus.Compatible &&
                                                    match.Category != MatchCategory.Unknown);
        return new DriverMatchResult(ContractVersion, identity, installed, matches, best,
            best is null ? "No sufficiently reliable driver match" : null);
    }

    public static DriverMatch Evaluate(DeviceIdentity device, DriverCandidate candidate)
    {
        var reasons = new List<MatchReason>();
        var hardware = CompareHardware(device.HardwareIds, candidate.HardwareIds);
        if (hardware is null)
        {
            hardware = CompareHardware(device.CompatibleIds, candidate.HardwareIds);
            if (hardware is not null)
                hardware = ("CompatibleId", Weights["CompatibleId"], "Candidate matches a compatible ID.");
        }
        if (hardware is null && device.HardwareIds.Count == 0)
            hardware = CompareManufacturer(device, candidate);
        if (hardware is null)
            return candidate.HardwareIds.Count == 0
                ? Unknown(device, candidate, "Candidate has no hardware identity metadata.")
                : Incompatible(device, candidate, "No hardware identity match.");

        reasons.Add(Reason(hardware.Value.Rule, "Match", hardware.Value.Weight, hardware.Value.Explanation));
        var incompatible = false;
        if (!CompatibleValue(device.Architecture, candidate.Architecture))
        {
            reasons.Add(Reason("Architecture", "Mismatch", -100, "Candidate architecture is incompatible."));
            incompatible = true;
        }
        else if (!string.IsNullOrWhiteSpace(candidate.Architecture))
            reasons.Add(Reason("Architecture", "Compatible", Weights["Architecture"], "Architecture is compatible."));
        if (!CompatibleOs(device.WindowsVersion, device.WindowsBuild, candidate.OsVersion, candidate.OsBuild))
        {
            reasons.Add(Reason("OperatingSystem", "Mismatch", -100, "Candidate does not target this Windows version/build."));
            incompatible = true;
        }
        else if (!string.IsNullOrWhiteSpace(candidate.OsVersion))
            reasons.Add(Reason("OperatingSystem", "Compatible", Weights["OperatingSystem"], "Windows target is compatible."));
        AddOptionalReasons(device, candidate, reasons);
        var score = Math.Max(0, reasons.Sum(reason => reason.Weight));
        var category = incompatible ? MatchCategory.Incompatible : CategoryFor(hardware.Value.Rule);
        var compatibility = incompatible ? CompatibilityStatus.Incompatible : CompatibilityStatus.Compatible;
        var confidence = Confidence(category, reasons);
        return new DriverMatch(ContractVersion, candidate.CandidateId, category, compatibility,
            score, confidence, reasons, candidate, string.Join(" ", reasons.Where(r => r.Result is "Match" or "Compatible").Select(r => r.Explanation)));
    }

    public static bool TryParseVersion(string? value, out Version version) =>
        Version.TryParse(value?.Trim(), out version!);

    private static DriverMatch Incompatible(DeviceIdentity device, DriverCandidate candidate, string explanation) =>
        new(ContractVersion, candidate.CandidateId, MatchCategory.Incompatible,
            CompatibilityStatus.Incompatible, 0, 0.05,
            new[] { Reason("HardwareIdentity", "Mismatch", -100, explanation) }, candidate, explanation);

    private static DriverMatch Unknown(DeviceIdentity device, DriverCandidate candidate, string explanation) =>
        new(ContractVersion, candidate.CandidateId, MatchCategory.Unknown,
            CompatibilityStatus.Unknown, 0, 0.15,
            new[] { Reason("HardwareIdentity", "Unknown", 0, explanation) }, candidate, explanation);

    private static (string Rule, int Weight, string Explanation)? CompareHardware(
        IReadOnlyList<NormalizedHardwareId> deviceIds, IReadOnlyList<NormalizedHardwareId> candidateIds)
    {
        foreach (var device in deviceIds)
        foreach (var candidate in candidateIds)
        {
            if (!string.IsNullOrWhiteSpace(device.Raw) &&
                string.Equals(device.Raw, candidate.Raw, StringComparison.OrdinalIgnoreCase))
                return ("ExactHardwareId", Weights["ExactHardwareId"], "Exact Hardware ID match.");
        }

        // Check the entire ID list for a literal match first. Windows lists
        // specific IDs before shorter ones. PCI fallback rules are unsafe for
        // USB composite interfaces or devices on different buses.
        foreach (var device in deviceIds)
        foreach (var candidate in candidateIds)
        {
            if (device.Bus != "PCI" || candidate.Bus != "PCI")
                continue;
            if (Same(device, candidate, true, true, true, false))
            {
                var hasRevision = !string.IsNullOrWhiteSpace(device.Revision) ||
                                  !string.IsNullOrWhiteSpace(candidate.Revision);
                return hasRevision
                    ? ("HardwareIdWithoutRevision", Weights["HardwareIdWithoutRevision"], "Hardware ID matches without revision.")
                    : ("VendorDeviceSubsystem", Weights["VendorDeviceSubsystem"], "Vendor, device, and subsystem match.");
            }
            if (Same(device, candidate, true, true, false, false))
                return ("VendorDevice", Weights["VendorDevice"], "Vendor and device match.");
        }
        return null;
    }

    private static (string Rule, int Weight, string Explanation)? CompareManufacturer(DeviceIdentity device, DriverCandidate candidate) =>
        !string.IsNullOrWhiteSpace(device.Manufacturer) &&
        string.Equals(device.Manufacturer, candidate.Manufacturer, StringComparison.OrdinalIgnoreCase)
            ? ("Manufacturer", Weights["Manufacturer"], "Manufacturer matches.")
            : null;

    private static bool Same(NormalizedHardwareId a, NormalizedHardwareId b,
        bool vendor, bool device, bool subsystem, bool includeRevision) =>
        (!vendor || Equal(a.VendorId, b.VendorId)) &&
        (!device || Equal(a.DeviceId, b.DeviceId)) &&
        (!subsystem || Equal(a.SubsystemId, b.SubsystemId)) &&
        (!includeRevision || Equal(a.Revision, b.Revision));

    private static void AddOptionalReasons(DeviceIdentity device, DriverCandidate candidate, ICollection<MatchReason> reasons)
    {
        if (!string.IsNullOrWhiteSpace(device.Manufacturer) &&
            string.Equals(device.Manufacturer, candidate.Manufacturer, StringComparison.OrdinalIgnoreCase))
            reasons.Add(Reason("Manufacturer", "Match", Weights["Manufacturer"], "Manufacturer matches."));
        if (!string.IsNullOrWhiteSpace(device.PnpClass) &&
            string.Equals(device.PnpClass, candidate.PnpClass, StringComparison.OrdinalIgnoreCase))
            reasons.Add(Reason("DeviceClass", "Match", Weights["DeviceClass"], "Device class matches."));
        if (candidate.Signature == SignatureState.Signed)
            reasons.Add(Reason("Signed", "Match", Weights["Signed"], "Candidate is digitally signed."));
        if (candidate.Whql == WhqlState.Whql)
            reasons.Add(Reason("Whql", "Match", Weights["Whql"], "Candidate is WHQL."));
        if (TryParseVersion(candidate.Version, out _))
            reasons.Add(Reason("Version", "Parsed", 1, "Driver version was parsed numerically as secondary evidence only."));
        if (candidate.DateKind == DriverDateKind.LegacyDefault)
            reasons.Add(Reason("DriverDate", "Ignored", 0, "Legacy default driver date is not used for ranking."));
    }

    private static bool CompatibleValue(string? current, string? candidate) =>
        string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(current) ||
        current.Contains(candidate, StringComparison.OrdinalIgnoreCase) ||
        candidate.Contains(current, StringComparison.OrdinalIgnoreCase);

    private static bool CompatibleOs(string? version, string? build, string? candidateVersion, string? candidateBuild) =>
        (string.IsNullOrWhiteSpace(candidateVersion) || string.IsNullOrWhiteSpace(version) ||
         version.StartsWith(candidateVersion, StringComparison.OrdinalIgnoreCase) ||
         candidateVersion.StartsWith(version, StringComparison.OrdinalIgnoreCase)) &&
        (string.IsNullOrWhiteSpace(candidateBuild) || string.IsNullOrWhiteSpace(build) ||
         string.Equals(candidateBuild, build, StringComparison.OrdinalIgnoreCase));

    private static MatchCategory CategoryFor(string rule) => rule switch
    {
        "ExactHardwareId" => MatchCategory.ExactMatch,
        "HardwareIdWithoutRevision" or "VendorDeviceSubsystem" => MatchCategory.StrongMatch,
        "VendorDevice" or "CompatibleId" => MatchCategory.CompatibleMatch,
        "Manufacturer" => MatchCategory.WeakMatch,
        _ => MatchCategory.Unknown
    };

    private static double Confidence(MatchCategory category, IReadOnlyList<MatchReason> reasons) =>
        Math.Clamp((category switch
        {
            MatchCategory.ExactMatch => 0.98, MatchCategory.StrongMatch => 0.92,
            MatchCategory.CompatibleMatch => 0.78, MatchCategory.WeakMatch => 0.55, _ => 0.05
        }) + (reasons.Any(r => r.Rule == "Signed") ? 0.01 : 0), 0, 1);

    private static MatchReason Reason(string rule, string result, int weight, string explanation) =>
        new(rule, result, weight, explanation);

    private static bool Equal(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static DriverCandidate ToInstalledCandidate(NormalizedDevice device) =>
        new("1.0", "installed:" + device.DeviceInstanceId, device.Driver.Provider, device.Manufacturer,
            device.Driver.InfName, device.Driver.PackageIdentity, device.Driver.Version,
            device.Driver.NormalizedDate, device.Driver.DateKind, device.Driver.Signature, device.Driver.Whql,
            device.PnpClass, null, null, null, null, device.HardwareIds, device.CompatibleIds, "Installed");
}
