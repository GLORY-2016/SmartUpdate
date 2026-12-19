using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;

namespace SmartUpdate.Engine.Installation;

[SupportedOSPlatform("windows")]
public sealed class WindowsDeviceStateProvider : IDeviceStateProvider
{
    private readonly IInventoryCollector _collector;

    public WindowsDeviceStateProvider(IInventoryCollector collector) => _collector = collector;

    public async Task<DriverDeviceSnapshot> GetCurrentSnapshotAsync(
        DeviceIdentity device, CancellationToken cancellationToken = default)
    {
        var inventory = await _collector.CollectAsync(cancellationToken).ConfigureAwait(false);
        var current = inventory.NormalizedInventory.Devices
            .FirstOrDefault(candidate =>
                string.Equals(candidate.DeviceInstanceId, device.DeviceInstanceId, StringComparison.OrdinalIgnoreCase));
        if (current is null)
        {
            return DriverDeviceSnapshot.FromInstalledDriver(
                device.DeviceInstanceId,
                null,
                new[] { "Device was not present in the current inventory recheck." },
                DateTimeOffset.UtcNow);
        }

        return DriverDeviceSnapshot.FromInstalledDriver(
            current.DeviceInstanceId,
            current.Driver.Provider is null && current.Driver.Version is null && current.Driver.InfName is null
                ? null
                : new DriverCandidate(
                    "1.0",
                    "installed:" + current.DeviceInstanceId,
                    current.Driver.Provider,
                    current.Manufacturer,
                    current.Driver.InfName,
                    current.Driver.PackageIdentity,
                    current.Driver.Version,
                    current.Driver.NormalizedDate,
                    current.Driver.DateKind,
                    current.Driver.Signature,
                    current.Driver.Whql,
                    current.PnpClass,
                    null,
                    null,
                    null,
                    null,
                    current.HardwareIds,
                    current.CompatibleIds,
                    "Installed"),
            current.MissingFields.Any() ? new[] { "Device snapshot contains inferred or missing fields." } : Array.Empty<string>(),
            DateTimeOffset.UtcNow);
    }
}

[SupportedOSPlatform("windows")]
public sealed class WindowsPnPUtilDriverInstaller : IDriverInstaller
{
    private readonly IProcessLauncher _launcher;
    private readonly WindowsPnPUtilOptions _options;

    public WindowsPnPUtilDriverInstaller(
        IProcessLauncher? launcher = null,
        WindowsPnPUtilOptions? options = null)
    {
        _launcher = launcher ?? new DefaultProcessLauncher();
        _options = options ?? WindowsPnPUtilOptions.Default;
    }

    public async Task<DriverInstallProcessResult> InstallAsync(
        string packagePath, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("pnputil installation is only supported on Windows.");
        if (string.IsNullOrWhiteSpace(packagePath))
            throw new ArgumentException("Package path is required.", nameof(packagePath));

        var startInfo = new ProcessStartInfo("pnputil.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("/add-driver");
        startInfo.ArgumentList.Add(packagePath);
        startInfo.ArgumentList.Add("/install");

        using var handle = _launcher.Start(startInfo);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.Timeout);
        var stdoutTask = handle.StandardOutput.ReadToEndAsync();
        var stderrTask = handle.StandardError.ReadToEndAsync();

        try
        {
            await handle.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            handle.KillEntireProcessTree();
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            return new DriverInstallProcessResult(
                DriverInstallProcessStatus.Cancelled, null, string.Empty, string.Empty, false,
                new[] { "pnputil installation was cancelled." });
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            handle.KillEntireProcessTree();
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            return new DriverInstallProcessResult(
                DriverInstallProcessStatus.TimedOut, null, string.Empty, string.Empty, false,
                new[] { "pnputil installation timed out." });
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        var exitCode = handle.ExitCode;
        var rebootRequired = exitCode is 3010 or 1641;
        var status = exitCode == 0 || rebootRequired
            ? DriverInstallProcessStatus.Completed
            : DriverInstallProcessStatus.Failed;

        return new DriverInstallProcessResult(
            status,
            exitCode,
            stdout,
            stderr,
            rebootRequired,
            new[]
            {
                rebootRequired
                    ? "pnputil reported that a reboot is required."
                    : exitCode == 0
                        ? "pnputil completed successfully."
                        : $"pnputil failed with exit code {exitCode}."
            });
    }
}

public sealed record WindowsUpdateWorkerInstallResult(
    bool Succeeded, int? ResultCode, bool RebootRequired, string Message);

public interface IWindowsUpdateWorkerClient
{
    Task<WindowsUpdateWorkerInstallResult> InstallAsync(
        string updateId, CancellationToken cancellationToken = default);
}

[SupportedOSPlatform("windows")]
public sealed class WindowsUpdateDriverInstaller : IWindowsUpdateDriverInstaller
{
    private readonly IWindowsUpdateWorkerClient _worker;

