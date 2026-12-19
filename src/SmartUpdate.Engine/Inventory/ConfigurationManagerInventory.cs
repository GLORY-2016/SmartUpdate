using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace SmartUpdate.Engine.Inventory;

/// <summary>Read present Plug and Play nodes if WMI cannot supply a device inventory.</summary>
internal static class ConfigurationManagerInventory
{
    private const int Present = 0x100;
    private const int BufferSmall = 0x1A;
    private const int HasProblem = 0x400;
    private static readonly Guid Device = new("a45c254e-df1c-4efd-8020-67d146a850e0");
    private static readonly Guid Driver = new("a8b865dd-2e3d-4094-ad97-e593a70c75d6");

    [StructLayout(LayoutKind.Sequential)]
    private struct Key(Guid group, uint number)
    {
        public Guid Group = group;
        public uint Number = number;
    }

    public static RawDevice[] Read(CancellationToken token)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var status = CM_Get_Device_ID_List_SizeW(out var size, IntPtr.Zero, Present);
            if (status != 0 || size is <= 0 or > 8_388_608)
                throw new IOException($"Device list size unavailable (CR 0x{status:X}).");
            var buffer = new char[size];
            status = CM_Get_Device_ID_ListW(IntPtr.Zero, buffer, size, Present);
            if (status == BufferSmall) continue; // a device appeared between the two calls
            if (status != 0) throw new IOException($"Device list unavailable (CR 0x{status:X}).");
            var rows = new List<RawDevice>();
            var data = new byte[16384];
            foreach (var id in new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                token.ThrowIfCancellationRequested();
                if (CM_Locate_DevNodeW(out var node, id, 0) != 0) continue;
                string? Read(Guid group, uint pid)
                {
                    var key = new Key(group, pid);
                    var length = data.Length;
                    if (CM_Get_DevNode_PropertyW(node, ref key, out var type, data, ref length, 0) != 0 ||
                        length < 2 || length > data.Length) return null;
                    if (type == 0x10 && length == 8) // DEVPROP_TYPE_FILETIME
                    {
                        var time = BitConverter.ToInt64(data);
                        return time > 0 && time <= DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc).ToFileTimeUtc()
                            ? DateTime.FromFileTimeUtc(time).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
                    }
                    return type is 0x12 or 0x2012 ? Encoding.Unicode.GetString(data, 0, length).TrimEnd('\0') : null;
                }
                string[] Ids(uint pid) => Read(Device, pid)?.Split('\0', StringSplitOptions.RemoveEmptyEntries) ?? [];
                int? problem = CM_Get_DevNode_Status(out var flags, out var code, node, 0) == 0
                    ? (flags & HasProblem) != 0 ? code : 0 : null;
                rows.Add(new(Read(Device, 14) ?? Read(Device, 2) ?? "Unknown device", Read(Device, 9),
                    Read(Device, 13), id, Ids(3), Ids(4), Read(Driver, 9), Read(Driver, 3),
                    Read(Driver, 2), Read(Driver, 5), null, null, null,
                    problem switch { 0 => "OK", null => null, _ => $"Code {problem}" },
                    problem, null, "Windows Configuration Manager"));
            }
            return rows.OrderBy(d => d.PnpClass).ThenBy(d => d.Name).ToArray();
        }
        throw new IOException("The device list changed repeatedly. Scan again.");
    }

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern int CM_Get_Device_ID_List_SizeW(out int size, IntPtr filter, int flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_ListW(IntPtr filter, [Out] char[] buffer, int size, int flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint node, string id, int flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern int CM_Get_DevNode_PropertyW(uint node, ref Key key, out uint type,
        [Out] byte[] buffer, ref int length, int flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern int CM_Get_DevNode_Status(out int flags, out int code, uint node, int reserved);
}
