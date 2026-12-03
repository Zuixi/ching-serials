using ChingSerials.Core;
using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Headless;
using ChingSerials.Mcp.Protocol;
using ChingSerials.Mcp.Tests.Support;
using Xunit;

namespace ChingSerials.Mcp.Tests.Headless;

/// <summary>Regression coverage for the M11.3 review findings (Spec 12 §3.3, §5.3, §6.2, §6.3).</summary>
public sealed class HeadlessReviewFixesTests
{
    private static readonly McpRequestContext _context =
        new(McpTransportKind.HeadlessStdio, "headless-review");

    [Fact]
    public async Task Invalid_match_mode_failure_policy_and_capture_format_are_rejected()
    {
        using var paths = new TestStoragePaths();
        var discovery = new FakePortDiscovery(TestPorts.Create("COM7"));
        var transports = new LoopbackTransportFactory();
        await using var service = new HeadlessSerialAgentService(
            WriteOptions("COM7"),
            transports,
            discovery,
            paths);
        await service.InitializeAsync();
        var tabId = (await service.DiscoverAsync(_context)).Value!.Tabs[0].TabId;
        await service.ExecuteConnectionAsync(
            _context,
            new McpConnectionRequest(McpConnectionAction.Open, TabId: tabId, PortName: "COM7"));

        var badMatchMode = await service.SendAsync(
            _context,
            new McpSendRequest(
                tabId,
                "x",
                Expect: new McpExpectSpec("bogus_mode", "ok", TimeoutMs: 100)));
        Assert.False(badMatchMode.Success);
        Assert.Equal(McpErrorCodes.InvalidArgument, badMatchMode.ErrorCode);

        var badStepMatchMode = await service.RunSequenceAsync(
            _context,
            new McpRunSequenceRequest(
                tabId,
                Steps:
                [
                    new McpInlineSequenceStep(
                        "x",
                        Expect: new McpExpectSpec("also_bogus", "ok", TimeoutMs: 100)),
                ]));
        Assert.False(badStepMatchMode.Success);
        Assert.Equal(McpErrorCodes.InvalidArgument, badStepMatchMode.ErrorCode);

        var badFailurePolicy = await service.RunSequenceAsync(
            _context,
            new McpRunSequenceRequest(
                tabId,
                Steps: [new McpInlineSequenceStep("x", OnFailure: "explode")]));
        Assert.False(badFailurePolicy.Success);
        Assert.Equal(McpErrorCodes.InvalidArgument, badFailurePolicy.ErrorCode);

        var badFormat = await service.ExecuteLogAsync(
            _context,
            new McpLogRequest(tabId, McpLogAction.CaptureStart, Format: "xml"));
        Assert.False(badFormat.Success);
        Assert.Equal(McpErrorCodes.InvalidArgument, badFormat.ErrorCode);
    }

    [Fact]
    public async Task Capture_accepts_a_two_hour_duration_bound()
    {
        using var paths = new TestStoragePaths();
        var discovery = new FakePortDiscovery(TestPorts.Create("COM7"));
        var transports = new LoopbackTransportFactory();
        await using var service = new HeadlessSerialAgentService(
            WriteOptions("COM7"),
            transports,
            discovery,
            paths);
        await service.InitializeAsync();
        var tabId = (await service.DiscoverAsync(_context)).Value!.Tabs[0].TabId;
        await service.ExecuteConnectionAsync(
            _context,
            new McpConnectionRequest(McpConnectionAction.Open, TabId: tabId, PortName: "COM7"));

        var started = await service.ExecuteLogAsync(
            _context,
            new McpLogRequest(
                tabId,
                McpLogAction.CaptureStart,
                Format: "text",
                MaxMb: 1,
                MaxDurationSeconds: 7_200));
        Assert.True(started.Success, started.Message);
        Assert.True(started.Value!.CaptureActive);

        var stopped = await service.ExecuteLogAsync(
            _context,
            new McpLogRequest(tabId, McpLogAction.CaptureStop));
        Assert.True(stopped.Success, stopped.Message);
    }

    [Fact]
    public void Synthetic_tab_id_normalizes_win32_port_prefix()
    {
        Assert.Equal(
            HeadlessSerialAgentService.ComputeSyntheticTabId("COM10"),
            HeadlessSerialAgentService.ComputeSyntheticTabId(@"\\.\COM10"));
    }