    public WindowsUpdateDriverInstaller(IWindowsUpdateWorkerClient? worker = null) =>
        _worker = worker ?? new ProcessWindowsUpdateWorkerClient();

    public async Task<DriverInstallProcessResult> InstallAsync(
        string updateId, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows Update installation is only supported on Windows.");
        if (string.IsNullOrWhiteSpace(updateId))
            throw new ArgumentException("Windows Update identity is required.", nameof(updateId));

        var result = await _worker.InstallAsync(updateId, cancellationToken).ConfigureAwait(false);
        return new(
            result.Succeeded ? DriverInstallProcessStatus.Completed : DriverInstallProcessStatus.Failed,
            result.ResultCode, string.Empty, string.Empty, result.RebootRequired,
            new[] { result.Message });
    }
}

[SupportedOSPlatform("windows")]
public sealed class ProcessWindowsUpdateWorkerClient : IWindowsUpdateWorkerClient
{
    private readonly WindowsUpdateDriverInstallerOptions _options;

    public ProcessWindowsUpdateWorkerClient(WindowsUpdateDriverInstallerOptions? options = null) =>
        _options = options ?? WindowsUpdateDriverInstallerOptions.Default;

    public Task<WindowsUpdateWorkerInstallResult> InstallAsync(
        string updateId, CancellationToken cancellationToken = default) =>
        RunAsync(updateId, null, cancellationToken);

    public Task<WindowsUpdateWorkerInstallResult> DownloadAsync(
        Guid updateId, int revision, bool confirmed, CancellationToken cancellationToken = default)
    {
        if (!confirmed || updateId == Guid.Empty || revision < 1)
            throw new InvalidOperationException("Confirm an exact Windows Update driver and revision before downloading.");
        return RunAsync(updateId.ToString("D"), revision, cancellationToken);
    }

    private async Task<WindowsUpdateWorkerInstallResult> RunAsync(
        string updateId, int? downloadRevision, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(_options.WorkerPath))
            throw new FileNotFoundException("Windows Update worker executable is unavailable.", _options.WorkerPath);

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(_options.WorkerPath)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        process.StartInfo.ArgumentList.Add(downloadRevision.HasValue ? "download" : "install");
        process.StartInfo.ArgumentList.Add(updateId);
        if (downloadRevision is int revision)
            process.StartInfo.ArgumentList.Add(revision.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (!process.Start())
            throw new InvalidOperationException("Windows Update worker could not be started.");

        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.Timeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryTerminate(process);
            throw;
        }

        var output = await outputTask.ConfigureAwait(false);
        var error = await errorTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Windows Update worker failed: {error}");
        return JsonSerializer.Deserialize<WindowsUpdateWorkerInstallResult>(output)
            ?? throw new InvalidDataException("Windows Update worker returned an empty result.");
    }

    private static void TryTerminate(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
    }
}
