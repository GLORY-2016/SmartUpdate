using SmartUpdate.Engine.Applications;
using SmartUpdate.Engine.Decision;
using SmartUpdate.Engine.Installation;
using SmartUpdate.Engine.Intelligence;
using SmartUpdate.Engine.Matching;

namespace SmartUpdate.Engine.Orchestration;

public sealed class OrchestrationPlanBuilder
{
    public const string PlanVersion = "1.0";

    public OrchestrationPlan Build(OrchestrationInput input, OrchestrationPolicy? policy = null)
    {
        policy ??= new OrchestrationPolicy();
        var warnings = new List<string>();
        var blockers = new List<string>();
        var drivers = new List<DriverComponentIntent>();
        var applications = new List<ApplicationComponentIntent>();

        foreach (var evaluation in input.DriverReport.Evaluations)
        {
            foreach (var decision in evaluation.Decisions)
            {
                if (decision.Actionable)
                    continue;
                AddDriverBlocker(decision, policy, blockers, warnings);
            }
        }

        foreach (var decision in input.ApplicationReport.Decisions)
        {
            if (!decision.Actionable)
                AddApplicationBlocker(decision, policy, blockers, warnings);
        }

        foreach (var package in input.DriverPackages.OrderBy(package => package.CandidateId,
                     StringComparer.OrdinalIgnoreCase))
        {
            if (!package.IsInstallable || package.IntelligenceDecision?.Actionable != true)
            {
                warnings.Add($"Driver {package.CandidateId} was excluded because validation or an existing gate failed.");
                continue;
            }
            var decision = package.IntelligenceDecision!;
            drivers.Add(new DriverComponentIntent(
                $"driver:{package.Device.DeviceInstanceId}:{package.CandidateId}",
                package, 0, decision.Explanation));
        }

        foreach (var item in input.ApplicationPackages.OrderBy(item => item.Manifest.CandidateId,
                     StringComparer.OrdinalIgnoreCase))
        {
            var intelligence = input.ApplicationReport.Decisions.FirstOrDefault(decision =>
                string.Equals(decision.Decision.Candidate.CandidateId, item.Manifest.CandidateId,
                    StringComparison.OrdinalIgnoreCase));
            if (intelligence is null || !IsInstallable(item, intelligence))
            {
                warnings.Add($"Application {item.Manifest.CandidateId} was excluded because validation or an existing gate failed.");
                continue;
            }
            applications.Add(new ApplicationComponentIntent(
                $"application:{item.Manifest.CandidateId}", item.Manifest, item.Package,
                intelligence, 0, string.Join(" ", intelligence.Reasons)));
        }

        if (input.ApplicationDiscovery?.Status == ApplicationSourceStatus.SourceUnavailable)
            warnings.Add("Application discovery source was unavailable; this is not treated as NoUpdate.");

        var ordered = policy.PreferredOrder == OrchestrationOrder.DriversFirst
            ? drivers.Cast<object>().Concat(applications).ToArray()
            : applications.Cast<object>().Concat(drivers).ToArray();
        var ordering = new List<string>();
        var driverIndex = 0;
        var appIndex = 0;
        foreach (var item in ordered)
        {
            if (item is DriverComponentIntent driver)
            {
                var assigned = driver with { Order = ordering.Count };
                drivers[driverIndex++] = assigned;
                ordering.Add(assigned.IntentId);
            }
            else if (item is ApplicationComponentIntent application)
            {
                var assigned = application with { Order = ordering.Count };
                applications[appIndex++] = assigned;
                ordering.Add(assigned.IntentId);
            }
        }

        if (policy.RollbackCompletedComponentsOnFailure)
            warnings.Add("Cross-component rollback is not implemented; completed components will not be rolled back.");
        var plan = new OrchestrationPlan(
            PlanVersion, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, policy,
            drivers, applications, warnings.Distinct(StringComparer.Ordinal).ToArray(),
            blockers.Distinct(StringComparer.Ordinal).ToArray(), ordering,
            new Dictionary<string, string>
            {
                ["driverCount"] = drivers.Count.ToString(),
                ["applicationCount"] = applications.Count.ToString(),
                ["executionMode"] = "Serialized through existing installation engines"
            },
            new Dictionary<string, string>
            {
                ["generator"] = nameof(OrchestrationPlanBuilder),
                ["driverReportContract"] = input.DriverReport.ContractVersion,
                ["applicationCandidatesEvaluated"] = input.ApplicationReport.CandidatesEvaluated.ToString()
            }, string.Empty);
        return plan with { IntegrityHash = OrchestrationPlan.ComputeIntegrityHash(plan) };
    }

