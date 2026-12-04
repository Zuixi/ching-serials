using ChingSerials.Core.Forwarding;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ChingSerials.Core.Tests.Forwarding;

public sealed class PortForwarderEngineTests
{
    private static ForwardRule Rule(
        string id,
        string name = "Rule",
        ForwardMode mode = ForwardMode.Udp,
        ForwardDirection direction = ForwardDirection.SerialToNetworkOnly,
        string bindHost = "127.0.0.1",
        int listenPort = 0,
        string? remoteHost = null,
        int? remotePort = null,
        bool mirrorLocalTx = false) =>
        new(
            Id: id,
            Name: name,
            Mode: mode,
            Direction: direction,
            BindHost: bindHost,
            ListenPort: listenPort,
            RemoteHost: remoteHost,
            RemotePort: remotePort,
            MirrorLocalTx: mirrorLocalTx);

    private static ForwardRule UdpUnicastRule(string id, int remotePort = 7000) =>
        Rule(id, remoteHost: "127.0.0.1", remotePort: remotePort);

    private static DataFrame Frame(FrameDirection direction, params byte[] payload) =>
        new(1, DateTimeOffset.UnixEpoch, direction, payload);

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail("Timed out waiting for condition.");
    }

    [Fact]
    public async Task OnFrame_WhenNoRuleRuns_IsNoOpAndNeverThrows()
    {
        var factory = new ControlledEndpointFactory();
        await using var engine = new PortForwarderEngine(factory);
        var session = new ForwardingFakeSession();
        engine.Attach(session);

        session.EmitFrame(Frame(FrameDirection.Rx, 1, 2));
        session.EmitFrame(Frame(FrameDirection.Tx, 3));
        session.EmitFrame(Frame(FrameDirection.Marker));

        Assert.Empty(factory.Created);
        Assert.False(engine.IsRunning);
    }

    [Fact]
    public async Task OnFrame_AfterDispose_DoesNotThrow()
    {
        var factory = new ControlledEndpointFactory();
        var engine = new PortForwarderEngine(factory);
        engine.Attach(new ForwardingFakeSession());
        await engine.DisposeAsync();

        engine.OnFrame(Frame(FrameDirection.Rx, 9));
        engine.OnFrame(Frame(FrameDirection.Tx, 9));
        engine.OnFrame(Frame(FrameDirection.Marker));

        Assert.False(engine.IsRunning);
    }

    [Fact]
    public async Task OnFrame_SkipsMarkerAndTxWithoutMirroringRule()
    {
        var factory = new ControlledEndpointFactory();
        await using var engine = new PortForwarderEngine(factory);
        var session = new ForwardingFakeSession();
        engine.Attach(session);
        await engine.StartAllAsync([UdpUnicastRule("a", 7000), UdpUnicastRule("b", 7001)]);

        var first = factory.Find("a");
        var second = factory.Find("b");

        session.EmitFrame(Frame(FrameDirection.Marker));
        session.EmitFrame(Frame(FrameDirection.Tx, 1, 2, 3));
        await Task.Delay(100);

        Assert.Empty(first.Outbound);
        Assert.Empty(second.Outbound);

        session.EmitFrame(Frame(FrameDirection.Rx, 4, 5));
        await WaitUntilAsync(() => first.Outbound.Count == 1 && second.Outbound.Count == 1);

        Assert.Equal(new byte[] { 4, 5 }, first.Outbound[0]);
        Assert.Equal(new byte[] { 4, 5 }, second.Outbound[0]);
    }

    [Fact]
    public async Task FanOut_FiltersTxPerEndpoint()
    {
        var factory = new ControlledEndpointFactory();
        await using var engine = new PortForwarderEngine(factory);
        var session = new ForwardingFakeSession();
        engine.Attach(session);

        var bidirectional = Rule("bidir", direction: ForwardDirection.Bidirectional, remoteHost: "127.0.0.1", remotePort: 7100);
        var mirroring = Rule("mirror", mirrorLocalTx: true, remoteHost: "127.0.0.1", remotePort: 7101);
        await engine.StartAllAsync([bidirectional, mirroring]);

        var bidirEndpoint = factory.Find("bidir");
        var mirrorEndpoint = factory.Find("mirror");

        session.EmitFrame(Frame(FrameDirection.Tx, 7, 7));
        await WaitUntilAsync(() => mirrorEndpoint.Outbound.Count == 1);
        Assert.Empty(bidirEndpoint.Outbound);

        session.EmitFrame(Frame(FrameDirection.Rx, 8));
        await WaitUntilAsync(() => bidirEndpoint.Outbound.Count == 1 && mirrorEndpoint.Outbound.Count == 2);
    }

    [Fact]
    public async Task IngressOverflow_IncrementsTotalIngressDropped()
    {
        var factory = new ControlledEndpointFactory();
        await using var engine = new PortForwarderEngine(factory);
        var session = new ForwardingFakeSession();
        engine.Attach(session);
        await engine.StartRuleAsync(UdpUnicastRule("a"));

        ForwardEngineStatus? latest = null;
        engine.StatusChanged += (_, status) => latest = status;

        var endpoint = factory.Find("a");
        endpoint.EnqueueGate.Reset();

        for (var i = 0; i < ForwardingLimits.IngressChannelCapacity + 200; i++)
        {
            session.EmitFrame(Frame(FrameDirection.Rx, 1));
        }

        endpoint.EnqueueGate.Set();
        await engine.StopAllAsync();

        Assert.NotNull(latest);
        Assert.True(latest!.Value.TotalIngressDropped > 0);
    }

    [Fact]
    public async Task Attach_IsIdempotentAndSwitchingSessionsDetachesPriorTap()
    {
        var factory = new ControlledEndpointFactory();
        await using var engine = new PortForwarderEngine(factory);
        var first = new ForwardingFakeSession();
        var second = new ForwardingFakeSession();

        engine.Attach(first);
        engine.Attach(first);
        Assert.Equal(new[] { PortForwarderEngine.TapId }, first.AttachedTapIds);

        engine.AttachReadOnly(first);
        Assert.True(engine.IsReadOnly);
        engine.Attach(first);
        Assert.True(engine.IsReadOnly);

        engine.Attach(second);
        Assert.False(engine.IsReadOnly);
        Assert.Empty(first.AttachedTapIds);
        Assert.Equal(new[] { PortForwarderEngine.TapId }, second.AttachedTapIds);
    }

    [Fact]
    public async Task StartRule_WhenDetached_Throws()
    {
        var factory = new ControlledEndpointFactory();
        await using var engine = new PortForwarderEngine(factory);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => engine.StartRuleAsync(UdpUnicastRule("a")));
    }

    [Fact]
    public async Task AttachReadOnly_SuppressesInboundWrites()
    {
        var factory = new ControlledEndpointFactory();
        await using var engine = new PortForwarderEngine(factory);
        var session = new ForwardingFakeSession();
        engine.Attach(session);
        await engine.StartRuleAsync(
            Rule("bidir", direction: ForwardDirection.Bidirectional, remoteHost: "127.0.0.1", remotePort: 7200));

        var endpoint = factory.Find("bidir");
        await endpoint.SimulateInboundAsync([1, 2, 3]);
        Assert.Single(session.RawSends);
        Assert.Equal(new byte[] { 1, 2, 3 }, session.RawSends[0].Payload);

        engine.AttachReadOnly(session);
        Assert.True(engine.IsReadOnly);

        await endpoint.SimulateInboundAsync([4, 5]);
        Assert.Single(session.RawSends);
        Assert.Equal(2, engine.Snapshots.Single().SuppressedInbound);
    }

    [Fact]
    public async Task InboundWrites_SuppressedWhenBlockedOrDisconnected()
    {
        var factory = new ControlledEndpointFactory();
        await using var engine = new PortForwarderEngine(factory);
        var session = new ForwardingFakeSession();
        engine.Attach(session);
        await engine.StartRuleAsync(
            Rule("bidir", direction: ForwardDirection.Bidirectional, remoteHost: "127.0.0.1", remotePort: 7300));

        var endpoint = factory.Find("bidir");

        engine.IsInboundWriteBlocked = true;
        await endpoint.SimulateInboundAsync([1]);
        Assert.Empty(session.RawSends);

        engine.IsInboundWriteBlocked = false;
        session.RaiseStateChanged(SessionState.Reconnecting);
        await endpoint.SimulateInboundAsync([2]);
        Assert.Empty(session.RawSends);

        Assert.True(engine.IsRunning);
        Assert.Equal(2, engine.Snapshots.Single().SuppressedInbound);

        session.RaiseStateChanged(SessionState.Connected);
        await endpoint.SimulateInboundAsync([3]);
        Assert.Single(session.RawSends);

        engine.Detach();
        await endpoint.SimulateInboundAsync([4]);
        Assert.Single(session.RawSends);
        Assert.True(engine.IsRunning);
        Assert.Equal(ForwardRuleState.Listening, engine.Snapshots.Single().State);
    }

    [Fact]
    public async Task InboundWriteFailure_IncrementsFailureCounter()
    {
        var factory = new ControlledEndpointFactory();
        await using var engine = new PortForwarderEngine(factory);
        var session = new ForwardingFakeSession
        {
            SendRawException = new SerialTransportException(SerialErrorKind.WriteFailed, "boom"),
        };
        engine.Attach(session);
        await engine.StartRuleAsync(
            Rule("bidir", direction: ForwardDirection.Bidirectional, remoteHost: "127.0.0.1", remotePort: 7350));

        await factory.Find("bidir").SimulateInboundAsync([1, 2]);

        Assert.Equal(1, engine.Snapshots.Single().InboundWriteFailures);
        Assert.Equal(0, engine.Snapshots.Single().BytesNetworkToSerial);
    }

    [Fact]
    public async Task StartAll_DuplicateTarget_FaultsOnlyTheDuplicate()
    {
        var factory = new ControlledEndpointFactory();
        await using var engine = new PortForwarderEngine(factory);
        engine.Attach(new ForwardingFakeSession());

        await engine.StartAllAsync(
        [
            UdpUnicastRule("a", 7000),
            UdpUnicastRule("b", 7000),
            UdpUnicastRule("c", 7001),
        ]);

        Assert.Equal(2, factory.Created.Count);

        var snapshots = engine.Snapshots;
        Assert.Equal(ForwardRuleState.Listening, snapshots.Single(s => s.RuleId == "a").State);
        Assert.Equal(ForwardRuleState.Listening, snapshots.Single(s => s.RuleId == "c").State);
        var duplicate = snapshots.Single(s => s.RuleId == "b");
        Assert.Equal(ForwardRuleState.Faulted, duplicate.State);
        Assert.Equal(ForwardRuleValidator.ErrorEndpointConflict, duplicate.LastErrorKey);
        Assert.True(engine.IsRunning);
    }

    [Fact]
    public async Task StartRule_SameIdTwice_ReplacesWithoutLeakingThePriorEndpoint()
    {
        var factory = new ControlledEndpointFactory();
        await using var engine = new PortForwarderEngine(factory);
        engine.Attach(new ForwardingFakeSession());

        await engine.StartRuleAsync(UdpUnicastRule("a", 7005));
        await engine.StartRuleAsync(UdpUnicastRule("a", 7006));

        var created = factory.Created;
        Assert.Equal(2, created.Count);
        Assert.Equal(ForwardRuleState.Stopped, created[0].State);
        Assert.Single(engine.Snapshots);
        Assert.True(engine.IsRunning);
    }

    [Fact]
    public async Task StartAll_InvalidReplacement_StopsPriorEndpointBeforeFaulting()
    {
        var factory = new ControlledEndpointFactory();
        await using var engine = new PortForwarderEngine(factory);
        engine.Attach(new ForwardingFakeSession());

        await engine.StartRuleAsync(UdpUnicastRule("a", 7007));
        await engine.StartAllAsync([Rule("a", name: " ")]);

        Assert.Equal(ForwardRuleState.Stopped, factory.Created[0].State);
        var snapshot = Assert.Single(engine.Snapshots);
        Assert.Equal(ForwardRuleState.Faulted, snapshot.State);
        Assert.Equal(ForwardRuleValidator.ErrorInvalidName, snapshot.LastErrorKey);
    }

    [Fact]
    public async Task StartRule_InvalidRule_ThrowsForwardRuleValidationException()
    {
        var factory = new ControlledEndpointFactory();
        await using var engine = new PortForwarderEngine(factory);
        engine.Attach(new ForwardingFakeSession());

        var ex = await Assert.ThrowsAsync<ForwardRuleValidationException>(
            () => engine.StartRuleAsync(Rule("a", name: " ")));

        Assert.Equal(ForwardRuleValidator.ErrorInvalidName, ex.ErrorKey);
        Assert.Empty(factory.Created);
    }

    [Fact]
    public async Task StartAll_HybridUdpDuplicateListenPort_FaultsOnlyDuplicate()
    {
        var factory = new ControlledEndpointFactory();
        await using var engine = new PortForwarderEngine(factory);
        engine.Attach(new ForwardingFakeSession());

        await engine.StartAllAsync(
        [
            Rule("a", bindHost: "127.0.0.1", listenPort: 7010, remoteHost: "127.0.0.1", remotePort: 8001),
            Rule("b", bindHost: "127.0.0.1", listenPort: 7010, remoteHost: "127.0.0.1", remotePort: 8002),
        ]);

        Assert.Single(factory.Created);
        var duplicate = engine.Snapshots.Single(s => s.RuleId == "b");
        Assert.Equal(ForwardRuleState.Faulted, duplicate.State);
        Assert.Equal(ForwardRuleValidator.ErrorEndpointConflict, duplicate.LastErrorKey);
    }

    [Fact]
    public async Task StartRule_UnexpectedEndpointStartException_DisposesEndpointAndFaultsRule()
    {
        var factory = new ControlledEndpointFactory
        {
            StartException = new InvalidDataException("unexpected bind failure"),
        };
        await using var engine = new PortForwarderEngine(factory);
        engine.Attach(new ForwardingFakeSession());

        await engine.StartRuleAsync(UdpUnicastRule("a", 7015));

        var endpoint = Assert.Single(factory.Created);
        Assert.Equal(ForwardRuleState.Stopped, endpoint.State);
        Assert.Equal(1, endpoint.DisposeCount);

        var snapshot = Assert.Single(engine.Snapshots);
        Assert.Equal(ForwardRuleState.Faulted, snapshot.State);
        Assert.Equal(ForwardRuleValidator.ErrorConnectFailed, snapshot.LastErrorKey);
        Assert.False(engine.IsRunning);
    }

    [Fact]
    public async Task AddForwardingCore_ResolvesEngineWithScopeValidation()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ChingSerialsTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            File.WriteAllText(Path.Combine(tempRoot, "portable.txt"), string.Empty);
            var services = new ServiceCollection();
            services.AddSingleton<IStoragePaths>(_ => new StoragePaths(tempRoot, tempRoot));
            services.AddSingleton<IAtomicJsonStore, AtomicJsonStore>();
            services.AddForwardingCore();

            await using var provider = services.BuildServiceProvider(
                new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

            Assert.NotNull(provider.GetRequiredService<IForwardRuleStore>());
            await using var scope = provider.CreateAsyncScope();
            var engine = scope.ServiceProvider.GetRequiredService<IPortForwarderEngine>();
            Assert.False(engine.IsRunning);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task StartAll_InvalidRule_FaultsWithoutStoppingOthers()
    {
        var factory = new ControlledEndpointFactory();
        await using var engine = new PortForwarderEngine(factory);
        engine.Attach(new ForwardingFakeSession());

        await engine.StartAllAsync(
        [
            UdpUnicastRule("valid", 7002),
            Rule("invalid", name: " "),
        ]);

        Assert.Single(factory.Created);
        var invalid = engine.Snapshots.Single(s => s.RuleId == "invalid");
        Assert.Equal(ForwardRuleState.Faulted, invalid.State);
        Assert.Equal(ForwardRuleValidator.ErrorInvalidName, invalid.LastErrorKey);
        Assert.True(engine.IsRunning);
    }

    [Fact]
    public async Task IsEnabled_MirrorsIsRunningAndSetterDoesNotTearDown()
    {
        var factory = new ControlledEndpointFactory();
        await using var engine = new PortForwarderEngine(factory);
        engine.Attach(new ForwardingFakeSession());

        Assert.False(engine.IsEnabled);
        engine.IsEnabled = true;
        Assert.False(engine.IsEnabled);

        await engine.StartRuleAsync(UdpUnicastRule("a", 7003));
        Assert.True(engine.IsEnabled);

        engine.IsEnabled = false;
        Assert.True(engine.IsEnabled);
        Assert.True(engine.IsRunning);

        await engine.StopAllAsync();
        Assert.False(engine.IsEnabled);
        Assert.False(engine.IsRunning);
    }

    [Fact]
    public async Task StopRule_UnknownId_IsNoOp()
    {
        var factory = new ControlledEndpointFactory();
        await using var engine = new PortForwarderEngine(factory);
        engine.Attach(new ForwardingFakeSession());

        await engine.StopRuleAsync("missing");
        await engine.StopAllAsync();

        Assert.False(engine.IsRunning);
        Assert.Empty(engine.Snapshots);
    }

    [Fact]
    public async Task DisposedEngine_RejectsStartsAndToleratesStops()
    {
        var factory = new ControlledEndpointFactory();
        var engine = new PortForwarderEngine(factory);
        engine.Attach(new ForwardingFakeSession());
        await engine.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => engine.StartRuleAsync(UdpUnicastRule("a")));
        await engine.StopRuleAsync("a");
        await engine.StopAllAsync();

        Assert.False(engine.IsAttached);
        Assert.False(engine.IsRunning);
    }

    [Fact]
    public async Task ConcurrentStartAndDispose_SerializedWithoutLeaks()
    {
        for (var iteration = 0; iteration < 10; iteration++)
        {
            var factory = new ControlledEndpointFactory();
            var engine = new PortForwarderEngine(factory);
            engine.Attach(new ForwardingFakeSession());

            var startTask = engine.StartAllAsync([UdpUnicastRule("a")]);
            var disposeTask = engine.DisposeAsync().AsTask();

            await Task.WhenAll(IgnoreExpectedStartFailureAsync(startTask), disposeTask);

            Assert.Empty(engine.Snapshots);
            Assert.False(engine.IsRunning);
            foreach (var endpoint in factory.Created)
            {
                Assert.Equal(ForwardRuleState.Stopped, endpoint.State);
            }
        }
    }

    private static async Task IgnoreExpectedStartFailureAsync(Task startTask)
    {
        try
        {
            await startTask;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            // A start racing disposal may legitimately observe a disposed engine.
        }
    }

    [Fact]
    public async Task StatusChangedHandlerThatThrows_DoesNotBreakEngine()
    {
        var factory = new ControlledEndpointFactory();
        await using var engine = new PortForwarderEngine(factory);
        engine.Attach(new ForwardingFakeSession());
        engine.StatusChanged += (_, _) => throw new InvalidOperationException("handler failure");

        await engine.StartRuleAsync(UdpUnicastRule("a", 7004));

        Assert.True(engine.IsRunning);
    }

    [Fact]
    public async Task StartRule_EndpointConflict_ThrowsAndFaultsOnlySecondRule()
    {
        var factory = new ControlledEndpointFactory();
        await using var engine = new PortForwarderEngine(factory);
        engine.Attach(new ForwardingFakeSession());

        await engine.StartRuleAsync(UdpUnicastRule("a", 7020));

        var ex = await Assert.ThrowsAsync<ForwardRuleValidationException>(
            () => engine.StartRuleAsync(UdpUnicastRule("b", 7020)));

        Assert.Equal(ForwardRuleValidator.ErrorEndpointConflict, ex.ErrorKey);
        Assert.Single(factory.Created);
        var conflictSnapshot = engine.Snapshots.Single(s => s.RuleId == "b");
        Assert.Equal(ForwardRuleState.Faulted, conflictSnapshot.State);
        Assert.Equal(ForwardRuleValidator.ErrorEndpointConflict, conflictSnapshot.LastErrorKey);
        Assert.Equal(ForwardRuleState.Listening, engine.Snapshots.Single(s => s.RuleId == "a").State);
    }

    [Fact]
    public async Task StartAll_WildcardAndCanonicalIpv6Conflicts_RespectDualModeBoundary()
    {
        var factory = new ControlledEndpointFactory();
        await using var engine = new PortForwarderEngine(factory);
        engine.Attach(new ForwardingFakeSession());

        await engine.StartAllAsync(
        [
            Rule("v4-wild", mode: ForwardMode.TcpServer, bindHost: "0.0.0.0", listenPort: 7021),
            Rule("v4-loop", mode: ForwardMode.TcpServer, bindHost: "127.0.0.1", listenPort: 7021),
            Rule("v6-loop", mode: ForwardMode.TcpServer, bindHost: "::1", listenPort: 7021),
            Rule("cli-a", mode: ForwardMode.TcpClient, remoteHost: "::1", remotePort: 7022),
            Rule("cli-b", mode: ForwardMode.TcpClient, remoteHost: "0:0:0:0:0:0:0:1", remotePort: 7022),
        ]);

        var snapshots = engine.Snapshots.ToDictionary(s => s.RuleId);
        Assert.Equal(ForwardRuleState.Listening, snapshots["v4-wild"].State);
        Assert.Equal(ForwardRuleState.Faulted, snapshots["v4-loop"].State);
        Assert.Equal(ForwardRuleValidator.ErrorEndpointConflict, snapshots["v4-loop"].LastErrorKey);
        // Single-stack v6 ::1 does not conflict with v4 0.0.0.0 on the same port.
        Assert.Equal(ForwardRuleState.Listening, snapshots["v6-loop"].State);
        Assert.Equal(ForwardRuleState.Listening, snapshots["cli-a"].State);
        Assert.Equal(ForwardRuleState.Faulted, snapshots["cli-b"].State);
        Assert.Equal(ForwardRuleValidator.ErrorEndpointConflict, snapshots["cli-b"].LastErrorKey);
    }

    [Fact]
    public async Task StartAll_WhenFirstRuleFaultsBind_SecondRuleDoesNotReportFalseConflict()
    {
        var factory = new FaultOnStartFactory(ForwardRuleValidator.ErrorBindFailed);
        await using var engine = new PortForwarderEngine(factory);
        engine.Attach(new ForwardingFakeSession());

        await engine.StartAllAsync(
        [
            Rule("a", mode: ForwardMode.TcpServer, bindHost: "127.0.0.1", listenPort: 7025),
            Rule("b", mode: ForwardMode.TcpServer, bindHost: "127.0.0.1", listenPort: 7025),
        ]);

        Assert.Equal(2, factory.CreateCalls);
        var snapshots = engine.Snapshots.ToDictionary(s => s.RuleId);
        Assert.Equal(ForwardRuleValidator.ErrorBindFailed, snapshots["a"].LastErrorKey);
        Assert.Equal(ForwardRuleValidator.ErrorBindFailed, snapshots["b"].LastErrorKey);
    }

    [Fact]
    public async Task StartRule_NullId_ThrowsValidationExceptionAndStopClearsFaultedSnapshot()
    {
        var factory = new ControlledEndpointFactory();
        await using var engine = new PortForwarderEngine(factory);
        engine.Attach(new ForwardingFakeSession());

        var ex = await Assert.ThrowsAsync<ForwardRuleValidationException>(
            () => engine.StartRuleAsync(Rule(null!, name: "Valid Name")));
        Assert.Equal(ForwardRuleValidator.ErrorInvalidId, ex.ErrorKey);

        await engine.StartAllAsync([Rule("faulted", name: " ")]);
        Assert.Single(engine.Snapshots);

        await engine.StopRuleAsync("faulted");
        Assert.Empty(engine.Snapshots);
    }

    private sealed class FaultOnStartFactory(string errorKey) : IForwardEndpointFactory
    {
        public int CreateCalls { get; private set; }

        public IForwardEndpoint Create(
            ForwardRule rule,
            ForwardInboundAsync onInbound,
            Action<ForwardRuleSnapshot> onSnapshotChanged,
            TimeProvider timeProvider)
        {
            CreateCalls++;
            return new FaultOnStartEndpoint(rule, errorKey, onSnapshotChanged, timeProvider);
        }
    }

    private sealed class FaultOnStartEndpoint(
        ForwardRule rule,
        string errorKey,
        Action<ForwardRuleSnapshot> onSnapshotChanged,
        TimeProvider timeProvider) : IForwardEndpoint
    {
        private ForwardRuleSnapshot _snapshot = new(
            rule.Id, rule.Mode, ForwardRuleState.Stopped, null, 0, 0, 0, 0, 0, 0, 0, 0, 0, null, null);

        public string RuleId => rule.Id;

        public ForwardRuleSnapshot Snapshot => _snapshot;

        public bool MirrorLocalTx => rule.MirrorLocalTx;

        public Task StartAsync(CancellationToken ct)
        {
            _snapshot = _snapshot with
            {
                State = ForwardRuleState.Faulted,
                LastErrorKey = errorKey,
                LastStateChangeUtc = timeProvider.GetUtcNow(),
            };
            onSnapshotChanged(_snapshot);
            return Task.CompletedTask;
        }

        public void EnqueueOutbound(ReadOnlyMemory<byte> payload)
        {
        }

        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
