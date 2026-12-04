using ChingSerials.Core.Automation;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Tests.Automation;
using Xunit;

namespace ChingSerials.Core.Tests.Mcp;

public sealed class McpHardeningTests
{
    [Fact]
    public async Task ReadWithWait_DoesNotDropFrameCommittedAfterForwardScan()
    {
        var session = new FakeReadableSession();
        session.Append(FrameReadTestData.TextFrame(1, FrameDirection.Rx, "boot\r\n"));

        var engine = new FrameReadQueryEngine();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var readTask = engine.ReadAsync(
            session,
            new McpReadRequest
            {
                SinceSeq = 0,
                Direction = McpReadDirection.Rx,
                WaitPattern = "READY",
                WaitTimeoutMs = 2_000,
                SettleIdleMs = 0,
            },
            cts.Token);

        await Task.Delay(30, cts.Token);
        var readyFrame = FrameReadTestData.TextFrame(2, FrameDirection.Rx, "READY\r\n");
        session.Append(readyFrame);
        session.Emit(readyFrame);

        var result = await readTask;
        Assert.True(result.Success, result.Message);
        Assert.True(result.Value!.Matched);
        Assert.Contains(result.Value.Frames, static f => f.Text is not null && f.Text.Contains("READY", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadWithWait_HistoryTruncated_StillMatchesWaitPatternInLaterHistory()
    {
        var session = new FakeReadableSession();
        FrameReadTestData.SeedText(session.Frames, 20, static i => i == 15 ? "READY\r\n" : $"line-{i}\r\n");

        var engine = new FrameReadQueryEngine();
        var result = await engine.ReadAsync(
            session,
            new McpReadRequest
            {
                SinceSeq = 0,
                Direction = McpReadDirection.Rx,
                MaxFrames = 5,
                WaitPattern = "READY",
                WaitTimeoutMs = 500,
                SettleIdleMs = 0,
            });

        Assert.True(result.Success, result.Message);
        Assert.True(result.Value!.Matched);
        Assert.True(result.Value.Truncated);
        Assert.Equal(5, result.Value.Frames.Count);
        Assert.Equal(5, result.Value.NextSeq);
    }

    [Fact]
    public async Task ReadWithWait_LiveFilterRegex_EnforcesMaxScannedFramesAndRegexCpuBudget()
    {
        var session = new FakeReadableSession();
        var engine = new FrameReadQueryEngine(
            new FrameReadQueryLimits { MaxScannedFrames = 3, MaxRegexCpuMilliseconds = 50 });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var task = engine.ReadAsync(
            session,
            new McpReadRequest
            {
                Direction = McpReadDirection.Rx,
                FilterRegex = "NEVER_MATCHES",
                WaitTimeoutMs = 2_000,
                SettleIdleMs = 0,
            },
            cts.Token);

        await Task.Delay(30, cts.Token);
        for (var i = 1; i <= 6; i++)
        {
            var frame = FrameReadTestData.TextFrame(i, FrameDirection.Rx, $"noise-{i}\r\n");
            session.Append(frame);
            session.Emit(frame);
        }

        var result = await task;
        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.ScanBudgetExceeded, result.ErrorCode);
    }

    [Fact]
    public void StopwatchRegexCpuMeter_AccumulatesSubMillisecondSpans()
    {
        var meter = new StopwatchRegexCpuMeter();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 25)
        {
            using (meter.Measure())
            {
                Thread.SpinWait(1_000);
            }
        }

        Assert.True(meter.ElapsedMilliseconds >= 10, $"Expected >=10ms accumulated, got {meter.ElapsedMilliseconds}ms.");
    }

    [Fact]
    public async Task ReadForward_MarkerFrameDecodesUtf8EvenWhenRequestEncodingIsAscii()
    {
        var session = new FakeReadableSession();
        session.Append(FrameReadTestData.TextFrame(1, FrameDirection.Marker, "note: 中文日志", origin: FrameOrigin.Mcp));

        var engine = new FrameReadQueryEngine();
        var result = await engine.ReadAsync(
            session,
            new McpReadRequest
            {
                SinceSeq = 0,
                Direction = McpReadDirection.Marker,
                Encoding = TextEncodingKind.Ascii,
                Format = ReceiveViewMode.Text,
            });

        Assert.True(result.Success, result.Message);
        var frame = Assert.Single(result.Value!.Frames);
        Assert.Equal("note: 中文日志", frame.Text);
    }

    [Fact]
    public async Task ExecuteStepAsync_AbortsPromptlyOnStopAsyncAndDoesNotHang()
    {
        var session = new FakeSession();
        await using var runner = new InteractiveSequenceRunner("mcp-test-runner");

        var step = new SequenceStep(
            Id: "s1",
            Name: "WaitForever",
            Payload: "AT",
            Format: PayloadFormat.Text,
            LineEnding: LineEndingKind.None,
            Expectation: new SequenceStepExpectation("NEVER_ARRIVES", AutoReplyMatchMode.Contains, TimeoutMs: 30_000));

        var stepTask = runner.ExecuteStepAsync(session, step, FrameOrigin.Mcp);
        await Task.Delay(50);

        await runner.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => stepTask.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(SequenceRunMode.Idle, runner.Status.Mode);
        Assert.False(runner.Status.IsStepInFlight);
    }

    [Theory]
    [InlineData(@"\\server\share\ching", true)]
    [InlineData(@"//server/share/ching", true)]
    [InlineData(@"/\server\share\ching", true)]
    [InlineData(@"\/server\share\ching", true)]
    [InlineData(@"\\?\UNC\server\share\ching", true)]
    [InlineData(@"\\.\UNC\server\share\ching", true)]
    [InlineData(@"\\?\C:\Users\alice\AppData\Local\ChingSerials", false)]
    [InlineData(@"C:\Users\alice\AppData\Local\ChingSerials", false)]
    public void IsUncOrRemotePath_ClassifiesPathsAccurately(string path, bool expectedRemote)
    {
        Assert.Equal(expectedRemote, McpFileSecurity.IsUncOrRemotePath(path));
    }

    [Fact]
    public async Task OperationCoordinator_ClearsStaleConflictSource_AndPersistsPauseDespiteThrowingCallback()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ching-coord-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var paths = new TestStoragePaths(tempDir);
            using var store = new McpSettingsStore(paths, new AtomicJsonStore());
            using var coordinator = new McpOperationCoordinator();
            var tabId = Guid.NewGuid();

            using (var op1 = coordinator.CreateLinkedOperationCts("c1", tabId, isHttp: false, CancellationToken.None))
            {
                coordinator.CancelTabOperation(tabId, McpTabArbiter.ConflictUserSequence);
                Assert.True(op1.IsCancellationRequested);
                Assert.Equal(McpTabArbiter.ConflictUserSequence, coordinator.GetTabConflictSource(tabId));
            }

            // Starting a new operation on the same tab must clear the prior conflict source.
            using (var op2 = coordinator.CreateLinkedOperationCts("c2", tabId, isHttp: false, CancellationToken.None))
            {
                Assert.Null(coordinator.GetTabConflictSource(tabId));
                op2.Token.Register(static () => throw new InvalidOperationException("boom"));

                await coordinator.TriggerEmergencyPauseAsync(store);
                Assert.True(coordinator.IsEmergencyPaused);
                Assert.True(store.Current.IsEmergencyPaused);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void PolicyGate_ThrowingAuditSink_DoesNotLeakWaitSlot_AndAllowsBusMonitorNotes()
    {
        var tabId = Guid.NewGuid();
        var auth = new StaticAuthContext(new McpTabAuthorizationSnapshot(
            tabId,
            McpTabKind.BusMonitor,
            "Bus 1",
            IsMcpEnabled: true,
            DeviceFingerprint: null));
        var runtime = new StaticRuntime();

        var throwingSink = new ThrowingAuditSink();
        var gate = new McpPolicyGate(auth, runtime, throwingSink);

        Assert.Throws<InvalidOperationException>(() => gate.Evaluate(new McpPolicyRequest(
            "serial_read",
            McpCapability.Read,
            McpTransportKind.NamedPipe,
            "conn-1",
            TabId: tabId,
            IsBlockingWait: true)));

        Assert.Equal(0, gate.ActiveWaitCount);
        Assert.Equal(0, gate.GetConnectionWaitCount("conn-1"));
        Assert.Equal(0, gate.GetTabWaitCount(tabId));

        // BusMonitor note with AllowOnBusMonitor = true is permitted and audited with TabId.
        var auditLog = new McpAuditLog();
        var gate2 = new McpPolicyGate(auth, runtime, auditLog);
        using var noteDecision = gate2.Evaluate(new McpPolicyRequest(
            "serial_log",
            McpCapability.Write,
            McpTransportKind.NamedPipe,
            "conn-2",
            TabId: tabId,
            AllowOnBusMonitor: true));
        Assert.True(noteDecision.Allowed);
        Assert.Equal(tabId, Assert.Single(auditLog.GetRecent()).TabId);
    }

    [Fact]
    public void PipeName_PortableHash_IsCaseInsensitiveOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var upper = McpPipeName.ComputePortableHash(@"C:\Tools\ChingSerials\Data");
        var lower = McpPipeName.ComputePortableHash(@"c:\tools\chingserials\data");
        Assert.Equal(upper, lower);
    }

    [Fact]
    public void TabArbiter_CancelsActiveMcpOnReleasedForFlash_AndOnSlowPlainSend()
    {
        var releasedState = new McpTabArbitrationState(
            SessionState.Disconnected,
            IsReleasedForFlash: true,
            SequenceRunMode.Idle,
            SequenceRunMode.Idle,
            IsPeriodicActive: false,
            IsQuickSequenceActive: false,
            IsAutoReplyArmed: false,
            IsMcpWriteActive: true,
            IsMcpOperationActive: true);

        var releaseDecision = McpTabArbiter.Evaluate(releasedState, McpTabOperationKind.ConnectionReleaseForFlash);
        Assert.True(releaseDecision.Allowed);
        Assert.True(releaseDecision.MustCancelActiveMcpFirst);
        Assert.Equal(2_000, releaseDecision.McpLockWaitMs);

        var slowPlainSendState = new McpTabArbitrationState(
            SessionState.Connected,
            IsReleasedForFlash: false,
            SequenceRunMode.Idle,
            SequenceRunMode.Idle,
            IsPeriodicActive: false,
            IsQuickSequenceActive: false,
            IsAutoReplyArmed: false,
            IsMcpWriteActive: false,
            IsMcpOperationActive: true);

        var closeDecision = McpTabArbiter.Evaluate(
            slowPlainSendState,
            McpTabOperationKind.ConnectionClose,
            new McpTabArbitrationOptions(CancelActiveMcpOperation: true));
        Assert.True(closeDecision.Allowed);
        Assert.True(closeDecision.MustCancelActiveMcpFirst);
        Assert.Equal(2_000, closeDecision.McpLockWaitMs);
    }

    [Fact]
    public void WireTimeEstimator_LargePayloadLowBaud_ClampsWithoutOverflow()
    {
        var config = new SerialConfig(BaudRate: 1);
        var timeoutMs = WireTimeEstimator.ComputeWriteTimeoutMs(262_144, config);
        Assert.Equal(int.MaxValue, timeoutMs);
    }

    [Fact]
    public void AuditLog_LazyRing_WrapsAndReturnsNewestFirstWithoutErrors()
    {
        var log = new McpAuditLog();
        Assert.Empty(log.GetRecent());

        var badSubscriberCalled = false;
        log.Changed += (_, _) =>
        {
            badSubscriberCalled = true;
            throw new InvalidOperationException("subscriber failed");
        };

        for (var i = 1; i <= McpAuditLog.Capacity + 25; i++)
        {
            log.Record(new McpAuditEntry(
                DateTimeOffset.UtcNow,
                McpTransportKind.NamedPipe,
                "c",
                null,
                $"op-{i}",
                null,
                true,
                McpErrorCodes.None,
                0,
                null));
        }

        Assert.True(badSubscriberCalled);
        var recent = log.GetRecent(5);
        Assert.Equal(5, recent.Count);
        Assert.Equal($"op-{McpAuditLog.Capacity + 25}", recent[0].OperationName);
        Assert.Equal($"op-{McpAuditLog.Capacity + 21}", recent[4].OperationName);
    }

    private sealed class TestStoragePaths(string dir) : IStoragePaths
    {
        public bool IsPortableMode => false;
        public string DataDirectory => dir;
        public string SettingsFilePath => Path.Combine(dir, "settings.json");
        public string DeviceProfilesFilePath => Path.Combine(dir, "device-profiles.json");
        public string QuickCommandsFilePath => Path.Combine(dir, "quick-commands.json");
        public string AutoReplyRulesFilePath => Path.Combine(dir, "auto-reply-rules.json");
        public string SendHistoryFilePath => Path.Combine(dir, "send-history.json");
        public string SequencesFilePath => Path.Combine(dir, "sequences.json");
        public string ForwardRulesFilePath => Path.Combine(dir, "forward-rules.json");
        public string McpSettingsFilePath => Path.Combine(dir, "mcp.json");
        public string CapturesDirectory => Path.Combine(dir, "captures");
    }

    private sealed class StaticAuthContext(McpTabAuthorizationSnapshot tab) : IMcpAuthorizationContext
    {
        public McpTabAuthorizationSnapshot? TryGetTab(Guid tabId) => tabId == tab.TabId ? tab : null;
        public IReadOnlyList<McpTabAuthorizationSnapshot> GetOpenTabs() => [tab];
    }

    private sealed class StaticRuntime : IMcpRuntimeState
    {
        public McpSettings CurrentSettings => McpSettings.Default with { IsEnabled = true };
        public McpPolicyProfile GetEffectiveProfile() => new(false, McpAccessScope.PerTab, true, true, true, true);
        public bool IsEmergencyPaused => false;
        public event EventHandler? PolicyOrPauseChanged
        {
            add { }
            remove { }
        }
    }

    private sealed class ThrowingAuditSink : IMcpAuditSink
    {
        public void Record(McpAuditEntry entry) => throw new InvalidOperationException("audit failure");
        public IReadOnlyList<McpAuditEntry> GetRecent(int maxCount = 50) => [];
        public event EventHandler? Changed
        {
            add { }
            remove { }
        }
    }
}