    [Fact]
    public async Task Released_for_flash_blocks_write_operations_and_open_requires_reconnect()
    {
        using var paths = new TestStoragePaths();
        var discovery = new FakePortDiscovery(TestPorts.Create("COM7"));
        var transports = new LoopbackTransportFactory();
        await using var service = new HeadlessSerialAgentService(
            WriteOptions("COM7"),
            transports,
            discovery,
            paths);
        await service.InitializeAsync();

        var tabId = (await service.DiscoverAsync(_context)).Value!.Tabs[0].TabId;
        var released = await service.ExecuteConnectionAsync(
            _context,
            new McpConnectionRequest(McpConnectionAction.ReleaseForFlash, TabId: tabId));
        Assert.True(released.Success);
        Assert.True(released.Value.IsReleasedForFlash);

        Assert.Equal(
            McpErrorCodes.ReleasedForFlash,
            (await service.SendAsync(_context, new McpSendRequest(tabId, "x"))).ErrorCode);

        Assert.Equal(
            McpErrorCodes.ReleasedForFlash,
            (await service.RunSequenceAsync(
                _context,
                new McpRunSequenceRequest(
                    tabId,
                    Steps: [new McpInlineSequenceStep("x")]))).ErrorCode);

        Assert.Equal(
            McpErrorCodes.ReleasedForFlash,
            (await service.ControlPinsAsync(
                _context,
                new McpLineControlRequest(tabId, McpLineAction.Set, Dtr: true))).ErrorCode);

        Assert.Equal(
            McpErrorCodes.ReleasedForFlash,
            (await service.ExecuteConnectionAsync(
                _context,
                new McpConnectionRequest(McpConnectionAction.Open, TabId: tabId, PortName: "COM7")))
                .ErrorCode);
    }

    [Fact]
    public async Task Open_is_idempotent_for_same_port_and_config_and_rejects_a_different_config()
    {
        using var paths = new TestStoragePaths();
        var discovery = new FakePortDiscovery(TestPorts.Create("COM7"));
        var transports = new LoopbackTransportFactory();
        await using var service = new HeadlessSerialAgentService(
            WriteOptions("COM7"),
            transports,
            discovery,
            paths);
        await service.InitializeAsync();
        var tabId = (await service.DiscoverAsync(_context)).Value!.Tabs[0].TabId;

        var same = await service.ExecuteConnectionAsync(
            _context,
            new McpConnectionRequest(McpConnectionAction.Open, TabId: tabId, PortName: "COM7"));
        Assert.True(same.Success);
        Assert.True(same.Value.IsConnected);

        var changed = await service.ExecuteConnectionAsync(
            _context,
            new McpConnectionRequest(
                McpConnectionAction.Open,
                TabId: tabId,
                PortName: "COM7",
                Config: new SerialConfig(BaudRate: 9_600)));
        Assert.False(changed.Success);
        Assert.Equal(McpErrorCodes.AlreadyConnected, changed.ErrorCode);
    }

    [Fact]
    public async Task Create_tab_preserves_full_serial_config_but_forces_pins_low()
    {
        using var paths = new TestStoragePaths();
        var discovery = new FakePortDiscovery(TestPorts.Create("COM7"));
        var transports = new LoopbackTransportFactory();
        await using var service = new HeadlessSerialAgentService(
            new HeadlessOptions(null, 115_200, AllowWrite: true, AllowHardwareControl: true, AllowCapture: false, AllPorts: true),
            transports,
            discovery,
            paths);

        var config = new SerialConfig(
            BaudRate: 57_600,
            DataBits: 7,
            Parity: SerialParity.Even,
            StopBits: SerialStopBits.Two,
            FlowControl: SerialFlowControl.RtsCts,
            InitialDtr: true,
            InitialRts: true);

        var opened = await service.ExecuteConnectionAsync(
            _context,
            new McpConnectionRequest(
                McpConnectionAction.Open,
                PortName: "COM7",
                CreateTab: true,
                Config: config));
        Assert.True(opened.Success);

        var discover = await service.DiscoverAsync(_context);
        var tab = Assert.Single(discover.Value!.Tabs);
        Assert.NotNull(tab.Config);
        Assert.Equal(57_600, tab.Config.BaudRate);
        Assert.Equal(7, tab.Config.DataBits);
        Assert.Equal(SerialParity.Even, tab.Config.Parity);
        Assert.Equal(SerialStopBits.Two, tab.Config.StopBits);
        Assert.Equal(SerialFlowControl.RtsCts, tab.Config.FlowControl);
        Assert.False(tab.Config.InitialDtr);
        Assert.False(tab.Config.InitialRts);
    }

    [Fact]
    public async Task Reconnect_polls_until_a_usb_re_enumerated_port_appears()
    {
        using var paths = new TestStoragePaths();
        var discovery = new FakePortDiscovery(TestPorts.Create("COM7"));
        var transports = new LoopbackTransportFactory();
        await using var service = new HeadlessSerialAgentService(
            WriteOptions("COM7"),
            transports,
            discovery,
            paths);
        await service.InitializeAsync();
        var tabId = (await service.DiscoverAsync(_context)).Value!.Tabs[0].TabId;

        await service.ExecuteConnectionAsync(
            _context,
            new McpConnectionRequest(McpConnectionAction.ReleaseForFlash, TabId: tabId));

        discovery.Ports.Clear();
        var reconnect = service.ExecuteConnectionAsync(
            _context,
            new McpConnectionRequest(
                McpConnectionAction.Reconnect,
                TabId: tabId,
                WaitForPortMs: 2_000));

        await Task.Delay(150);
        discovery.Add(TestPorts.Create("COM7", "fp:COM7"));

        var result = await reconnect;
        Assert.True(result.Success);
        Assert.True(result.Value.IsConnected);
        Assert.False(result.Value.IsReleasedForFlash);
    }

