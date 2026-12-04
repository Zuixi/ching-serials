using System.Text.Json.Nodes;
using ChingSerials.Core;
using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Protocol;
using ChingSerials.Mcp.Tests.Support;
using Xunit;

namespace ChingSerials.Mcp.Tests;

public sealed class McpToolDispatchTests
{
    private static readonly string _tabId = FakeSerialAgentService.DefaultTabId.ToString();

    [Fact]
    public async Task SerialDiscover_ReturnsSnakeCaseMetadata()
    {
        await using var harness = await McpServerHarness.StartAsync();

        var response = await harness.CallToolAsync("serial_discover");
        var structured = Structured(response);

        Assert.False(IsError(response));
        Assert.StartsWith("{", Text(response));
        Assert.Equal("primary", structured["host_role"]!.GetValue<string>());
        var port = structured["ports"]!.AsArray()[0]!.AsObject();
        Assert.Equal("COM5", port["port_name"]!.GetValue<string>());
        Assert.Equal("fp-com5", port["device_fingerprint"]!.GetValue<string>());
        Assert.Equal(_tabId, port["leased_by_tab_id"]!.GetValue<string>());

        var tab = structured["tabs"]!.AsArray()[0]!.AsObject();
        Assert.Equal(_tabId, tab["tab_id"]!.GetValue<string>());
        Assert.True(tab["mcp_authorized"]!.GetValue<bool>());
        Assert.Equal(17, tab["latest_seq"]!.GetValue<long>());
        Assert.Equal("auto", tab["framing"]!["mode"]!.GetValue<string>());
        Assert.Equal("mcp_operation", tab["active_modes"]!.AsArray()[0]!.GetValue<string>());
        Assert.Null(tab["pins_a"]);
    }

    [Fact]
    public async Task SerialDiscover_ConciseTextModeKeepsStructuredContent()
    {
        await using var harness = await McpServerHarness.StartAsync(
            config: new McpServerHostConfig { OutputMode = McpOutputMode.ConciseText });

        var response = await harness.CallToolAsync("serial_discover");
        var text = Text(response);
        var structured = Structured(response);

        Assert.False(text.StartsWith('{'));
        Assert.True(text.Length <= McpToolResultFactory.ConciseTextMaxLength);
        Assert.Equal("primary", structured["host_role"]!.GetValue<string>());
    }

    [Fact]
    public async Task ConciseTextOutput_UsesTheBoundedSummary()
    {
        await using var harness = await McpServerHarness.StartAsync(
            config: new McpServerHostConfig { OutputMode = McpOutputMode.ConciseText });

        var response = await harness.CallToolAsync("serial_discover");
        var text = Text(response);

        Assert.False(IsError(response));
        Assert.False(text.StartsWith('{'));
        Assert.True(text.Length <= McpToolResultFactory.ConciseTextMaxLength);
        Assert.Equal(
            "primary",
            Structured(response)["host_role"]!.GetValue<string>());
    }

