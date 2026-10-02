using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SmartUpdate.Engine.Matching;

namespace SmartUpdate.Engine.Discovery;

public sealed class InMemoryDriverDiscoveryCache : IDriverDiscoveryCache
{
    private readonly Dictionary<string, DriverDiscoveryResult> _items = new(StringComparer.Ordinal);

    public bool TryGet(DriverDiscoveryRequest request, out DriverDiscoveryResult result) =>
        _items.TryGetValue(Key(request), out result!);

    public void Set(DriverDiscoveryRequest request, DriverDiscoveryResult result) =>
        _items[Key(request)] = result;

    private static string Key(DriverDiscoveryRequest request)
    {
        var payload = JsonSerializer.Serialize(new
        {
            request.Device.DeviceInstanceId,
            Hardware = request.HardwareIds.Select(id => id.Raw).OrderBy(id => id),
            Compatible = request.CompatibleIds.Select(id => id.Raw).OrderBy(id => id),
            request.Architecture, request.OsVersion, request.OsBuild
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }
}
