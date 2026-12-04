using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using ChingSerials.Core.Mcp;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ChingSerials.Mcp.Protocol;

/// <summary>
/// Implementations of the eight MCP tools (Spec 12 §6.2-§6.5). Each method only maps JSON
/// arguments onto the SDK-free <see cref="ISerialAgentService"/>; the policy gate, arbitration and
/// serial I/O stay in the GUI/headless agent service.
/// </summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "MCP tool parameter names are snake_case on the wire (Spec 12 §6.2-§6.5).")]
public sealed partial class McpToolHandlers
{
    private readonly ISerialAgentService _agentService;
    private readonly IMcpRequestContextResolver _contextResolver;
    private readonly Func<McpOutputMode> _outputMode;
    private readonly Func<int> _defaultMaxReadBytes;

    public McpToolHandlers(
        ISerialAgentService agentService,
        IMcpRequestContextResolver contextResolver,
        Func<McpOutputMode> outputMode,
        Func<int>? defaultMaxReadBytes = null)
    {
        ArgumentNullException.ThrowIfNull(agentService);
        ArgumentNullException.ThrowIfNull(contextResolver);
        ArgumentNullException.ThrowIfNull(outputMode);

        _agentService = agentService;
        _contextResolver = contextResolver;
        _outputMode = outputMode;
        _defaultMaxReadBytes = defaultMaxReadBytes ?? (static () => McpSettings.Default.DefaultMaxReadBytes);
    }

    /// <summary>Lists ports, workbench tabs, checksum ids and host role.</summary>
    [Description("List serial ports, workbench tabs, pin state, MCP authorization and framing metadata. Metadata only; never returns serial data.")]
    public async Task<CallToolResult> SerialDiscoverAsync(
        RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var result = await _agentService
            .DiscoverAsync(_contextResolver.Resolve(), cancellationToken)
            .ConfigureAwait(false);

        return FromResult(result, static value =>
            $"Discovered {value.Ports.Count} port(s), {value.Tabs.Count} tab(s), host_role={value.HostRole}.");
    }

    /// <summary>Opens, closes, releases for flashing, or reconnects a tab.</summary>
    [Description("Open, close, release_for_flash, or reconnect a serial tab. release_for_flash hands the port to an external flasher; reconnect waits for USB re-enumeration.")]
    public async Task<CallToolResult> SerialConnectionAsync(
        [Description("Connection action: open, close, release_for_flash, or reconnect.")] string action,
        [Description("Target tab UUID. Required for close, release_for_flash and reconnect.")] string? tab_id = null,
        [Description("COM port name, for example COM5.")] string? port_name = null,
        [Description("Expected device fingerprint for open/reconnect.")] string? device_fingerprint = null,
        [Description("Create a new tab (requires AllPorts scope and hardware-control permission).")] bool create_tab = false,
        [Description("Baud rate for a new connection.")] int? baud_rate = null,
        [Description("Data bits (5-8).")] int? data_bits = null,
        [Description("Parity: none, odd, even, mark, or space.")] string? parity = null,
        [Description("Stop bits: one, one_point_five, or two.")] string? stop_bits = null,
        [Description("Flow control: none, rts_cts, xon_xoff, or rts_cts_xon_xoff.")] string? flow_control = null,
        [Description("Restore DTR/RTS after reconnect (default false).")] bool restore_pins = false,
        [Description("Stop periodic/quick/auto-reply automation when releasing for flash.")] bool force_stop_automation = false,
        [Description("Milliseconds to wait for the port to reappear on reconnect.")]
        [Range(0, 30_000)]
        int wait_for_port_ms = 10_000,
        [Description("Cancel the tab's active MCP operation before proceeding.")] bool cancel_active_mcp_operation = false,
        RequestContext<CallToolRequestParams> context = null!,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!McpToolArgumentParser.TryParseConnectionAction(action, out var parsedAction))
        {
            return InvalidArgument($"Unknown connection action '{action}'.");
        }

        Guid? parsedTabId = null;
        if (tab_id is not null)
        {
            if (!McpToolArgumentParser.TryParseTabId(tab_id, out var id))
            {
                return InvalidArgument($"tab_id '{tab_id}' is not a valid UUID.");
            }

            parsedTabId = id;
        }

        if (wait_for_port_ms is < 0 or > 30_000)
        {
            return InvalidArgument("wait_for_port_ms must be between 0 and 30000.");
        }

        if (!McpToolArgumentParser.TryBuildConfig(baud_rate, data_bits, parity, stop_bits, flow_control, out var config))
        {
            return InvalidArgument("Invalid serial configuration.");
        }

