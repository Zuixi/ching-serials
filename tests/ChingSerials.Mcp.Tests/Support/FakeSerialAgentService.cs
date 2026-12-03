using ChingSerials.Core;
using ChingSerials.Core.Mcp;

namespace ChingSerials.Mcp.Tests.Support;

/// <summary>Configurable <see cref="ISerialAgentService"/> used by protocol/tool tests.</summary>
internal sealed class FakeSerialAgentService : ISerialAgentService
{
    public static readonly Guid DefaultTabId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    public List<McpRequestContext> Contexts { get; } = [];

    public AgentResult<McpDiscoverResult> DiscoverResult { get; set; } =
        AgentResult<McpDiscoverResult>.Ok(CreateDiscoverResult());

    public AgentResult<ConnectionOperationResult> ConnectionResult { get; set; } =
        AgentResult<ConnectionOperationResult>.Ok(
            new ConnectionOperationResult(DefaultTabId, SessionState.Connected, true, false, "COM5", false));

    public AgentResult<McpReadResult> ReadResult { get; set; } = CreateReadResult();

    public AgentResult<McpSendResult> SendResult { get; set; } = CreateSendResult();

    public AgentResult<McpRunSequenceResult> RunSequenceResult { get; set; } =
        CreateRunSequenceResult();

    public AgentResult<McpWaveformSummaryResult> WaveformResult { get; set; } =
        AgentResult<McpWaveformSummaryResult>.Ok(
            new McpWaveformSummaryResult(
            [
                new McpWaveformChannelSummary("temperature", 10, 20.5, 25.5, 23.0, 24.5),
            ]));

    public AgentResult<PinControlResult> PinResult { get; set; } =
        AgentResult<PinControlResult>.Ok(
            new PinControlResult(DefaultTabId, new PinSignals(true, false, true, false, false, false), true));

    public AgentResult<McpLogResult> LogResult { get; set; } =
        AgentResult<McpLogResult>.Ok(
            new McpLogResult(DefaultTabId, "note", 42, false, null, null, null));

    public AgentResult<IReadOnlyList<McpPortInfo>> PortsResult { get; set; } =
        AgentResult<IReadOnlyList<McpPortInfo>>.Ok(CreateDiscoverResult().Ports);

    public AgentResult<McpDiscoverResult> SessionsResult
    {
        get => DiscoverResult;
        set => DiscoverResult = value;
    }

    public AgentResult<McpReadResult> RecentResult
    {
        get => ReadResult;
        set => ReadResult = value;
    }

    public AgentResult<McpPromptPayload> PromptResult { get; set; } =
        AgentResult<McpPromptPayload>.Ok(
            new McpPromptPayload(
                McpCatalog_DiagnoseBootLog(),
                "Diagnose a boot log.",
                [new McpPromptMessage("user", "Analyze the boot log for tab 11111111-2222-3333-4444-555555555555.")]));

    public Func<McpSendRequest, AgentResult<McpSendResult>>? SendHandler { get; set; }

    public McpRunSequenceRequest? LastSequenceRequest { get; private set; }

    public McpConnectionRequest? LastConnectionRequest { get; private set; }

    public McpReadRequest? LastReadRequest { get; private set; }

    public McpSendRequest? LastSendRequest { get; private set; }

    public McpLogRequest? LastLogRequest { get; private set; }

    public string? LastPromptName { get; private set; }

    public Guid? LastPromptTabId { get; private set; }

    public string? LastPromptHint { get; private set; }

    public Task<AgentResult<McpDiscoverResult>> DiscoverAsync(
        McpRequestContext context,
        CancellationToken ct = default)
    {
        Contexts.Add(context);
        return Task.FromResult(DiscoverResult);
    }

    public Task<AgentResult<ConnectionOperationResult>> ExecuteConnectionAsync(
        McpRequestContext context,
        McpConnectionRequest request,
        CancellationToken ct = default)
    {
        Contexts.Add(context);
        LastConnectionRequest = request;
        return Task.FromResult(ConnectionResult);
    }

    public Task<AgentResult<McpReadResult>> ReadFramesAsync(
        McpRequestContext context,
        McpReadRequest request,
        CancellationToken ct = default)
    {
        Contexts.Add(context);
        LastReadRequest = request;
        return Task.FromResult(ReadResult);
    }

    public Task<AgentResult<McpSendResult>> SendAsync(
        McpRequestContext context,
        McpSendRequest request,
        CancellationToken ct = default)
    {
        Contexts.Add(context);
        LastSendRequest = request;
        return Task.FromResult(SendHandler?.Invoke(request) ?? SendResult);
    }