    private static bool IsInstallable(
        (ApplicationInstallManifest Manifest, ApplicationPackageAcquisitionResult Package) item,
        ApplicationIntelligenceDecision intelligence) =>
        intelligence.Actionable &&
        intelligence.Decision.State == ApplicationDecisionState.Update &&
        item.Manifest.InstallerType == ApplicationInstallerType.Msi &&
        item.Package.IsUsable &&
        item.Package.Validation?.InstallerType == ApplicationInstallerType.Msi &&
        string.Equals(item.Package.PackagePath, item.Manifest.PackagePath,
            StringComparison.OrdinalIgnoreCase) &&
        string.Equals(item.Package.Validation.Sha256, item.Manifest.Sha256,
            StringComparison.OrdinalIgnoreCase);

    private static void AddDriverBlocker(DriverIntelligenceDecision decision,
        OrchestrationPolicy policy, ICollection<string> blockers, ICollection<string> warnings)
    {
        var reason = $"Driver {decision.Decision.CandidateId}: {decision.State}.";
        if (decision.Decision.Compatibility == CompatibilityStatus.Incompatible &&
            policy.BlockIfAnyComponentIncompatible)
            blockers.Add(reason);
        else if (decision.Decision.VersionRelationship == VersionRelationship.OlderVersion &&
                 policy.BlockOnDriverDowngrade)
            blockers.Add(reason);
        else if (!decision.DecisionEligible && policy.BlockIfAnyComponentUnknown)
            warnings.Add(reason);
        else
            warnings.Add(reason);
    }

    private static void AddApplicationBlocker(ApplicationIntelligenceDecision decision,
        OrchestrationPolicy policy, ICollection<string> blockers, ICollection<string> warnings)
    {
        var reason = $"Application {decision.Decision.Candidate.CandidateId}: {decision.Decision.State}.";
        if (decision.Decision.State == ApplicationDecisionState.Blocked &&
            policy.BlockIfAnyComponentIncompatible)
            blockers.Add(reason);
        else if (decision.Decision.State == ApplicationDecisionState.Downgrade &&
                 policy.BlockOnApplicationDowngrade)
            blockers.Add(reason);
        else if (decision.Decision.State == ApplicationDecisionState.Unknown &&
                 policy.BlockIfAnyComponentUnknown)
            blockers.Add(reason);
        else
            warnings.Add(reason);
    }
}

public sealed class OrchestrationExecutionEngine
{
    private readonly DriverInstallationEngine _driverInstaller;
    private readonly ApplicationInstallationEngine _applicationInstaller;
    private readonly IOrchestrationTransactionGuard _guard;

    public OrchestrationExecutionEngine(
        DriverInstallationEngine driverInstaller,
        ApplicationInstallationEngine applicationInstaller,
        IOrchestrationTransactionGuard? guard = null)
    {
        _driverInstaller = driverInstaller;
        _applicationInstaller = applicationInstaller;
        _guard = guard ?? new InMemoryOrchestrationTransactionGuard();
    }

