using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace SmartUpdate.Engine.Health;

public enum MaintenanceStep { CheckStore, VerifyFiles, RestoreStore, RepairFiles }
public sealed record MaintenanceReport(string Summary, IReadOnlyList<string> Evidence, bool RestartRequired);

public sealed class WindowsMaintenance(Func<MaintenanceStep, Task<int>>? run = null, string? logPath = null)
{
    private readonly Func<MaintenanceStep, Task<int>> _run = run ?? RunToolAsync;
    private readonly string _logPath = logPath ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Logs", "CBS", "CBS.log");

    public async Task<MaintenanceReport> RunAsync(bool repair, bool confirmed,
        IProgress<string>? progress = null, CancellationToken token = default)
    {
        if (!confirmed) throw new InvalidOperationException("Confirm the Windows operation first.");
        var evidence = new List<string>();
        var steps = repair ? new[] { MaintenanceStep.RestoreStore, MaintenanceStep.RepairFiles }
            : [MaintenanceStep.CheckStore, MaintenanceStep.VerifyFiles];
        foreach (var step in steps)
        {
            token.ThrowIfCancellationRequested();
            var (tool, arguments) = Command(step);
            progress?.Report($"{tool} {arguments}");
            var sfc = step is MaintenanceStep.VerifyFiles or MaintenanceStep.RepairFiles;
            using var log = sfc ? OpenTail() : null;
            // Windows servicing must never be terminated mid-transaction.
            var code = await _run(step).ConfigureAwait(false);
            evidence.Add($"{tool} {arguments} returned 0x{code:X8}.");
            if (sfc)
            {
                var lines = ReadFileEvents(log);
                evidence.AddRange(lines);
                if (lines.Count == 0)
                    evidence.Add("No per-file evidence available. Check Windows\\Logs\\CBS\\CBS.log for details.");
            }
            if (code == 3010)
                return new("Windows requires a restart. Run verification again after restarting.", evidence, true);
            if (code != 0)
                return new($"{tool} returned 0x{code:X8}. Review the Windows logs before retrying.", evidence, false);
        }
        return new(repair ? "Repair commands finished. Verify again to check for remaining issues."
            : "Verification commands finished. Review the results and CBS log before repairing.", evidence, false);
    }

    public static (string Tool, string Arguments) Command(MaintenanceStep step) => step switch
    {
        MaintenanceStep.CheckStore => ("Dism.exe", "/Online /Cleanup-Image /ScanHealth"),
        MaintenanceStep.VerifyFiles => ("sfc.exe", "/verifyonly"),
        MaintenanceStep.RestoreStore => ("Dism.exe", "/Online /Cleanup-Image /RestoreHealth"),
        MaintenanceStep.RepairFiles => ("sfc.exe", "/scannow"),
        _ => throw new ArgumentOutOfRangeException(nameof(step))
    };

    private static async Task<int> RunToolAsync(MaintenanceStep step)
    {
        var (tool, args) = Command(step);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, tool), args)
        {
            WorkingDirectory = Environment.SystemDirectory, UseShellExecute = true, Verb = "runas"
        };
        try
        {
            using var process = Process.Start(start) ?? throw new IOException($"{tool} did not start.");
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        { throw new OperationCanceledException("Administrator prompt dismissed.", ex); }
    }

    private FileStream? OpenTail()
    {
        try
        {
            var stream = File.Open(_logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Seek(0, SeekOrigin.End);
            return stream;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static IReadOnlyList<string> ReadFileEvents(FileStream? log)
    {
        if (log is null) return [];
        var items = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var size = (int)Math.Clamp(log.Length - log.Position, 0, 8 * 1024 * 1024);
            log.Seek(-size, SeekOrigin.End);
            var snapshot = new byte[size];
            log.ReadExactly(snapshot);
            using var reader = new StreamReader(new MemoryStream(snapshot));
            while (items.Count < 100 && reader.ReadLine() is { } line)
            {
                if (!line.Contains("[SR]", StringComparison.Ordinal)) continue;
                var outcome = line.Contains("Cannot repair", StringComparison.OrdinalIgnoreCase)
                    ? "Cannot repair" : line.Contains("Repairing corrupted", StringComparison.OrdinalIgnoreCase)
                    ? "Repair attempt" : line.Contains("corrupt", StringComparison.OrdinalIgnoreCase)
                    ? "Check file" : null;
                if (outcome is null) continue;
                var name = Regex.Match(line, @"[\w.-]{1,180}\.(dll|exe|sys|mui|inf|manifest|ocx|cpl)\b",
                    RegexOptions.IgnoreCase);
                if (name.Success) items.Add($"{outcome} · {name.Value}");
            }
        }
        catch (IOException) { items.Add("CBS log changed during verification."); }
        return items.ToArray();
    }
}