    public Task<AgentResult<McpRunSequenceResult>> RunSequenceAsync(
        McpRequestContext context,
        McpRunSequenceRequest request,
        IProgress<McpSequenceProgress>? progress = null,
        CancellationToken ct = default)
    {
        Contexts.Add(context);
        LastSequenceRequest = request;

        if (request.Steps is { Count: > 0 })
        {
            for (var index = 0; index < request.Steps.Count; index++)
            {
                progress?.Report(
                    new McpSequenceProgress(index + 1, request.Steps.Count, request.Steps[index].Name ?? $"step-{index + 1}", "matched", 1));
            }
        }

        return Task.FromResult(RunSequenceResult);
    }

    public Task<AgentResult<McpWaveformSummaryResult>> GetWaveformSummaryAsync(
        McpRequestContext context,
        McpWaveformSummaryRequest request,
        CancellationToken ct = default)
    {
        Contexts.Add(context);
        return Task.FromResult(WaveformResult);
    }

    public Task<AgentResult<PinControlResult>> ControlPinsAsync(
        McpRequestContext context,
        McpLineControlRequest request,
        CancellationToken ct = default)
    {
        Contexts.Add(context);
        return Task.FromResult(PinResult);
    }

    public Task<AgentResult<McpLogResult>> ExecuteLogAsync(
        McpRequestContext context,
        McpLogRequest request,
        CancellationToken ct = default)
    {
        Contexts.Add(context);
        LastLogRequest = request;
        return Task.FromResult(LogResult);
    }

    public Task<AgentResult<IReadOnlyList<McpPortInfo>>> ReadPortsResourceAsync(
        McpRequestContext context,
        CancellationToken ct = default)
    {
        Contexts.Add(context);
        return Task.FromResult(PortsResult);
    }

    public Task<AgentResult<McpDiscoverResult>> ReadSessionsResourceAsync(
        McpRequestContext context,
        CancellationToken ct = default)
    {
        Contexts.Add(context);
        return Task.FromResult(DiscoverResult);
    }

    public Task<AgentResult<McpReadResult>> ReadRecentResourceAsync(
        McpRequestContext context,
        Guid tabId,
        CancellationToken ct = default)
    {
        Contexts.Add(context);
        return Task.FromResult(ReadResult);
    }

    public Task<AgentResult<McpPromptPayload>> GetPromptAsync(
        McpRequestContext context,
        string promptName,
        Guid tabId,
        string? hint,
        CancellationToken ct = default)
    {
        Contexts.Add(context);
        LastPromptName = promptName;
        LastPromptTabId = tabId;
        LastPromptHint = hint;
        return Task.FromResult(PromptResult);
    }

    public static McpDiscoverResult CreateDiscoverResult() => new(
        [
            new McpPortInfo("COM5", "USB Serial Device", "303A", "1001", "SER123", "fp-com5", DefaultTabId),
        ],
        [
            new McpTabInfo
            {
                TabId = DefaultTabId,
                Kind = "serial",
                Title = "COM5",
                State = "connected",
                PortName = "COM5",
                Config = new SerialConfig(),
                Framing = new McpFramingInfo("auto", 20, "\\n"),
                Pins = new McpPinsInfo(true, false, true, false, false, false),
                McpAuthorized = true,
                LatestSeq = 17,
                Traffic = new McpTrafficInfo(100, 50, 3, 2, 1.5, 0.5),
                ActiveModes = ["mcp_operation"],
            },
        ],
        ["crc16_modbus"],
        "primary");

    public static AgentResult<McpReadResult> CreateReadResult() =>
        AgentResult<McpReadResult>.Ok(
            new McpReadResult
            {
                Frames =
                [
                    new McpReadFrame
                    {
                        Seq = 18,
                        Ts = DateTimeOffset.UnixEpoch.AddSeconds(1),
                        Dir = "rx",
                        Text = "OK",
                    },
                ],
                NextSeq = 18,
                ScannedThroughSeq = 18,
                Framing = new McpFramingInfo("auto", 20, "\\n"),
            });

    public static AgentResult<McpSendResult> CreateSendResult() =>
        AgentResult<McpSendResult>.Ok(
            new McpSendResult(
                TxSequenceId: 19,
                BytesSent: 2,
                WireMsEstimate: 0.17,
                Matched: true,
                TimedOut: false,
                MatchedPreview: "OK",
                Framing: new McpFramingInfo("auto", 20, "\\n")));

    public static AgentResult<McpRunSequenceResult> CreateRunSequenceResult() =>
        AgentResult<McpRunSequenceResult>.Ok(
            new McpRunSequenceResult(
                [new McpSequenceStepOutcome("step-1", "matched", 20, 2, 1, 12, "OK")],
                Completed: true,
                Cancelled: false,
                Disconnected: false));

    private static string McpCatalog_DiagnoseBootLog() => "diagnose_boot_log";
}
