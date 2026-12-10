namespace ChingSerials.Core.Mcp;

/// <summary>Framing descriptor shared by <c>serial_read</c> and <c>serial_discover</c> (Spec 12 §6.2/§6.4).</summary>
public sealed record McpFramingInfo(string Mode, int IdleMs, string? Delimiter = null)
{
    public static McpFramingInfo Default { get; } = new("auto", 20);

    public static McpFramingInfo FromOptions(FramingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var mode = options.Mode switch
        {
            FramingMode.IdleTimeout => "idle_timeout",
            FramingMode.Delimiter => "delimiter",
            FramingMode.Immediate => "immediate",
            _ => "auto",
        };

        return new McpFramingInfo(mode, options.IdleTimeoutMs, DescribeDelimiter(options.DelimiterByte));
    }

    private static string DescribeDelimiter(byte delimiter) =>
        delimiter switch
        {
            0x0A => "\\n",
            0x0D => "\\r",
            _ => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"0x{delimiter:X2}"),
        };
}

/// <summary>Identity of one MCP call, used for audit and per-connection limits.</summary>
public sealed record McpRequestContext(
    McpTransportKind Transport,
    string ConnectionId,
    int? ClientProcessId = null,
    bool IsHttp = false);

/// <summary>Pin snapshot reported by <c>serial_discover</c>.</summary>
public sealed record McpPinsInfo(bool Dtr, bool Rts, bool Cts, bool Dsr, bool Cd, bool Ri)
{
    public static McpPinsInfo FromPins(PinSignals pins) =>
        new(pins.Dtr, pins.Rts, pins.Cts, pins.Dsr, pins.Cd, pins.Ri);
}

/// <summary>Traffic counters reported by <c>serial_discover</c>.</summary>
public sealed record McpTrafficInfo(
    long RxBytes,
    long TxBytes,
    long RxFrames,
    long TxFrames,
    double RxBytesPerSecond,
    double TxBytesPerSecond)
{
    public static McpTrafficInfo FromSnapshot(TrafficSnapshot snapshot) => new(
        snapshot.RxBytes,
        snapshot.TxBytes,
        snapshot.RxFrames,
        snapshot.TxFrames,
        snapshot.RxBytesPerSecond,
        snapshot.TxBytesPerSecond);
}

/// <summary>One enumerated port in <c>serial_discover</c>.</summary>
public sealed record McpPortInfo(
    string PortName,
    string FriendlyName,
    string? Vid,
    string? Pid,
    string? SerialNumber,
    string? DeviceFingerprint,
    Guid? LeasedByTabId = null);

/// <summary>One workbench tab in <c>serial_discover</c>.</summary>
public sealed record McpTabInfo
{
    public Guid TabId { get; init; }

    /// <summary><c>serial</c> or <c>bus_monitor</c>.</summary>
    public string Kind { get; init; } = "serial";

    public string Title { get; init; } = string.Empty;

    public string State { get; init; } = "disconnected";

    public bool ReleasedForFlash { get; init; }

    public string? PortName { get; init; }

    public SerialConfig? Config { get; init; }

    public McpFramingInfo Framing { get; init; } = McpFramingInfo.Default;

    public McpPinsInfo? Pins { get; init; }

    public McpPinsInfo? PinsA { get; init; }

    public McpPinsInfo? PinsB { get; init; }

    public bool McpAuthorized { get; init; }

    public long LatestSeq { get; init; }

    public McpTrafficInfo? Traffic { get; init; }

    public IReadOnlyList<string> ActiveModes { get; init; } = [];
}

/// <summary>Result of <c>serial_discover</c> (metadata only; never serial data).</summary>
public sealed record McpDiscoverResult(
    IReadOnlyList<McpPortInfo> Ports,
    IReadOnlyList<McpTabInfo> Tabs,
    IReadOnlyList<string> ChecksumIds,
    string HostRole);

public enum McpConnectionAction : byte
{
    Open = 0,
    Close = 1,
    ReleaseForFlash = 2,
    Reconnect = 3,
}

/// <summary>Request model for <c>serial_connection</c> (Spec 12 §3.2/§6.3).</summary>
public sealed record McpConnectionRequest(
    McpConnectionAction Action,
    Guid? TabId = null,
    string? PortName = null,
    string? DeviceFingerprint = null,
    string? ExpectedDeviceFingerprint = null,
    bool CreateTab = false,
    SerialConfig? Config = null,
    bool RestorePins = false,
    bool ForceStopAutomation = false,
    int WaitForPortMs = 10_000,
    bool CancelActiveMcpOperation = false);