    [Fact]
    public async Task SerialDiscover_DomainFailure_IsAnErrorResult()
    {
        var agent = new FakeSerialAgentService
        {
            DiscoverResult = AgentResult<McpDiscoverResult>.Fail(McpErrorCodes.ReadDisabled, "Read access is disabled."),
        };

        await using var harness = await McpServerHarness.StartAsync(agent);

        var response = await harness.CallToolAsync("serial_discover");
        var structured = Structured(response);

        Assert.True(IsError(response));
        Assert.Equal(McpErrorCodes.ReadDisabled, structured["error_code"]!.GetValue<string>());
        Assert.Equal("Read access is disabled.", structured["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task SerialConnection_MapsArgumentsAndReturnsState()
    {
        var agent = new FakeSerialAgentService();
        await using var harness = await McpServerHarness.StartAsync(agent);

        var response = await harness.CallToolAsync(
            "serial_connection",
            new JsonObject
            {
                ["action"] = "open",
                ["tab_id"] = _tabId,
                ["port_name"] = "COM5",
                ["baud_rate"] = 9600,
                ["data_bits"] = 7,
                ["parity"] = "even",
                ["stop_bits"] = "two",
                ["flow_control"] = "rts_cts",
                ["wait_for_port_ms"] = 1234,
            });

        var structured = Structured(response);
        Assert.False(IsError(response));
        Assert.Equal("connected", structured["state"]!.GetValue<string>());
        Assert.True(structured["is_connected"]!.GetValue<bool>());
        Assert.Equal("COM5", structured["port_name"]!.GetValue<string>());

        var request = Assert.IsType<McpConnectionRequest>(agent.LastConnectionRequest);
        Assert.Equal(McpConnectionAction.Open, request.Action);
        Assert.Equal(FakeSerialAgentService.DefaultTabId, request.TabId);
        Assert.Equal(1234, request.WaitForPortMs);
        Assert.NotNull(request.Config);
        Assert.Equal(9600, request.Config!.BaudRate);
        Assert.Equal(7, request.Config.DataBits);
        Assert.Equal(SerialParity.Even, request.Config.Parity);
        Assert.Equal(SerialStopBits.Two, request.Config.StopBits);
        Assert.Equal(SerialFlowControl.RtsCts, request.Config.FlowControl);
    }

    [Theory]
    [InlineData("explode", "11111111-2222-3333-4444-555555555555", null)]
    [InlineData("open", "not-a-guid", null)]
    [InlineData("open", null, "banana")]
    public async Task SerialConnection_MalformedArguments_ReturnInvalidArgument(
        string action,
        string? tabId,
        string? parity)
    {
        await using var harness = await McpServerHarness.StartAsync();

        var arguments = new JsonObject { ["action"] = action };
        if (tabId is not null)
        {
            arguments["tab_id"] = tabId;
        }

        if (parity is not null)
        {
            arguments["parity"] = parity;
        }

        var response = await harness.CallToolAsync("serial_connection", arguments);

        Assert.True(IsError(response));
        Assert.Equal(McpErrorCodes.InvalidArgument, Structured(response)["error_code"]!.GetValue<string>());
    }

    [Fact]
    public async Task SerialConnection_ConflictSourceIsPreserved()
    {
        var agent = new FakeSerialAgentService
        {
            ConnectionResult = AgentResult<ConnectionOperationResult>.Fail(
                McpErrorCodes.TabBusy,
                "A user sequence is running.",
                "user_sequence"),
        };

        await using var harness = await McpServerHarness.StartAsync(agent);

        var response = await harness.CallToolAsync(
            "serial_connection",
            new JsonObject { ["action"] = "close", ["tab_id"] = _tabId });

        var structured = Structured(response);
        Assert.True(IsError(response));
        Assert.Equal(McpErrorCodes.TabBusy, structured["error_code"]!.GetValue<string>());
        Assert.Equal("user_sequence", structured["conflict_source"]!.GetValue<string>());
    }

    [Fact]
    public async Task SerialRead_MapsAllFiltersAndReturnsDeviceUntrustedFrames()
    {
        var agent = new FakeSerialAgentService();
        await using var harness = await McpServerHarness.StartAsync(agent);

        var response = await harness.CallToolAsync(
            "serial_read",
            new JsonObject
            {
                ["tab_id"] = _tabId,
                ["since_seq"] = 10,
                ["direction"] = "all",
                ["channel"] = "b",
                ["format"] = "hex_ascii",
                ["encoding"] = "gbk",
                ["strip_ansi"] = false,
                ["max_frames"] = 5,
                ["max_bytes"] = 2048,
                ["wait_timeout_ms"] = 250,
                ["wait_pattern"] = "OK",
                ["settle_idle_ms"] = 50,
                ["filter_regex"] = "^O",
            });

        var structured = Structured(response);
        Assert.False(IsError(response));
        Assert.Equal("device_untrusted", structured["source"]!.GetValue<string>());
        Assert.Equal(18, structured["next_seq"]!.GetValue<long>());
        Assert.Equal(18, structured["frames"]!.AsArray()[0]!["seq"]!.GetValue<long>());
        Assert.Equal("rx", structured["frames"]!.AsArray()[0]!["dir"]!.GetValue<string>());

        var request = Assert.IsType<McpReadRequest>(agent.LastReadRequest);
        Assert.Equal(10, request.SinceSeq);
        Assert.Equal(McpReadDirection.All, request.Direction);
        Assert.Equal(McpReadChannel.B, request.Channel);
        Assert.Equal(ReceiveViewMode.HexAscii, request.Format);
        Assert.Equal(TextEncodingKind.Gbk, request.Encoding);
        Assert.False(request.StripAnsi);
        Assert.Equal(5, request.MaxFrames);
        Assert.Equal(2048, request.MaxBytes);
        Assert.Equal(250, request.WaitTimeoutMs);
        Assert.Equal("OK", request.WaitPattern);
        Assert.Equal(50, request.SettleIdleMs);
        Assert.Equal("^O", request.FilterRegex);
    }

    [Theory]
    [InlineData("sideways", null, null)]
    [InlineData(null, "q", null)]
    [InlineData(null, null, "ebcdic")]
    public async Task SerialRead_MalformedArguments_ReturnInvalidArgument(
        string? direction,
        string? channel,
        string? encoding)
    {
        await using var harness = await McpServerHarness.StartAsync();

        var arguments = new JsonObject { ["tab_id"] = _tabId };
        if (direction is not null)
        {
            arguments["direction"] = direction;
        }

        if (channel is not null)
        {
            arguments["channel"] = channel;
        }

        if (encoding is not null)
        {
            arguments["encoding"] = encoding;
        }

        var response = await harness.CallToolAsync("serial_read", arguments);

        Assert.True(IsError(response));
        Assert.Equal(McpErrorCodes.InvalidArgument, Structured(response)["error_code"]!.GetValue<string>());
    }

    [Fact]
    public async Task SerialRead_ScanBudgetFailureIsAnErrorResult()
    {
        var agent = new FakeSerialAgentService
        {
            ReadResult = AgentResult<McpReadResult>.Fail(
                McpErrorCodes.ScanBudgetExceeded,
                "The history scan exceeded its budget."),
        };

        await using var harness = await McpServerHarness.StartAsync(agent);

        var response = await harness.CallToolAsync(
            "serial_read",
            new JsonObject { ["tab_id"] = _tabId, ["filter_regex"] = ".*" });

        Assert.True(IsError(response));
        Assert.Equal(McpErrorCodes.ScanBudgetExceeded, Structured(response)["error_code"]!.GetValue<string>());
    }

    [Fact]
    public async Task SerialSend_MapsExpectAndReturnsAccounting()
    {
        var agent = new FakeSerialAgentService();
        await using var harness = await McpServerHarness.StartAsync(agent);

        var response = await harness.CallToolAsync(
            "serial_send",
            new JsonObject
            {
                ["tab_id"] = _tabId,
                ["payload"] = "AT",
                ["format"] = "text",
                ["encoding"] = "ascii",
                ["line_ending"] = "crlf",
                ["checksum_id"] = "crc16_modbus",
                ["expect"] = new JsonObject
                {
                    ["match_mode"] = "regex",
                    ["pattern"] = "OK",
                    ["timeout_ms"] = 1234,
                    ["case_sensitive"] = true,
                    ["match_encoding"] = "gbk",
                },
            });

        var structured = Structured(response);
        Assert.False(IsError(response));
        Assert.Equal(19, structured["tx_sequence_id"]!.GetValue<long>());
        Assert.Equal(2, structured["bytes_sent"]!.GetValue<int>());
        Assert.True(structured["matched"]!.GetValue<bool>());
        Assert.False(structured["timed_out"]!.GetValue<bool>());
        Assert.Equal("OK", structured["matched_preview"]!.GetValue<string>());
        Assert.Equal("auto", structured["framing"]!["mode"]!.GetValue<string>());

        var request = Assert.IsType<McpSendRequest>(agent.LastSendRequest);
        Assert.Equal(TextEncodingKind.Ascii, request.Encoding);
        Assert.Equal("crlf", request.LineEnding);
        Assert.Equal("crc16_modbus", request.ChecksumId);
        Assert.NotNull(request.Expect);
        Assert.Equal("regex", request.Expect!.MatchMode);
        Assert.Equal(1234, request.Expect.TimeoutMs);
        Assert.True(request.Expect.CaseSensitive);
        Assert.Equal(TextEncodingKind.Gbk, request.Expect.MatchEncoding);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("AT", "ebcdic")]
    public async Task SerialSend_MalformedPayloadOrEncoding_ReturnsInvalidArgument(
        string payload,
        string? encoding)
    {
        await using var harness = await McpServerHarness.StartAsync();

        var arguments = new JsonObject
        {
            ["tab_id"] = _tabId,
            ["payload"] = payload,
        };

        if (encoding is not null)
        {
            arguments["encoding"] = encoding;
        }

        var response = await harness.CallToolAsync("serial_send", arguments);

        Assert.True(IsError(response));
        Assert.Equal(McpErrorCodes.InvalidArgument, Structured(response)["error_code"]!.GetValue<string>());
    }

    [Fact]
    public async Task SerialSend_InvalidMatchEncoding_ReturnsInvalidArgument()
    {
        await using var harness = await McpServerHarness.StartAsync();

        var response = await harness.CallToolAsync(
            "serial_send",
            new JsonObject
            {
                ["tab_id"] = _tabId,
                ["payload"] = "AT",
                ["expect"] = new JsonObject
                {
                    ["pattern"] = "OK",
                    ["match_encoding"] = "latin-1",
                },
            });

        Assert.True(IsError(response));
        Assert.Equal(McpErrorCodes.InvalidArgument, Structured(response)["error_code"]!.GetValue<string>());
    }

    [Fact]
    public async Task SerialSend_ExpectTimeoutPreservesPartialSendAccounting()
    {
        var agent = new FakeSerialAgentService
        {
            SendHandler = _ => new AgentResult<McpSendResult>(
                Success: false,
                Value: new McpSendResult(77, 5, 0.43, Matched: false, TimedOut: true, MatchedPreview: null, McpFramingInfo.Default),
                ErrorCode: McpErrorCodes.ExpectTimeout,
                Message: "The expected response did not arrive."),
        };

        await using var harness = await McpServerHarness.StartAsync(agent);

        var response = await harness.CallToolAsync(
            "serial_send",
            new JsonObject
            {
                ["tab_id"] = _tabId,
                ["payload"] = "AT",
                ["expect"] = new JsonObject { ["pattern"] = "OK" },
            });

        var structured = Structured(response);
        Assert.True(IsError(response));
        Assert.Equal(McpErrorCodes.ExpectTimeout, structured["error_code"]!.GetValue<string>());
        Assert.Equal(77, structured["tx_sequence_id"]!.GetValue<long>());
        Assert.Equal(5, structured["bytes_sent"]!.GetValue<int>());
        Assert.False(structured["matched"]!.GetValue<bool>());
        Assert.True(structured["timed_out"]!.GetValue<bool>());
    }

    [Fact]
    public async Task SerialSend_SendTimeoutMarksPossiblyTransmitted()
    {
        var agent = new FakeSerialAgentService
        {
            SendHandler = _ => new AgentResult<McpSendResult>(
                Success: false,
                Value: new McpSendResult(78, 9, 30_000, Matched: false, TimedOut: true, MatchedPreview: null, McpFramingInfo.Default),
                ErrorCode: McpErrorCodes.SendTimeout,
                Message: "The write timed out."),
        };

        await using var harness = await McpServerHarness.StartAsync(agent);

        var response = await harness.CallToolAsync(
            "serial_send",
            new JsonObject { ["tab_id"] = _tabId, ["payload"] = "AT" });

        var structured = Structured(response);
        Assert.True(IsError(response));
        Assert.Equal(McpErrorCodes.SendTimeout, structured["error_code"]!.GetValue<string>());
        Assert.True(structured["possibly_transmitted"]!.GetValue<bool>());
    }

    [Fact]
    public async Task RequestContext_ReflectsTheConfiguredTransport()
    {
        var agent = new FakeSerialAgentService();
        await using var harness = await McpServerHarness.StartAsync(
            agent,
            new McpServerHostConfig
            {
                Transport = McpTransportKind.StreamableHttp,
                ConnectionId = "http-connection",
                RequestContextFactory = static () => new McpRequestContext(
                    McpTransportKind.StreamableHttp,
                    "http-request-7",
                    ClientProcessId: null,
                    IsHttp: true),
            });

        await harness.CallToolAsync("serial_discover");

        var context = Assert.Single(agent.Contexts);
        Assert.Equal(McpTransportKind.StreamableHttp, context.Transport);
        Assert.Equal("http-request-7", context.ConnectionId);
        Assert.True(context.IsHttp);
    }

    private static bool IsError(JsonObject response) => response["result"]!["isError"]!.GetValue<bool>();

    private static JsonObject Structured(JsonObject response) =>
        response["result"]!["structuredContent"]!.AsObject();

    private static string Text(JsonObject response) =>
        response["result"]!["content"]!.AsArray()[0]!["text"]!.GetValue<string>();
}
