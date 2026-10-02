using SmartUpdate.Engine.Matching;
using SmartUpdate.Engine.Inventory;

namespace SmartUpdate.Engine.Discovery;

public enum DiscoveryStatus { Found, NotFound, Partial, SourceUnavailable, InvalidRequest, Unknown }
public enum DiscoverySourceStatus { Found, NotFound, SourceUnavailable, Timeout, NetworkError, InvalidResponse, Cancelled }

public sealed record DriverDiscoveryRequest(
    DeviceIdentity Device,
    IReadOnlyList<NormalizedHardwareId> HardwareIds,
    IReadOnlyList<NormalizedHardwareId> CompatibleIds,
    string? VendorId, string? DeviceId, string? SubsystemId, string? Revision,
    string? PnpClass, string? Manufacturer, string? Architecture,
    string? OsVersion, string? OsBuild)
{
    public static DriverDiscoveryRequest From(DeviceIdentity device) =>
        new(device, device.HardwareIds, device.CompatibleIds,
            device.HardwareIds.Select(id => id.VendorId).FirstOrDefault(id => id is not null),
            device.HardwareIds.Select(id => id.DeviceId).FirstOrDefault(id => id is not null),
            device.HardwareIds.Select(id => id.SubsystemId).FirstOrDefault(id => id is not null),
            device.HardwareIds.Select(id => id.Revision).FirstOrDefault(id => id is not null),
            device.PnpClass, device.Manufacturer, device.Architecture,
            device.WindowsVersion, device.WindowsBuild);
}

public sealed record DriverDiscoverySourceResult(
    string SourceName, DiscoverySourceStatus Status,
    IReadOnlyList<DriverCandidate> Candidates,
    IReadOnlyList<string> Warnings,
    TimeSpan Duration);

public sealed record DriverDiscoveryResult(
    string ContractVersion, DeviceIdentity Device, DiscoveryStatus Status,
    IReadOnlyList<string> SourcesQueried, IReadOnlyList<DriverCandidate> Candidates,
    IReadOnlyList<DriverDiscoverySourceResult> SourceResults,
    IReadOnlyList<string> Warnings, DateTimeOffset CompletedAtUtc);

public interface IDriverDiscoverySource
{
    string SourceName { get; }
    Task<DriverDiscoverySourceResult> DiscoverAsync(
        DriverDiscoveryRequest request, CancellationToken cancellationToken = default);
}

public interface IDriverDiscoveryCache
{
    bool TryGet(DriverDiscoveryRequest request, out DriverDiscoveryResult result);
    void Set(DriverDiscoveryRequest request, DriverDiscoveryResult result);
}

public interface IMicrosoftDriverDiscoveryProvider
{
    Task<MicrosoftProviderResult> SearchAsync(
        DriverDiscoveryRequest request, CancellationToken cancellationToken = default);
}

public sealed record MicrosoftProviderResult(
    DiscoverySourceStatus Status,
    IReadOnlyList<DriverCandidate> Candidates,
    IReadOnlyList<string> Warnings,
    TimeSpan Duration);