public readonly record struct ConnectionOperationResult(
    Guid TabId,
    SessionState State,
    bool IsConnected,
    bool IsReleasedForFlash,
    string? PortName,
    bool PortChanged);

public enum McpLineAction : byte
{
    Set = 0,
    PulseReset = 1,
    SendBreak = 2,
}

/// <summary>Request model for <c>serial_control_pins</c> (Spec 12 §3.2).</summary>
public sealed record McpLineControlRequest(
    Guid TabId,
    McpLineAction Action,
    bool? Dtr = null,
    bool? Rts = null,
    int PulseMs = 100,
    string? ResetProfile = null,
    int BreakMs = 250,
    bool CancelActiveMcpOperation = false);

public readonly record struct PinControlResult(Guid TabId, PinSignals Pins, bool Completed);

/// <summary>Optional expect assertion for <c>serial_send</c> (maps onto the M10 matcher).</summary>
public sealed record McpExpectSpec(
    string MatchMode = "contains",
    string Pattern = "",
    int TimeoutMs = 2_000,
    bool CaseSensitive = false,
    TextEncodingKind MatchEncoding = TextEncodingKind.Utf8);

/// <summary>Request model for <c>serial_send</c> (Spec 12 §6.5).</summary>
public sealed record McpSendRequest(
    Guid TabId,
    string Payload,
    string Format = "text",
    TextEncodingKind Encoding = TextEncodingKind.Utf8,
    string LineEnding = "none",
    string? ChecksumId = null,
    McpExpectSpec? Expect = null,
    bool CancelActiveMcpOperation = false);

/// <summary>Result of <c>serial_send</c>.</summary>
public sealed record McpSendResult(
    long TxSequenceId,
    int BytesSent,
    double WireMsEstimate,
    bool Matched,
    bool TimedOut,
    string? MatchedPreview,
    McpFramingInfo Framing);

/// <summary>One inline step of <c>serial_run_sequence</c> (Spec 12 §6.5).</summary>
public sealed record McpInlineSequenceStep(
    string Payload,
    string? Name = null,
    string Format = "text",
    TextEncodingKind Encoding = TextEncodingKind.Utf8,
    string LineEnding = "crlf",
    string? ChecksumId = null,
    int DelayAfterMs = 100,
    McpExpectSpec? Expect = null,
    string OnFailure = "stop",
    int MaxRetries = 0,
    int RetryDelayMs = 200);

/// <summary>Request model for <c>serial_run_sequence</c>.</summary>
public sealed record McpRunSequenceRequest(
    Guid TabId,
    string? SequenceName = null,
    IReadOnlyList<McpInlineSequenceStep>? Steps = null,
    int LoopCount = 1,
    int LoopIntervalMs = 0,
    int TotalTimeoutMs = 30_000,
    bool CancelActiveMcpOperation = false);

/// <summary>Per-step outcome of <c>serial_run_sequence</c>.</summary>
public sealed record McpSequenceStepOutcome(
    string StepId,
    string State,
    long? TxSequenceId,
    int BytesSent,
    int AttemptsUsed,
    long ElapsedMs,
    string? MatchedPreview);

/// <summary>Result of <c>serial_run_sequence</c>.</summary>
public sealed record McpRunSequenceResult(
    IReadOnlyList<McpSequenceStepOutcome> Steps,
    bool Completed,
    bool Cancelled,
    bool Disconnected);

/// <summary>Progress notification emitted per step during <c>serial_run_sequence</c>.</summary>
public sealed record McpSequenceProgress(
    int StepIndex,
    int TotalSteps,
    string StepId,
    string State,
    int LoopIteration);

/// <summary>Request model for <c>serial_waveform_summary</c> (Spec 12 §6.2).</summary>
public sealed record McpWaveformSummaryRequest(
    Guid TabId,
    int WindowSamples = 500,
    int MaxPoints = 0,
    IReadOnlyList<string>? Channels = null);

/// <summary>One waveform channel summary.</summary>
public sealed record McpWaveformChannelSummary(
    string Name,
    int SampleCount,
    double Min,
    double Max,
    double Mean,
    double Last,
    IReadOnlyList<double>? Points = null);

/// <summary>Result of <c>serial_waveform_summary</c>.</summary>
public sealed record McpWaveformSummaryResult(IReadOnlyList<McpWaveformChannelSummary> Channels);

