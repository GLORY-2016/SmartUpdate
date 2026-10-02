using SmartUpdate.Engine.Inventory;

namespace SmartUpdate.Engine.Matching;

public sealed class LocalInstalledDriverCandidateSource : IDriverCandidateSource
{
    private readonly IReadOnlyList<NormalizedDevice> _devices;

    public LocalInstalledDriverCandidateSource(IReadOnlyList<NormalizedDevice> devices) =>
        _devices = devices;

    public IReadOnlyList<DriverCandidate> GetCandidates(DeviceIdentity device) =>
        _devices
            .Where(candidate => candidate.Classification.Updateability == "Candidate" &&
                                candidate.Driver.Provider is not null)
            .Select(ToCandidate)
            .OrderBy(candidate => candidate.CandidateId, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static DriverCandidate ToCandidate(NormalizedDevice device) =>
        new("1.0", "local:" + device.DeviceInstanceId, device.Driver.Provider,
            device.Manufacturer, device.Driver.InfName, device.Driver.PackageIdentity,
            device.Driver.Version, device.Driver.NormalizedDate, device.Driver.DateKind,
            device.Driver.Signature, device.Driver.Whql, device.PnpClass, null, null, null, null,
            device.HardwareIds, device.CompatibleIds, "LocalInstalledDriverStore");
}