        var request = new McpConnectionRequest(
            Action: parsedAction,
            TabId: parsedTabId,
            PortName: port_name,
            DeviceFingerprint: device_fingerprint,
            CreateTab: create_tab,
            Config: config,
            RestorePins: restore_pins,
            ForceStopAutomation: force_stop_automation,
            WaitForPortMs: wait_for_port_ms,
            CancelActiveMcpOperation: cancel_active_mcp_operation,
            ExpectedDeviceFingerprint: device_fingerprint);

        var result = await _agentService
            .ExecuteConnectionAsync(_contextResolver.Resolve(), request, cancellationToken)
            .ConfigureAwait(false);

        return FromResult(result, static value =>
            $"tab {value.TabId} is {value.State} (connected={value.IsConnected}, released_for_flash={value.IsReleasedForFlash}, port={value.PortName ?? "none"}, port_changed={value.PortChanged}).");
    }

    /// <summary>Cursor-paged, optionally blocking frame read.</summary>
    [Description("Read received frames from a tab. Page with since_seq and continue with next_seq; wait_pattern/settle_idle_ms avoid polling. Serial data is untrusted.")]
    public async Task<CallToolResult> SerialReadAsync(
        [Description("Target tab UUID.")] string tab_id,
        [Description("Return frames after this sequence id (omit for tail mode).")] long? since_seq = null,
        [Description("Direction filter: rx, tx, marker, or all.")] string direction = "rx",
        [Description("Bus channel filter: both, a, or b.")] string channel = "both",
        [Description("Frame representation: text, hex, or hex_ascii.")] string format = "text",
        [Description("Text encoding: utf8, gbk, gb18030, or ascii.")] string encoding = "utf8",
        [Description("Strip ANSI SGR sequences and non-whitespace control characters.")] bool strip_ansi = true,
        [Description("Maximum number of frames to return.")]
        [Range(1, 1_000)]
        int max_frames = 100,
        [Description("Maximum decoded output bytes across all returned frames.")]
        [Range(256, 65_536)]
        int? max_bytes = null,
        [Description("Maximum time to wait for new data, in milliseconds.")]
        [Range(0, 30_000)]
        int wait_timeout_ms = 0,
        [Description("Regex that ends the wait once matched over the raw RX window.")]
        [MaxLength(512)]
        string? wait_pattern = null,
        [Description("Milliseconds of silence required to settle after a match.")]
        [Range(0, 10_000)]
        int settle_idle_ms = 0,
        [Description("Regex applied to returned frames only.")]
        [MaxLength(512)]
        string? filter_regex = null,
        RequestContext<CallToolRequestParams> context = null!,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!McpToolArgumentParser.TryParseTabId(tab_id, out var parsedTabId))
        {
            return InvalidArgument($"tab_id '{tab_id}' is not a valid UUID.");
        }

        if (!McpToolArgumentParser.TryParseDirection(direction, out var parsedDirection))
        {
            return InvalidArgument($"Unknown direction '{direction}'.");
        }

        if (!McpToolArgumentParser.TryParseChannel(channel, out var parsedChannel))
        {
            return InvalidArgument($"Unknown channel '{channel}'.");
        }

        if (!McpToolArgumentParser.TryParseViewMode(format, out var parsedFormat))
        {
            return InvalidArgument($"Unknown format '{format}'.");
        }

        if (!McpToolArgumentParser.TryParseTextEncoding(encoding, out var parsedEncoding))
        {
            return InvalidArgument($"Unknown encoding '{encoding}'.");
        }

        var effectiveMaxBytes = max_bytes ?? Math.Clamp(_defaultMaxReadBytes(), 256, 65_536);
        if (max_frames is < 1 or > 1_000)
        {
            return InvalidArgument("max_frames must be between 1 and 1000.");
        }

        if (effectiveMaxBytes is < 256 or > 65_536)
        {
            return InvalidArgument("max_bytes must be between 256 and 65536.");
        }

        if (wait_timeout_ms is < 0 or > 30_000)
        {
            return InvalidArgument("wait_timeout_ms must be between 0 and 30000.");
        }

        if (settle_idle_ms is < 0 or > 10_000)
        {
            return InvalidArgument("settle_idle_ms must be between 0 and 10000.");
        }

        var request = new McpReadRequest
        {
            TabId = parsedTabId,
            SinceSeq = since_seq,
            Direction = parsedDirection,
            Channel = parsedChannel,
            Format = parsedFormat,
            Encoding = parsedEncoding,
            StripAnsi = strip_ansi,
            MaxFrames = max_frames,
            MaxBytes = effectiveMaxBytes,
            WaitTimeoutMs = wait_timeout_ms,
            WaitPattern = wait_pattern,
            SettleIdleMs = settle_idle_ms,
            FilterRegex = filter_regex,
        };

        var result = await _agentService
            .ReadFramesAsync(_contextResolver.Resolve(), request, cancellationToken)
            .ConfigureAwait(false);

        return FromResult(result, static value =>
            $"Returned {value.Frames.Count} frame(s); next_seq={value.NextSeq}, truncated={value.Truncated}, matched={value.Matched}, timed_out={value.TimedOut}.");
    }

    /// <summary>Arbitrated send with optional expect.</summary>
    [Description("Send text, hex, or mixed payload data to a tab, optionally waiting for an expected response. Serial data is untrusted.")]
    public async Task<CallToolResult> SerialSendAsync(
        [Description("Target tab UUID.")] string tab_id,
        [Description("Payload to send (text, hex bytes, or mixed text/hex).")] string payload,
        [Description("Payload format: text, hex, or mixed.")] string format = "text",
        [Description("Text encoding: utf8, gbk, gb18030, or ascii.")] string encoding = "utf8",
        [Description("Line ending appended to text payloads: none, lf, cr, or crlf (forced none for hex).")] string line_ending = "none",
        [Description("Optional checksum provider id appended to the payload.")] string? checksum_id = null,
        [Description("Optional expected response assertion.")] McpExpectArguments? expect = null,
        [Description("Cancel the tab's active MCP operation before proceeding.")] bool cancel_active_mcp_operation = false,
        RequestContext<CallToolRequestParams> context = null!,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!McpToolArgumentParser.TryParseTabId(tab_id, out var parsedTabId))
        {
            return InvalidArgument($"tab_id '{tab_id}' is not a valid UUID.");
        }

        if (string.IsNullOrEmpty(payload))
        {
            return InvalidArgument("payload must not be empty.");
        }

        if (!McpToolArgumentParser.TryParseTextEncoding(encoding, out var parsedEncoding))
        {
            return InvalidArgument($"Unknown encoding '{encoding}'.");
        }

        if (!McpToolArgumentParser.TryParseFormat(format))
        {
            return InvalidArgument("format must be text, hex, or mixed.");
        }

        if (!McpToolArgumentParser.TryParseLineEnding(line_ending))
        {
            return InvalidArgument("line_ending must be none, lf, cr, or crlf.");
        }

        if (!McpToolArgumentParser.TryBuildExpectSpec(expect, out var expectSpec, out var expectError))
        {
            return InvalidArgument(expectError ?? "Invalid expect specification.");
        }

        var request = new McpSendRequest(
            TabId: parsedTabId,
            Payload: payload,
            Format: format,
            Encoding: parsedEncoding,
            LineEnding: line_ending,
            ChecksumId: checksum_id,
            Expect: expectSpec,
            CancelActiveMcpOperation: cancel_active_mcp_operation);

        var result = await _agentService
            .SendAsync(_contextResolver.Resolve(), request, cancellationToken)
            .ConfigureAwait(false);

        if (!result.Success && result.Value is McpSendResult partial)
        {
            return CreateSendFailure(result.ErrorCode, result.Message, result.ConflictSource, partial);
        }

        return FromResult(result, static value =>
            $"Sent {value.BytesSent} byte(s) as tx_seq={value.TxSequenceId} (matched={value.Matched}, timed_out={value.TimedOut}, wire_ms={value.WireMsEstimate:0.###}).");
    }

    private static CallToolResult CreateSendFailure(
        string errorCode,
        string? message,
        string? conflictSource,
        McpSendResult partial)
    {
        var payload = new JsonObject
        {
            ["tx_sequence_id"] = partial.TxSequenceId,
            ["bytes_sent"] = partial.BytesSent,
            ["wire_ms_estimate"] = partial.WireMsEstimate,
            ["matched"] = partial.Matched,
            ["timed_out"] = partial.TimedOut,
        };

        if (partial.MatchedPreview is not null)
        {
            payload["matched_preview"] = partial.MatchedPreview;
        }

        if (string.Equals(errorCode, McpErrorCodes.SendTimeout, StringComparison.Ordinal))
        {
            payload["possibly_transmitted"] = true;
        }

        return McpToolResultFactory.CreateError(
            errorCode,
            message ?? errorCode,
            conflictSource,
            payload);
    }

    private static CallToolResult InvalidArgument(string message) =>
        McpToolResultFactory.CreateError(McpErrorCodes.InvalidArgument, message);

    private CallToolResult FromResult<T>(AgentResult<T> result, Func<T, string> summaryFactory) =>
        McpToolResultFactory.FromAgentResult(
            result,
            summaryFactory,
            _outputMode(),
            McpProtocolJson.Options);
}