    [Fact]
    public async Task Send_rejects_wire_time_and_expect_budget_overruns()
    {
        using var paths = new TestStoragePaths();
        var discovery = new FakePortDiscovery(TestPorts.Create("COM7"), TestPorts.Create("COM8"));
        var transports = new LoopbackTransportFactory();
        await using var service = new HeadlessSerialAgentService(
            new HeadlessOptions(null, 115_200, AllowWrite: true, AllowHardwareControl: true, AllowCapture: false, AllPorts: true),
            transports,
            discovery,
            paths);

        var slow = await OpenAsync(service, "COM7", config: new SerialConfig(BaudRate: 300));
        var wireLimited = await service.SendAsync(
            _context,
            new McpSendRequest(slow, new string('a', 1_000)));
        Assert.False(wireLimited.Success);
        Assert.Equal(McpErrorCodes.PayloadTooLarge, wireLimited.ErrorCode);

        var medium = await OpenAsync(service, "COM8", config: new SerialConfig(BaudRate: 9_600));
        var budget = await service.SendAsync(
            _context,
            new McpSendRequest(
                medium,
                new string('a', 1_000),
                Expect: new McpExpectSpec("contains", "ok", TimeoutMs: 54_600)));
        Assert.False(budget.Success);
        Assert.Equal(McpErrorCodes.InvalidArgument, budget.ErrorCode);
    }

    [Fact]
    public async Task Sequence_bounds_and_pin_and_note_formats_match_spec()
    {
        using var paths = new TestStoragePaths();
        var discovery = new FakePortDiscovery(TestPorts.Create("COM7"));
        var transports = new LoopbackTransportFactory();
        await using var service = new HeadlessSerialAgentService(
            WriteOptions("COM7"),
            transports,
            discovery,
            paths);
        await service.InitializeAsync();
        var tabId = (await service.DiscoverAsync(_context)).Value!.Tabs[0].TabId;

        var tooMany = Enumerable.Range(0, 33)
            .Select(index => new McpInlineSequenceStep("x", Name: $"s{index}"))
            .ToArray();
        var sequence = await service.RunSequenceAsync(
            _context,
            new McpRunSequenceRequest(tabId, Steps: tooMany));
        Assert.False(sequence.Success);
        Assert.Equal(McpErrorCodes.InvalidArgument, sequence.ErrorCode);

        var pulse = await service.ControlPinsAsync(
            _context,
            new McpLineControlRequest(
                tabId,
                McpLineAction.PulseReset,
                PulseMs: 0,
                ResetProfile: "dtr_low"));
        Assert.True(pulse.Success);

        var invalidProfile = await service.ControlPinsAsync(
            _context,
            new McpLineControlRequest(
                tabId,
                McpLineAction.PulseReset,
                PulseMs: 10,
                ResetProfile: "nope"));
        Assert.False(invalidProfile.Success);
        Assert.Equal(McpErrorCodes.InvalidArgument, invalidProfile.ErrorCode);

        var emptyNote = await service.ExecuteLogAsync(
            _context,
            new McpLogRequest(tabId, McpLogAction.Note, Text: "  \t "));
        Assert.False(emptyNote.Success);
        Assert.Equal(McpErrorCodes.InvalidArgument, emptyNote.ErrorCode);

        var note = await service.ExecuteLogAsync(
            _context,
            new McpLogRequest(tabId, McpLogAction.Note, Text: "a\0b\nc"));
        Assert.True(note.Success);

        var markers = await service.ReadFramesAsync(
            _context,
            new McpReadRequest
            {
                TabId = tabId,
                Direction = McpReadDirection.Marker,
                Format = ReceiveViewMode.Text,
                SinceSeq = 0,
                MaxFrames = 50,
            });
        Assert.True(markers.Success);
        Assert.Contains(
            markers.Value!.Frames,
            frame => frame.Text is not null && frame.Text.Contains("marker:agent_note:abc", StringComparison.Ordinal));

        var status = await service.ExecuteLogAsync(
            _context,
            new McpLogRequest(tabId, McpLogAction.CaptureStatus));
        Assert.True(status.Success);
        Assert.False(status.Value!.CaptureActive);

        var prompt = await service.GetPromptAsync(
            _context,
            McpCatalog.DiagnoseBootLogPrompt,
            tabId,
            hint: null);
        Assert.True(prompt.Success);
        Assert.Contains(
            prompt.Value!.Messages,
            message => message.Text.Contains($"tab {tabId:D} as text", StringComparison.Ordinal));
    }

    private static HeadlessOptions WriteOptions(string port) => new(
        port,
        115_200,
        AllowWrite: true,
        AllowHardwareControl: true,
        AllowCapture: true,
        AllPorts: false);

    private static async Task<Guid> OpenAsync(
        HeadlessSerialAgentService service,
        string portName,
        SerialConfig config)
    {
        var opened = await service.ExecuteConnectionAsync(
            _context,
            new McpConnectionRequest(
                McpConnectionAction.Open,
                PortName: portName,
                CreateTab: true,
                Config: config));
        Assert.True(opened.Success);
        return opened.Value.TabId;
    }
}
