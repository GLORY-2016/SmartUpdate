using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Inventory;

namespace SmartUpdate.Engine.Installation;

public enum DeviceWizardResult { Denied, Changed, Unsupported, Cancelled, Succeeded, RestartRequired, Failed }

/// <summary>
/// Opens the native, interactive wizard for exactly one present PnP instance.
/// Windows and the user choose the driver. No package, path or update is supplied.
/// </summary>
public static class DeviceWizard
{
    private static readonly HashSet<string> PeripheralClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "AudioEndpoint", "Biometric", "Bluetooth", "Camera", "Display", "HIDClass",
        "Image", "Keyboard", "Media", "Modem", "Monitor", "Mouse", "Net", "Ports",
        "Printer", "Sensor", "SmartCardReader", "USBDevice", "WPD"
    };

    private static readonly Guid UnknownDeviceClass = new("4D36E97E-E325-11CE-BFC1-08002BE10318");

    public static bool CanReview(DriverFinding finding)
    {
        var device = finding.Device;
        if (device.Classification is not { Category: "PhysicalHardware", Updateability: "Candidate" } ||
            device.Importance is DeviceImportance.Critical or DeviceImportance.Informational ||
            device.Driver.ProblemCode is null or 14 or 22 or 45 ||
            device.DeviceInstanceId is not { Length: > 0 and < 200 } ||
            device.DeviceInstanceId.Any(char.IsControl) ||
            finding.HardwareId is not { Length: > 0 and <= 200 } id || id.Any(char.IsControl) ||
            !device.HardwareIds.Any(h => id.Equals(h.Raw, StringComparison.OrdinalIgnoreCase)))
            return false;

        var bus = id.Split('\\', 2)[0].ToUpperInvariant();
        if (bus is not ("PCI" or "USB" or "HDAUDIO" or "INTELAUDIO" or "HID") ||
            !device.DeviceInstanceId.StartsWith(bus + "\\", StringComparison.OrdinalIgnoreCase) ||
            id.Count(c => c == '\\') != 1 || device.DeviceInstanceId.Count(c => c == '\\') != 2)
            return false;

        return device.PnpClass is { } name && PeripheralClasses.Contains(name) ||
            MissingPeripheral(device, device.CompatibleIds.Select(h => h.Raw));
    }

    // An unknown, unconfigured controller could be boot-critical. Only proceed
    // for known peripheral class IDs, also checked on the live devnode below.
    private static bool MissingPeripheral(NormalizedDevice device, IEnumerable<string> compatibleIds) =>
        device.Driver.ProblemCode == 28 && (string.IsNullOrWhiteSpace(device.PnpClass) ||
            device.PnpClass.Equals("Unknown", StringComparison.OrdinalIgnoreCase)) &&
        compatibleIds.Any(id => Regex.IsMatch(id,
            @"\A(?:PCI\\CC_0[234][0-9A-F]{2}(?:[0-9A-F]{2})?|USB\\CLASS_(?:01|02|03|06|07|0E|E0))\z",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking));

    public static DeviceWizardResult Show(DriverFinding finding, nint owner, bool confirmed)
    {
        if (!confirmed) return DeviceWizardResult.Denied;
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive ||
            RuntimeInformation.ProcessArchitecture != RuntimeInformation.OSArchitecture ||
            !CanReview(finding))
            return DeviceWizardResult.Unsupported;
        if (!new WindowsInstallationEnvironment().IsElevated) return DeviceWizardResult.Denied;
        if (!InMemoryDriverInstallationTransactionGuard.Shared.TryAcquire(finding.Device.DeviceInstanceId, out var lease))
            return DeviceWizardResult.Failed;
        using (lease)
        {
            try { return ShowVerified(finding, owner); }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                return DeviceWizardResult.Unsupported;
            }
            catch (UnauthorizedAccessException) { return DeviceWizardResult.Denied; }
        }
    }

    private static DeviceWizardResult ShowVerified(DriverFinding finding, nint owner)
    {
        const uint hardwareIds = 1, compatibleIds = 2, setupClass = 7;
        var device = finding.Device;
        using var set = SetupDiCreateDeviceInfoList(0, owner);
        if (set.IsInvalid) return ResultForError(Marshal.GetLastPInvokeError());
        var data = new DeviceInfo { Size = (uint)Marshal.SizeOf<DeviceInfo>() };
        if (!SetupDiOpenDeviceInfoW(set, device.DeviceInstanceId, owner, 0, ref data))
            return Marshal.GetLastPInvokeError() == 5 ? DeviceWizardResult.Denied : DeviceWizardResult.Changed;

        var currentId = new StringBuilder(256);
        if (!SetupDiGetDeviceInstanceIdW(set, ref data, currentId, (uint)currentId.Capacity, out _) ||
            !device.DeviceInstanceId.Equals(currentId.ToString(), StringComparison.OrdinalIgnoreCase) ||
            !ReadProperty(set, ref data, hardwareIds, 7).Contains(finding.HardwareId!, StringComparer.OrdinalIgnoreCase))
            return DeviceWizardResult.Changed;
        if (device.PnpClass is { } name && PeripheralClasses.Contains(name))
        {
            var currentClass = ReadProperty(set, ref data, setupClass, 1);
            if (currentClass.Length != 1 || !name.Equals(currentClass[0], StringComparison.OrdinalIgnoreCase))
                return DeviceWizardResult.Changed;
        }
        else if ((data.ClassGuid != Guid.Empty && data.ClassGuid != UnknownDeviceClass) ||
                 !MissingPeripheral(device, ReadProperty(set, ref data, compatibleIds, 7)))
            return DeviceWizardResult.Changed;

        // CM_LOCATE_DEVNODE_NORMAL (0) rejects phantom instances and never
        // cancels a pending removal. Recheck immediately before opening the UI.
        if (CM_Locate_DevNodeW(out var present, device.DeviceInstanceId, 0) != 0 || present != data.DevInst ||
            CM_Get_DevNode_Status(out var status, out var problem, present, 0) != 0 ||
            ((status & 0x400) != 0 ? problem : 0u) != device.Driver.ProblemCode)
            return DeviceWizardResult.Changed;

        // Supplying a non-null reboot flag prevents a wizard-initiated restart.
        if (!DiShowUpdateDevice(owner, set, ref data, 0, out var needReboot))
            return ResultForError(Marshal.GetLastPInvokeError());
        return needReboot ? DeviceWizardResult.RestartRequired : DeviceWizardResult.Succeeded;
    }

    private static string[] ReadProperty(DeviceSet set, ref DeviceInfo data, uint property, uint expectedType)
    {
        var bytes = new byte[65536];
        if (!SetupDiGetDeviceRegistryPropertyW(set, ref data, property, out var type, bytes,
                (uint)bytes.Length, out var size) || type != expectedType || size < 2 ||
            size > bytes.Length || (size & 1) != 0)
            return [];
        var value = Encoding.Unicode.GetString(bytes, 0, (int)size);
        if (!value.EndsWith(expectedType == 7 ? "\0\0" : "\0", StringComparison.Ordinal))
            return [];
        return value.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    private static DeviceWizardResult ResultForError(int error) => error switch
    {
        5 => DeviceWizardResult.Denied,
        1223 => DeviceWizardResult.Cancelled,
        unchecked((int)0xE0000235) => DeviceWizardResult.Unsupported, // ERROR_IN_WOW64
        _ => DeviceWizardResult.Failed
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo
    {
        public uint Size;
        public Guid ClassGuid;
        public uint DevInst;
        public nuint Reserved;
    }

    private sealed class DeviceSet : SafeHandleZeroOrMinusOneIsInvalid
    {
        public DeviceSet() : base(true) { }
        protected override bool ReleaseHandle() => SetupDiDestroyDeviceInfoList(handle);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
    private static extern DeviceSet SetupDiCreateDeviceInfoList(nint classGuid, nint owner);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("setupapi.dll", ExactSpelling = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(nint set);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiOpenDeviceInfoW(DeviceSet set, string id, nint owner, uint flags, ref DeviceInfo data);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInstanceIdW(DeviceSet set, ref DeviceInfo data,
        StringBuilder id, uint capacity, out uint required);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("setupapi.dll", ExactSpelling = true)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(DeviceSet set, ref DeviceInfo data,
        uint property, out uint type, [Out] byte[] buffer, uint length, out uint required);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("newdev.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool DiShowUpdateDevice(nint owner, DeviceSet set, ref DeviceInfo data,
        uint flags, [MarshalAs(UnmanagedType.Bool)] out bool needReboot);
}
