using System.Runtime.Versioning;
using SmartUpdate.Engine.Installation;
using SmartUpdate.Engine.Matching;

namespace SmartUpdate.Engine.Recovery;

/// <summary>
/// Windows recovery boundary. Windows does not provide a generally reliable,
/// supported command-line rollback operation for arbitrary driver packages.
/// This adapter therefore fails closed until a SetupAPI implementation with
/// verifiable semantics is available; it never substitutes reinstall or
/// disable/enable for rollback.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsDriverRecoveryAdapter : IWindowsDriverRecoveryAdapter
{
    public Task<DriverRecoveryAdapterCapabilities> GetCapabilitiesAsync(
        DeviceIdentity device, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Driver recovery is only supported on Windows.");
        return Task.FromResult(DriverRecoveryAdapterCapabilities.Unavailable);
    }

    public Task<DriverRecoveryAdapterResult> RecoverAsync(
        DeviceIdentity device,
        DriverRecoveryMethod method,
        DriverDeviceSnapshot currentState,
        DriverDeviceSnapshot previousState,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Driver recovery is only supported on Windows.");
        return Task.FromResult(DriverRecoveryAdapterResult.Unavailable(
            "Rollback is unavailable: no reliable supported Windows rollback mechanism is implemented."));
    }
}