public enum McpLogAction : byte
{
    Note = 0,
    CaptureStart = 1,
    CaptureStop = 2,
    CaptureStatus = 3,
}

/// <summary>Request model for <c>serial_log</c> (Spec 12 §6.2).</summary>
public sealed record McpLogRequest(
    Guid TabId,
    McpLogAction Action,
    string? Text = null,
    string? FileName = null,
    string Format = "raw",
    int MaxMb = 64,
    int MaxDurationSeconds = 600);

/// <summary>Result of <c>serial_log</c>.</summary>
public sealed record McpLogResult(
    Guid TabId,
    string Action,
    long? MarkerSequenceId = null,
    bool CaptureActive = false,
    string? FilePath = null,
    long? CaptureBytes = null,
    long? CaptureDurationMs = null);

/// <summary>One prompt message returned by <see cref="ISerialAgentService.GetPromptAsync"/>.</summary>
public sealed record McpPromptMessage(string Role, string Text);

/// <summary>Gate-enforced prompt payload.</summary>
public sealed record McpPromptPayload(
    string Name,
    string Description,
    IReadOnlyList<McpPromptMessage> Messages);

/// <summary>
/// SDK-free facade consumed by <c>ChingSerials.Mcp.Protocol</c>, the GUI host, and the headless host.
/// Every method is expected to enforce the MCP policy gate before touching a session.
/// </summary>
public interface ISerialAgentService
{
    Task<AgentResult<McpDiscoverResult>> DiscoverAsync(
        McpRequestContext context,
        CancellationToken ct = default);

    Task<AgentResult<ConnectionOperationResult>> ExecuteConnectionAsync(
        McpRequestContext context,
        McpConnectionRequest request,
        CancellationToken ct = default);

    Task<AgentResult<McpReadResult>> ReadFramesAsync(
        McpRequestContext context,
        McpReadRequest request,
        CancellationToken ct = default);

    Task<AgentResult<McpSendResult>> SendAsync(
        McpRequestContext context,
        McpSendRequest request,
        CancellationToken ct = default);

    Task<AgentResult<McpRunSequenceResult>> RunSequenceAsync(
        McpRequestContext context,
        McpRunSequenceRequest request,
        IProgress<McpSequenceProgress>? progress = null,
        CancellationToken ct = default);

    Task<AgentResult<McpWaveformSummaryResult>> GetWaveformSummaryAsync(
        McpRequestContext context,
        McpWaveformSummaryRequest request,
        CancellationToken ct = default);

    Task<AgentResult<PinControlResult>> ControlPinsAsync(
        McpRequestContext context,
        McpLineControlRequest request,
        CancellationToken ct = default);

    Task<AgentResult<McpLogResult>> ExecuteLogAsync(
        McpRequestContext context,
        McpLogRequest request,
        CancellationToken ct = default);

    Task<AgentResult<IReadOnlyList<McpPortInfo>>> ReadPortsResourceAsync(
        McpRequestContext context,
        CancellationToken ct = default);

    Task<AgentResult<McpDiscoverResult>> ReadSessionsResourceAsync(
        McpRequestContext context,
        CancellationToken ct = default);

    Task<AgentResult<McpReadResult>> ReadRecentResourceAsync(
        McpRequestContext context,
        Guid tabId,
        CancellationToken ct = default);

    Task<AgentResult<McpPromptPayload>> GetPromptAsync(
        McpRequestContext context,
        string promptName,
        Guid tabId,
        string? hint,
        CancellationToken ct = default);
}

/// <summary>Atomic point-in-time snapshot of <see cref="IMcpHttpHost"/> state.</summary>
public readonly record struct McpHttpHostSnapshot(
    bool IsRunning,
    int? BoundPort,
    McpHttpBindMode? BoundBindMode,
    string? LastError);

/// <summary>
/// Lang-free seam for the opt-in Streamable HTTP host (ADR-0011 §2.7, ADR-0018). It must live in Core so
/// always-loaded types never reference a concrete ASP.NET Core host.
/// </summary>
public interface IMcpHttpHost : IAsyncDisposable
{
    bool IsRunning { get; }

    int? BoundPort { get; }

    McpHttpBindMode? BoundBindMode { get; }

    string? LastError { get; }

    McpHttpHostSnapshot GetSnapshot() => new(IsRunning, BoundPort, BoundBindMode, LastError);

    Task StartAsync(
        int port,
        string bearerToken,
        McpHttpBindMode bindMode = McpHttpBindMode.Loopback,
        CancellationToken ct = default);

    Task StopAsync(CancellationToken ct = default);
}
