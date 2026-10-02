using System.Text.Json;
using System.Text.Json.Serialization;
using SmartUpdate.Engine.Applications;
using SmartUpdate.Engine.Acquisition;
using SmartUpdate.Engine.Decision;
using SmartUpdate.Engine.Discovery;
using SmartUpdate.Engine.Installation;
using SmartUpdate.Engine.Intelligence;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;
using SmartUpdate.Engine.Orchestration;
using SmartUpdate.Engine.Recovery;

namespace SmartUpdate.Cli;

public sealed class CliApplication
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IInventoryCollector _collector;
    private readonly IScanPipeline _scanPipeline;
    private readonly IDriverInstaller? _installer;
    private readonly IDeviceStateProvider? _deviceStateProvider;
    private readonly IInstallationAuthorization? _authorization;
    private readonly IPostInstallVerifier? _verifier;
    private readonly IInstallationEnvironment? _environment;
    private readonly IWindowsDriverRecoveryAdapter? _recoveryAdapter;
    private readonly IRecoveryAuthorization? _recoveryAuthorization;
    private readonly IRecoveryEnvironment? _recoveryEnvironment;
    private readonly IRecoveryTransactionGuard? _recoveryGuard;

    public CliApplication(
        IInventoryCollector? collector = null,
        IDriverInstaller? installer = null,
        IDeviceStateProvider? deviceStateProvider = null,
        IInstallationAuthorization? authorization = null,
        IPostInstallVerifier? verifier = null,
        IInstallationEnvironment? environment = null,
        IWindowsDriverRecoveryAdapter? recoveryAdapter = null,
        IRecoveryAuthorization? recoveryAuthorization = null,
        IRecoveryEnvironment? recoveryEnvironment = null,
        IRecoveryTransactionGuard? recoveryGuard = null,
        IScanPipeline? scanPipeline = null)
    {
        _collector = collector ?? new WindowsInventoryCollector();
        _installer = installer;
        _deviceStateProvider = deviceStateProvider;
        _authorization = authorization;
        _verifier = verifier;
        _environment = environment;
        _recoveryAdapter = recoveryAdapter;
        _recoveryAuthorization = recoveryAuthorization;
        _recoveryEnvironment = recoveryEnvironment;
        _recoveryGuard = recoveryGuard;
        _scanPipeline = scanPipeline ?? ScanPipelineFactory.Create(_collector);
    }

    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        if (args.Contains("--help", StringComparer.OrdinalIgnoreCase) ||
            args.Contains("-h", StringComparer.OrdinalIgnoreCase))
        {
            PrintHelp();
            return 0;
        }
        var command = ParseCommand(args);
        if (command is null)
            return await RunScanAsync(args, cancellationToken).ConfigureAwait(false);
        if (command == "invalid")
            return 2;
        if (command == "exit")
            return 0;
        if (command == "app-scan")
            return await RunApplicationScanAsync(args, cancellationToken).ConfigureAwait(false);
        if (command == "app-install")
            return await RunApplicationInstallAsync(args, cancellationToken).ConfigureAwait(false);
        if (command == "plan")
            return await RunPlanAsync(args, cancellationToken).ConfigureAwait(false);
        if (command == "execute")
            return await RunExecuteAsync(args, cancellationToken).ConfigureAwait(false);
        if (command == "install")
            return await RunInstallAsync(args, cancellationToken).ConfigureAwait(false);
        if (command == "recover")
            return await RunRecoverAsync(args, cancellationToken).ConfigureAwait(false);
        return await RunScanAsync(args, cancellationToken).ConfigureAwait(false);
    }

    private static string? ParseCommand(string[] args)
    {
        var known = new[] { "scan", "app-scan", "app-install", "plan", "execute", "install", "recover", "help", "exit" };
        foreach (var argument in args)
        {
            if (argument.StartsWith("-", StringComparison.Ordinal))
                continue;
            if (known.Contains(argument, StringComparer.OrdinalIgnoreCase))
                return argument.ToLowerInvariant();
            Console.Error.WriteLine($"Unknown command: {argument}");
            return "invalid";
        }
        return null;
    }

    private static void PrintHelp() =>
        Console.WriteLine("Usage: smartupdate [scan|app-scan|app-install|plan|execute|install|recover|help|exit] [options]");

    private async Task<int> RunApplicationScanAsync(string[] args, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("SmartUpdate application inventory currently requires Windows.");
            return 1;
        }

        var scan = await _scanPipeline.RunAsync(cancellationToken).ConfigureAwait(false);
        var inventory = scan.Inventory;
        var applications = inventory.NormalizedInventory.Applications
            .OrderBy(application => ApplicationIdentityNormalizer.FromNormalized(application).CanonicalId,
                StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var discovery = scan.ApplicationDiscovery;
        if (args.Contains("--json", StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                inventory.SchemaVersion,
                inventory.CollectedAtUtc,
                Applications = applications,
                Discovery = discovery
            }, JsonOptions));
            return 0;
        }

        Console.WriteLine("SmartUpdate Engine - application scan (read-only)");
        Console.WriteLine($"Collected: {inventory.CollectedAtUtc:u} | Applications: {applications.Length}");
        foreach (var application in applications)
        {
            var identity = ApplicationIdentityNormalizer.FromNormalized(application);
            Console.WriteLine($"  {identity.Name} | {application.Version ?? "unknown"} | " +
                $"{identity.Publisher ?? "unknown"} | {identity.CanonicalId}");
        }
        Console.WriteLine($"WinGet discovery: {discovery.Status} | candidates {discovery.Candidates.Count}");
        foreach (var warning in discovery.Warnings)
            Console.WriteLine($"  Warning: {warning}");
        Console.WriteLine("No packages were downloaded, staged, installed, or executed.");
        return 0;
    }

    private async Task<int> RunApplicationInstallAsync(string[] args, CancellationToken cancellationToken)
    {
        var manifestPath = GetOptionValue(args, "--manifest");
        if (string.IsNullOrWhiteSpace(manifestPath))
        {
            Console.Error.WriteLine("app-install requires --manifest <application-install.json>.");
            return 2;
        }

        if (!File.Exists(manifestPath))
        {
            Console.Error.WriteLine($"Application manifest not found: {manifestPath}");
            return 2;
        }
        ApplicationInstallManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ApplicationInstallManifest>(
                await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false), JsonOptions);
        }
        catch (JsonException)
        {
            manifest = null;
        }
        if (manifest is null)
        {
            Console.Error.WriteLine("Application manifest could not be parsed.");
            return 2;
        }

        var explicitlyConfirmed = args.Contains("--confirm", StringComparer.OrdinalIgnoreCase);
        var inventory = new ApplicationInventoryAdapter(_collector.CollectAsync);
        var engine = new ApplicationInstallationEngine(
            new WindowsMsiApplicationInstaller(), inventory,
            new ExplicitApplicationInstallationAuthorization(),
            new WindowsApplicationInstallationEnvironment());
        var result = await engine.InstallAsync(manifest, explicitlyConfirmed, cancellationToken)
            .ConfigureAwait(false);
        Console.WriteLine($"Application install state: {result.State} | outcome: {result.Outcome} | " +
            $"reboot: {result.RebootStatus}");
        foreach (var message in result.Audit)
            Console.WriteLine($"  {message}");
        return result.Outcome is ApplicationInstallOutcome.Succeeded or
            ApplicationInstallOutcome.RebootRequired ? 0 : 1;
    }

    private async Task<int> RunPlanAsync(string[] args, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("SmartUpdate orchestration currently requires Windows.");
            return 1;
        }

        var outputPath = GetOptionValue(args, "--output") ?? "smartupdate-plan.json";
        var scan = await _scanPipeline.RunAsync(cancellationToken)
            .ConfigureAwait(false);
        var plan = new OrchestrationPlanBuilder().Build(new OrchestrationInput(
            scan.Drivers.Intelligence, Array.Empty<ValidatedDriverPackage>(), scan.ApplicationReport,
            Array.Empty<(ApplicationInstallManifest, ApplicationPackageAcquisitionResult)>(),
            scan.ApplicationDiscovery));
        await File.WriteAllTextAsync(outputPath,
            JsonSerializer.Serialize(plan, JsonOptions), cancellationToken).ConfigureAwait(false);
        Console.WriteLine($"Orchestration plan written: {outputPath}");
        Console.WriteLine($"Plan {plan.PlanId}: drivers {plan.DriverIntents.Count}, applications {plan.ApplicationIntents.Count}");
        Console.WriteLine($"Warnings: {plan.Warnings.Count} | blockers: {plan.BlockingReasons.Count}");
        Console.WriteLine("Plan generation is read-only; no package was downloaded or installed.");
        return plan.IsBlocked ? 1 : 0;
    }

    private async Task<int> RunExecuteAsync(string[] args, CancellationToken cancellationToken)
    {
        var planPath = GetOptionValue(args, "--plan");
        if (string.IsNullOrWhiteSpace(planPath))
        {
            Console.Error.WriteLine("Execute requires --plan <plan.json>.");
            return 2;
        }
        if (!File.Exists(planPath))
        {
            Console.Error.WriteLine($"Orchestration plan not found: {planPath}");
            return 2;
        }
        OrchestrationPlan? plan;
        try
        {
            plan = JsonSerializer.Deserialize<OrchestrationPlan>(
                await File.ReadAllTextAsync(planPath, cancellationToken).ConfigureAwait(false), JsonOptions);
        }
        catch (JsonException)
        {
            plan = null;
        }
        if (plan is null)
        {
            Console.Error.WriteLine("Orchestration plan could not be parsed.");
            return 2;
        }
        var driverInstaller = new DriverInstallationEngine(
            _installer ?? new WindowsPnPUtilDriverInstaller(),
            _deviceStateProvider ?? new WindowsDeviceStateProvider(_collector),
            _verifier ?? new SnapshotPostInstallVerifier(),
            _authorization ?? new ExplicitInstallationAuthorization(),
            _environment ?? new WindowsInstallationEnvironment());
        var applicationInstaller = new ApplicationInstallationEngine(
            new WindowsMsiApplicationInstaller(),
            new ApplicationInventoryAdapter(_collector.CollectAsync),
            new ExplicitApplicationInstallationAuthorization(),
            new WindowsApplicationInstallationEnvironment());
        var result = await new OrchestrationExecutionEngine(driverInstaller, applicationInstaller)
            .ExecuteAsync(plan, args.Contains("--confirm", StringComparer.OrdinalIgnoreCase), cancellationToken)
            .ConfigureAwait(false);
        Console.WriteLine($"Orchestration state: {result.State} | transaction: {result.TransactionId}");
        foreach (var item in result.Items)
            Console.WriteLine($"  {item.IntentId}: {item.State} | {item.CandidateId}");
        foreach (var message in result.Audit)
            Console.WriteLine($"  {message}");
        return result.State is OrchestrationResultState.Completed
            or OrchestrationResultState.PartiallyCompleted ? 0 : 1;
    }

    private async Task<int> RunScanAsync(string[] args, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("SmartUpdate Engine inventory currently requires Windows.");
            return 1;
        }

        var json = args.Contains("--json", StringComparer.OrdinalIgnoreCase);
        var scan = await _scanPipeline.RunAsync(cancellationToken)
            .ConfigureAwait(false);
        var inventory = scan.Inventory;
        var matchingReport = scan.Drivers.Matching;
        var decisionReport = scan.Drivers.Decisions;
        var intelligenceReport = scan.Drivers.Intelligence;

        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(scan, JsonOptions));
            return 0;
        }

        Console.WriteLine("SmartUpdate Engine - system inventory");
        var quality = inventory.QualityReport;
        Console.WriteLine($"Schema: {inventory.SchemaVersion} | Collected: {inventory.CollectedAtUtc:u}");
        Console.WriteLine($"OS: {inventory.RawInventory.OperatingSystem.Caption} {inventory.RawInventory.OperatingSystem.Version} (build {inventory.RawInventory.OperatingSystem.Build})");
        Console.WriteLine($"Architecture: {inventory.RawInventory.OperatingSystem.Architecture}");
        Console.WriteLine($"Hardware: {inventory.RawInventory.Hardware.Manufacturer} {inventory.RawInventory.Hardware.Model}");
        Console.WriteLine($"Devices: {quality.TotalDevices} | Physical groups: {quality.PhysicalDeviceGroups}");
        Console.WriteLine($"Candidates: {quality.DriverCandidates} | Built-in: {quality.BuiltInWindowsDrivers} | Virtual: {quality.VirtualDevices} | Firmware: {quality.FirmwareEntries}");
        Console.WriteLine($"Unknown: {quality.UnknownDevices} | Problems: {quality.ProblematicDevices} | Signed: {quality.SignedDrivers} | Unsigned: {quality.UnsignedDrivers}");
        Console.WriteLine($"Applications: {quality.Applications} | Groups: {quality.GroupedApplications}");
        Console.WriteLine($"Matching: {matchingReport.DevicesEvaluated} devices | {matchingReport.CandidatesEvaluated} candidates");
        Console.WriteLine($"Exact: {matchingReport.ExactMatches} | Strong: {matchingReport.StrongMatches} | Compatible: {matchingReport.CompatibleMatches} | Weak: {matchingReport.WeakMatches} | Incompatible: {matchingReport.Incompatible} | Unresolved: {matchingReport.Unresolved}");
        foreach (var result in matchingReport.Results)
        {
            var best = result.BestMatch;
            Console.WriteLine($"  {result.Device.Name}: {(best is null ? result.Reason : $"{best.Category} {best.CandidateId} ({best.Score}, confidence {best.Confidence:P0})")}");
        }
        Console.WriteLine($"Decisions: {string.Join(" | ", decisionReport.DecisionsByState.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}: {pair.Value}"))}");
        Console.WriteLine($"Decisions affected by missing metadata: {decisionReport.DecisionsAffectedByMissingMetadata}");
        Console.WriteLine($"Intelligence: {intelligenceReport.CandidatesEvaluated} candidates | security fixes {intelligenceReport.SecurityFixes} | held for known issues {intelligenceReport.HeldForKnownIssues}");
        foreach (var evaluation in decisionReport.Evaluations)
        {
            var best = evaluation.BestDecision;
            Console.WriteLine($"  Decision {evaluation.MatchResult.Device.Name}: {(best is null ? evaluation.Reason ?? "No recommendation" : $"{best.State} ({best.VersionRelationship}, risk {best.Risk}, confidence {best.DecisionConfidence:P0})")}");
        }
        foreach (var evaluation in intelligenceReport.Evaluations)
        {
            var best = evaluation.BestDecision;
            Console.WriteLine($"  Intelligence {evaluation.DecisionEvaluation.MatchResult.Device.Name}: " +
                (best is null ? evaluation.Reason ?? "No actionable candidate" :
                $"{best.State} {best.Decision.CandidateId} | value={best.UpdateValue}, risk={best.RiskLevel}, " +
                $"importance={best.Importance}, priority={best.RecommendationPriority}, confidence={best.Confidence}"));
            if (best is not null)
                foreach (var reason in best.Reasons)
                    Console.WriteLine($"    Evidence {reason.Rule}: {reason.Explanation}");
        }
        Console.WriteLine($"Discovery validation: {scan.Drivers.SourceResults.Count} sources queried once");
        Console.WriteLine("Acquisition: gated validation layer available; no package download requested by this read-only CLI.");
        foreach (var source in scan.Drivers.SourceResults)
        {
            Console.WriteLine($"  Discovery {source.SourceName}: {source.Status}, candidates {source.Candidates.Count}");
            foreach (var warning in source.Warnings)
                Console.WriteLine($"    Warning: {warning}");
        }

        return 0;
    }

    private async Task<int> RunInstallAsync(string[] args, CancellationToken cancellationToken)
    {
        var manifestPath = GetOptionValue(args, "--manifest");
        if (string.IsNullOrWhiteSpace(manifestPath))
        {
            Console.Error.WriteLine("Install requires --manifest <validated-package.json>.");
            return 2;
        }

        if (!File.Exists(manifestPath))
        {
            Console.Error.WriteLine($"Install manifest not found: {manifestPath}");
            return 2;
        }

        var json = await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false);
        var manifest = JsonSerializer.Deserialize<ValidatedDriverPackage>(json, JsonOptions);
        if (manifest is null)
        {
            Console.Error.WriteLine("Install manifest could not be parsed.");
            return 2;
        }

        var installer = _installer ?? new WindowsPnPUtilDriverInstaller();
        var deviceStateProvider = _deviceStateProvider ?? new WindowsDeviceStateProvider(_collector);
        var authorization = _authorization ?? new ExplicitInstallationAuthorization();
        var verifier = _verifier ?? new SnapshotPostInstallVerifier();
        var environment = _environment ?? new WindowsInstallationEnvironment();
        var engine = new DriverInstallationEngine(installer, deviceStateProvider, verifier, authorization, environment);
        var result = await engine.InstallAsync(manifest, cancellationToken).ConfigureAwait(false);

        Console.WriteLine($"Install state: {result.State} | outcome: {result.Outcome} | reboot: {result.RebootStatus}");
        foreach (var message in result.Messages)
            Console.WriteLine($"  {message}");
        if (result.Plan is not null)
            Console.WriteLine($"  Package: {result.Plan.Package.PackagePath}");
        if (result.ProcessResult is not null)
            Console.WriteLine($"  pnputil exit: {result.ProcessResult.ExitCode} | status: {result.ProcessResult.Status}");

        return result.Outcome switch
        {
            DriverInstallOutcome.Succeeded or DriverInstallOutcome.RebootRequired => 0,
            DriverInstallOutcome.Blocked => 0,
            DriverInstallOutcome.Cancelled or DriverInstallOutcome.TimedOut or DriverInstallOutcome.Failed => 1,
            _ => 1
        };
    }

    private async Task<int> RunRecoverAsync(string[] args, CancellationToken cancellationToken)
    {
        var requestPath = GetOptionValue(args, "--request") ?? GetOptionValue(args, "--manifest");
        if (string.IsNullOrWhiteSpace(requestPath))
        {
            Console.Error.WriteLine("Recover requires --request <recovery-request.json>.");
            return 2;
        }

        if (!File.Exists(requestPath))
        {
            Console.Error.WriteLine($"Recovery request not found: {requestPath}");
            return 2;
        }

        var json = await File.ReadAllTextAsync(requestPath, cancellationToken).ConfigureAwait(false);
        var request = JsonSerializer.Deserialize<DriverRecoveryRequest>(json, JsonOptions);
        if (request is null)
        {
            Console.Error.WriteLine("Recovery request could not be parsed.");
            return 2;
        }

        // The command line confirmation is deliberately separate from the
        // serialized request so recovery cannot be triggered by a scan or
        // by merely possessing a stale request file.
        request = request with
        {
            ExplicitlyAuthorized = args.Contains("--confirm", StringComparer.OrdinalIgnoreCase)
        };

        var deviceStateProvider = _deviceStateProvider ?? new WindowsDeviceStateProvider(_collector);
        var adapter = _recoveryAdapter ?? new WindowsDriverRecoveryAdapter();
        var authorization = _recoveryAuthorization ?? new ExplicitRecoveryAuthorization();
        var environment = _recoveryEnvironment ??
            new InstallationEnvironmentAdapter(_environment ?? new WindowsInstallationEnvironment());
        var engine = new DriverRecoveryEngine(adapter, deviceStateProvider, authorization,
            environment, _recoveryGuard);
        var result = await engine.RecoverAsync(request, cancellationToken).ConfigureAwait(false);

        Console.WriteLine($"Recovery state: {result.Status} | outcome: {result.Outcome} | method: {result.Method} | failure: {result.Failure}");
        foreach (var message in result.Messages)
            Console.WriteLine($"  {message}");
        Console.WriteLine($"  Transaction: {result.Transaction.TransactionId}");
        if (result.Verification is not null)
            Console.WriteLine($"  Verified: {result.Verification.Verified} | reboot: {result.Verification.RebootStatus}");

        return result.Outcome switch
        {
            DriverRecoveryOutcome.Succeeded or DriverRecoveryOutcome.RebootRequired => 0,
            DriverRecoveryOutcome.Blocked or DriverRecoveryOutcome.RollbackUnavailable => 1,
            DriverRecoveryOutcome.Cancelled or DriverRecoveryOutcome.TimedOut or DriverRecoveryOutcome.Failed => 1,
            _ => 1
        };
    }

    private static string? GetOptionValue(string[] args, string name)
    {
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (!string.Equals(args[index], name, StringComparison.OrdinalIgnoreCase))
                continue;
            return args[index + 1];
        }
        return null;
    }
}