    public async Task<OrchestrationResult> ExecuteAsync(
        OrchestrationPlan plan, bool explicitlyConfirmed,
        CancellationToken cancellationToken = default)
    {
        var audit = new List<string>();
        if (!plan.ValidateIntegrity())
            return Blocked(plan, "Plan integrity validation failed.", audit);
        if (plan.IsBlocked)
            return Blocked(plan, string.Join(" ", plan.BlockingReasons), audit);
        if (plan.ComponentCount == 0)
            return new(OrchestrationResultState.Completed, Guid.NewGuid().ToString("N"),
                Array.Empty<OrchestrationExecutionItem>(), plan.Warnings,
                new[] { "Plan contained no executable intents." });
        if (plan.RequiresConfirmation && !explicitlyConfirmed)
            return Blocked(plan, "Explicit confirmation is required to execute the plan.", audit);
        if (!_guard.TryAcquire(plan.PlanId, out var lease))
            return Blocked(plan, "Another execution is active for this plan.", audit);

        using (lease)
        {
            var items = new List<OrchestrationExecutionItem>();
            using var timeout = new CancellationTokenSource(plan.Policy.ExecutionLimit);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, timeout.Token);
            foreach (var intent in Ordered(plan))
            {
                if (linked.IsCancellationRequested)
                    return Final(plan, items, OrchestrationResultState.TimedOut, "Execution timed out.");
                try
                {
                    if (intent is DriverComponentIntent driver)
                    {
                        var result = await _driverInstaller.InstallAsync(driver.Package, linked.Token)
                            .ConfigureAwait(false);
                        var driverState = DriverState(result);
                        items.Add(new(driver.IntentId, true, driverState, driver.Package.CandidateId, result.Messages));
                        if (driverState is OrchestrationResultState.WaitingForReboot or OrchestrationResultState.RequiresReboot)
                            return Final(plan, items, OrchestrationResultState.WaitingForReboot,
                                "Execution stopped at the reboot boundary.");
                        if (IsFailure(driverState) && plan.Policy.StopOnFirstFailure)
                            return Final(plan, items, OrchestrationResultState.Failed, "Execution stopped after the first failure.");
                    }
                    else if (intent is ApplicationComponentIntent application)
                    {
                        var result = await _applicationInstaller.InstallAsync(
                            application.Manifest, true, linked.Token).ConfigureAwait(false);
                        var applicationState = ApplicationState(result);
                        items.Add(new(application.IntentId, false, applicationState,
                            application.Manifest.CandidateId, result.Audit));
                        if (applicationState is OrchestrationResultState.WaitingForReboot or OrchestrationResultState.RequiresReboot)
                            return Final(plan, items, OrchestrationResultState.WaitingForReboot,
                                "Execution stopped at the reboot boundary.");
                        if (IsFailure(applicationState) && plan.Policy.StopOnFirstFailure)
                            return Final(plan, items, OrchestrationResultState.Failed, "Execution stopped after the first failure.");
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return Final(plan, items, OrchestrationResultState.Cancelled, "Execution was cancelled.");
                }
                catch (OperationCanceledException)
                {
                    return Final(plan, items, OrchestrationResultState.TimedOut, "Execution timed out.");
                }
            }
            var overallState = items.Any(item => IsFailure(item.State))
                ? OrchestrationResultState.PartiallyCompleted
                : OrchestrationResultState.Completed;
            return Final(plan, items, overallState, "Execution completed without crossing a reboot boundary.");
        }
    }

    private static IEnumerable<object> Ordered(OrchestrationPlan plan) =>
        plan.DriverIntents.Cast<object>().Concat(plan.ApplicationIntents)
            .OrderBy(item => item switch
            {
                DriverComponentIntent driver => driver.Order,
                ApplicationComponentIntent application => application.Order,
                _ => int.MaxValue
            });

    private static OrchestrationResultState DriverState(DriverInstallResult result) =>
        result.Outcome switch
        {
            DriverInstallOutcome.Succeeded => OrchestrationResultState.Completed,
            DriverInstallOutcome.RebootRequired => OrchestrationResultState.RequiresReboot,
            DriverInstallOutcome.Blocked => OrchestrationResultState.Blocked,
            DriverInstallOutcome.Cancelled => OrchestrationResultState.Cancelled,
            DriverInstallOutcome.TimedOut => OrchestrationResultState.TimedOut,
            _ => OrchestrationResultState.Failed
        };

    private static OrchestrationResultState ApplicationState(ApplicationInstallResult result) =>
        result.Outcome switch
        {
            ApplicationInstallOutcome.Succeeded => OrchestrationResultState.Completed,
            ApplicationInstallOutcome.RebootRequired => OrchestrationResultState.RequiresReboot,
            ApplicationInstallOutcome.Blocked => OrchestrationResultState.Blocked,
            ApplicationInstallOutcome.Cancelled => OrchestrationResultState.Cancelled,
            ApplicationInstallOutcome.TimedOut => OrchestrationResultState.TimedOut,
            _ => OrchestrationResultState.Failed
        };

    private static bool IsFailure(OrchestrationResultState state) =>
        state is OrchestrationResultState.Failed or OrchestrationResultState.Blocked
            or OrchestrationResultState.Cancelled or OrchestrationResultState.TimedOut;

    private static OrchestrationResult Blocked(OrchestrationPlan plan, string message,
        ICollection<string> audit) =>
        new(OrchestrationResultState.Blocked, Guid.NewGuid().ToString("N"),
            Array.Empty<OrchestrationExecutionItem>(), plan.Warnings,
            audit.Append(message).ToArray());

    private static OrchestrationResult Final(OrchestrationPlan plan,
        IReadOnlyList<OrchestrationExecutionItem> items, OrchestrationResultState state,
        string message) =>
        new(state, Guid.NewGuid().ToString("N"), items, plan.Warnings, new[] { message });
}
