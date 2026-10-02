using SmartUpdate.Engine.Installation;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;
using SmartUpdate.Engine.Recovery;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class DriverRecoveryTests
{
    [Fact]
    public async Task RecoveryRequiresExplicitAuthorizationBeforeAdapter()
    {
        var adapter = new FakeRecoveryAdapter();
        var engine = CreateEngine(adapter, new FakeStateProvider(Current(), Current()));

        var result = await engine.RecoverAsync(Request(authorized: false));

        Assert.Equal(DriverRecoveryFailureReason.NotAuthorized, result.Failure);
        Assert.Equal(0, adapter.Calls);
    }

    [Fact]
    public async Task UnsupportedRollbackFailsClosedWithoutOperation()
    {
        var adapter = new FakeRecoveryAdapter { SupportsRollback = false };
        var engine = CreateEngine(adapter, new FakeStateProvider(Current(), Previous()));

        var result = await engine.RecoverAsync(Request());

        Assert.Equal(DriverRecoveryStatus.RollbackUnavailable, result.Status);
        Assert.Equal(DriverRecoveryOutcome.RollbackUnavailable, result.Outcome);
        Assert.Equal(0, adapter.Calls);
    }

    [Fact]
    public async Task RecoveryVerifiesPreviousStateOnTheRealDevice()
    {
        var adapter = new FakeRecoveryAdapter();
        var engine = CreateEngine(adapter, new FakeStateProvider(Current(), Previous()));

        var result = await engine.RecoverAsync(Request());

        Assert.Equal(DriverRecoveryStatus.Succeeded, result.Status);
        Assert.True(result.Verification!.Verified);
        Assert.Equal(1, adapter.Calls);
        Assert.Equal(DriverRecoveryMethod.Rollback, result.Method);
        Assert.NotNull(result.Transaction.CompletedAtUtc);
    }

    [Fact]
    public async Task ReinstallIsNotRelabeledAsRollback()
    {
        var adapter = new FakeRecoveryAdapter();
        var engine = CreateEngine(adapter, Request(DriverRecoveryMethod.Reinstall),
            new FakeStateProvider(Current(), Previous()));

        var result = await engine.RecoverAsync(Request(DriverRecoveryMethod.Reinstall));

        Assert.Equal(DriverRecoveryFailureReason.MethodNotSupported, result.Failure);
        Assert.Equal(0, adapter.Calls);
        Assert.Contains(result.Messages, message => message.Contains("not rollback", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DeviceDriftIsBlockedBeforeOperation()
    {
        var adapter = new FakeRecoveryAdapter();
        var request = Request();
        request = request with { ExpectedCurrentState = Previous() };
        var engine = CreateEngine(adapter, new FakeStateProvider(Current(), Previous()));

        var result = await engine.RecoverAsync(request);

        Assert.Equal(DriverRecoveryFailureReason.StateChanged, result.Failure);
        Assert.Equal(0, adapter.Calls);
    }

    [Fact]
    public async Task AdapterCancellationIsReportedAsCancelled()
    {
        var adapter = new FakeRecoveryAdapter { CancelOperation = true };
        var engine = CreateEngine(adapter, new FakeStateProvider(Current(), Previous()));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await engine.RecoverAsync(Request(), cancellation.Token);

        Assert.Equal(DriverRecoveryOutcome.Cancelled, result.Outcome);
    }

    [Fact]
    public async Task RebootRequiredIsReportedOnlyAfterVerification()
    {
        var adapter = new FakeRecoveryAdapter { RebootRequired = true };
        var engine = CreateEngine(adapter, new FakeStateProvider(Current(), Previous()));

        var result = await engine.RecoverAsync(Request());

        Assert.Equal(DriverRecoveryStatus.RebootRequired, result.Status);
        Assert.Equal(DriverRecoveryOutcome.RebootRequired, result.Outcome);
        Assert.Equal(DriverRecoveryRebootStatus.Required, result.RebootStatus);
    }

    [Fact]
    public async Task VerificationFailureNeverReportsSuccessfulRollback()
    {
        var adapter = new FakeRecoveryAdapter();
        var engine = CreateEngine(adapter, new FakeStateProvider(Current(), Current()));

        var result = await engine.RecoverAsync(Request());

        Assert.Equal(DriverRecoveryStatus.Failed, result.Status);
        Assert.Equal(DriverRecoveryFailureReason.VerificationFailed, result.Failure);
    }

    [Fact]
    public async Task TimeoutStopsRecoveryAndReportsTimedOut()
    {
        var adapter = new FakeRecoveryAdapter { Hang = true };
        var engine = CreateEngine(adapter, new FakeStateProvider(Current(), Previous()));

        var result = await engine.RecoverAsync(Request() with { Timeout = TimeSpan.FromMilliseconds(20) });

        Assert.Equal(DriverRecoveryOutcome.TimedOut, result.Outcome);
    }

    [Fact]
    public async Task ActiveDeviceTransactionIsRejected()
    {
        var adapter = new FakeRecoveryAdapter();
        var engine = new DriverRecoveryEngine(adapter,
            new FakeStateProvider(Current(), Previous()), new ExplicitRecoveryAuthorization(),
            new FakeEnvironment(), new AlwaysBusyGuard());

        var result = await engine.RecoverAsync(Request());

        Assert.Equal(DriverRecoveryFailureReason.Busy, result.Failure);
        Assert.Equal(0, adapter.Calls);
    }

    private static DriverRecoveryEngine CreateEngine(
        FakeRecoveryAdapter adapter, FakeStateProvider provider) =>
        new(adapter, provider, new ExplicitRecoveryAuthorization(),
            new FakeEnvironment(), new InMemoryRecoveryTransactionGuard());

    private static DriverRecoveryEngine CreateEngine(
        FakeRecoveryAdapter adapter, DriverRecoveryRequest ignored, FakeStateProvider provider) =>
        CreateEngine(adapter, provider);

    private static DriverRecoveryRequest Request(
        DriverRecoveryMethod method = DriverRecoveryMethod.Rollback,
        bool authorized = true) =>
        new(Identity(), method, Previous(), Current(), "install-transaction", authorized);

    private static DeviceIdentity Identity() =>
        new(@"PCI\VEN_1002&DEV_15E7", "GPU", "Test", "Display",
            new[] { InventoryNormalizer.ParseHardwareId(@"PCI\VEN_1002&DEV_15E7") },
            Array.Empty<NormalizedHardwareId>(), "x64", "10.0", "19045");

    private static DriverDeviceSnapshot Current() =>
        DriverDeviceSnapshot.FromInstalledDriver(Identity().DeviceInstanceId, Candidate("2.0"));

    private static DriverDeviceSnapshot Previous() =>
        DriverDeviceSnapshot.FromInstalledDriver(Identity().DeviceInstanceId, Candidate("1.0"));

    private static DriverCandidate Candidate(string version) =>
        new("1.0", "driver-" + version, "TestProvider", "TestManufacturer", "display.inf",
            "display.cat", version, "01/01/2025", DriverDateKind.Valid, SignatureState.Signed,
            WhqlState.Whql, "Display", null, "x64", "10.0", "19045",
            new[] { InventoryNormalizer.ParseHardwareId(@"PCI\VEN_1002&DEV_15E7") },
            Array.Empty<NormalizedHardwareId>(), "OEM");

    private sealed class FakeEnvironment : IRecoveryEnvironment
    {
        public bool IsWindows => true;
        public bool IsElevated => true;
    }

    private sealed class FakeStateProvider : IDeviceStateProvider
    {
        private readonly Queue<DriverDeviceSnapshot> _states;
        public FakeStateProvider(params DriverDeviceSnapshot[] states) =>
            _states = new Queue<DriverDeviceSnapshot>(states);
        public Task<DriverDeviceSnapshot> GetCurrentSnapshotAsync(
            DeviceIdentity device, CancellationToken cancellationToken = default) =>
            Task.FromResult(_states.Count == 0 ? Previous() : _states.Dequeue());
    }

    private sealed class FakeRecoveryAdapter : IWindowsDriverRecoveryAdapter
    {
        public bool SupportsRollback { get; set; } = true;
        public bool CancelOperation { get; set; }
        public bool RebootRequired { get; set; }
        public bool Hang { get; set; }
        public int Calls { get; private set; }

        public Task<DriverRecoveryAdapterCapabilities> GetCapabilitiesAsync(
            DeviceIdentity device, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriverRecoveryAdapterCapabilities(SupportsRollback, "fake",
                Array.Empty<string>()));

        public async Task<DriverRecoveryAdapterResult> RecoverAsync(
            DeviceIdentity device, DriverRecoveryMethod method,
            DriverDeviceSnapshot currentState, DriverDeviceSnapshot previousState,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            if (CancelOperation)
                throw new OperationCanceledException(cancellationToken);
            if (Hang)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new DriverRecoveryAdapterResult(
                DriverRecoveryAdapterStatus.Completed, DriverRecoveryFailureReason.None,
                RebootRequired, string.Empty, string.Empty, new[] { "fake rollback completed" });
        }
    }

    private sealed class AlwaysBusyGuard : IRecoveryTransactionGuard
    {
        public bool TryAcquire(string deviceInstanceId, string transactionId, out IDisposable lease)
        {
            lease = new DummyLease();
            return false;
        }

        private sealed class DummyLease : IDisposable
        {
            public void Dispose() { }
        }
    }
}
