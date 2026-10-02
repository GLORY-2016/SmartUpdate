using System.Diagnostics;
using System.Text.Json;
using System.Runtime.Versioning;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;

namespace SmartUpdate.Engine.Discovery;

public sealed record WindowsUpdateAgentOptions(TimeSpan Timeout)
{
    public static WindowsUpdateAgentOptions Default { get; } =
        new(TimeSpan.FromMinutes(5));
}

[SupportedOSPlatform("windows")]
public sealed class WindowsUpdateAgentProvider : IMicrosoftDriverDiscoveryProvider
{
    private readonly WindowsUpdateAgentOptions _options;

    public WindowsUpdateAgentProvider(WindowsUpdateAgentOptions? options = null) =>
        _options = options ?? WindowsUpdateAgentOptions.Default;

    public async Task<MicrosoftProviderResult> SearchAsync(
        DriverDiscoveryRequest request, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
            return new(DiscoverySourceStatus.SourceUnavailable, Array.Empty<DriverCandidate>(),
                new[] { "Windows Update Agent is only available on Windows." }, TimeSpan.Zero);

        var started = DateTimeOffset.UtcNow;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.Timeout);
        try
        {
            var workerPath = FindWorker();
            if (workerPath is null)
                return new(DiscoverySourceStatus.SourceUnavailable, Array.Empty<DriverCandidate>(),
                    new[] { "Windows Update worker executable is unavailable." }, DateTimeOffset.UtcNow - started);
            var psi = new ProcessStartInfo(workerPath)
            {
                RedirectStandardInput = true, RedirectStandardOutput = true,
                RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
            };
            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException("Could not start Windows Update worker.");
            var requestJson = JsonSerializer.Serialize(request);
            await process.StandardInput.WriteAsync(requestJson).ConfigureAwait(false);
            await process.StandardInput.FlushAsync().ConfigureAwait(false);
            process.StandardInput.Close();
            var readTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                TryTerminate(process);
                await Task.WhenAll(readTask, errorTask).ConfigureAwait(false);
                return new(cancellationToken.IsCancellationRequested
                        ? DiscoverySourceStatus.Cancelled : DiscoverySourceStatus.Timeout,
                    Array.Empty<DriverCandidate>(),
                    new[]
                    {
                        cancellationToken.IsCancellationRequested
                            ? "Windows Update Agent worker was cancelled."
                            : "Windows Update Agent worker timed out and was terminated.",
                        await errorTask.ConfigureAwait(false)
                    }.Where(message => !string.IsNullOrWhiteSpace(message)).ToArray(),
                    DateTimeOffset.UtcNow - started);
            }
            var standardOutput = await readTask.ConfigureAwait(false);
            var standardError = await errorTask.ConfigureAwait(false);
            if (process.ExitCode != 0)
                return new(DiscoverySourceStatus.SourceUnavailable, Array.Empty<DriverCandidate>(),
                    new[] { "Windows Update worker failed.", standardError }
                        .Where(message => !string.IsNullOrWhiteSpace(message)).ToArray(),
                    DateTimeOffset.UtcNow - started);
            var result = JsonSerializer.Deserialize<MicrosoftProviderResult>(standardOutput) ??
                throw new InvalidDataException("Windows Update worker returned an empty response.");
            return result with { Duration = DateTimeOffset.UtcNow - started };
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return new(cancellationToken.IsCancellationRequested ? DiscoverySourceStatus.Cancelled : DiscoverySourceStatus.Timeout,
                Array.Empty<DriverCandidate>(),
                new[] { "Windows Update Agent worker was cancelled or timed out." },
                DateTimeOffset.UtcNow - started);
        }
        catch (Exception exception) when (exception is InvalidOperationException or
            InvalidDataException or JsonException or System.ComponentModel.Win32Exception)
        {
            return new(DiscoverySourceStatus.SourceUnavailable, Array.Empty<DriverCandidate>(),
                new[] { $"Windows Update Agent is unavailable: {exception.Message}" },
                DateTimeOffset.UtcNow - started);
        }
    }

    private static string? FindWorker()
    {
        var configured = Environment.GetEnvironmentVariable("SMARTUPDATE_WUA_WORKER");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        var worker = Path.Combine(AppContext.BaseDirectory, "SmartUpdate.WuaWorker.exe");
        return File.Exists(worker) ? worker : null;
    }

    private static void TryTerminate(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
    }
}
