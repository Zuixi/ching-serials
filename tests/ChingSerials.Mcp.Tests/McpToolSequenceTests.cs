using System.Text.Json.Nodes;
using ChingSerials.Core;
using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Tests.Support;
using Xunit;

namespace ChingSerials.Mcp.Tests;

public sealed class McpToolSequenceTests
{
    private static readonly string _tabId = FakeSerialAgentService.DefaultTabId.ToString();

    [Fact]
    public async Task SerialRunSequence_InlineSteps_ReportsProgressNotifications()
    {
        var agent = new FakeSerialAgentService();
        await using var harness = await McpServerHarness.StartAsync(agent);
        var notifications = new List<JsonObject>();

        var response = await harness.CallToolAsync(
            "serial_run_sequence",
            new JsonObject
            {
                ["tab_id"] = _tabId,
                ["loop_count"] = 2,
                ["loop_interval_ms"] = 25,
                ["total_timeout_ms"] = 5_000,
                ["steps"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["name"] = "ping",
                        ["payload"] = "AT",
                        ["encoding"] = "ascii",
                        ["line_ending"] = "lf",
                        ["delay_after_ms"] = 30,
                        ["on_failure"] = "retry_then_stop",
                        ["max_retries"] = 2,
                        ["retry_delay_ms"] = 150,
                        ["expect"] = new JsonObject
                        {
                            ["match_mode"] = "contains",
                            ["pattern"] = "OK",
                            ["timeout_ms"] = 700,
                        },
                    },
                },
            },
            progressToken: "tok-1",
            notifications: notifications);

        var structured = Structured(response);
        Assert.False(IsError(response));
        Assert.True(structured["completed"]!.GetValue<bool>());
        Assert.False(structured["cancelled"]!.GetValue<bool>());
        Assert.False(structured["disconnected"]!.GetValue<bool>());

        var step = structured["steps"]!.AsArray()[0]!.AsObject();
        Assert.Equal("step-1", step["step_id"]!.GetValue<string>());
        Assert.Equal("matched", step["state"]!.GetValue<string>());
        Assert.Equal(20, step["tx_sequence_id"]!.GetValue<long>());
        Assert.Equal(2, step["bytes_sent"]!.GetValue<int>());
        Assert.Equal(1, step["attempts_used"]!.GetValue<int>());
        Assert.Equal(12, step["elapsed_ms"]!.GetValue<long>());
        Assert.Equal("OK", step["matched_preview"]!.GetValue<string>());

        var request = Assert.IsType<McpRunSequenceRequest>(agent.LastSequenceRequest);
        Assert.Equal(FakeSerialAgentService.DefaultTabId, request.TabId);
        Assert.Null(request.SequenceName);
        Assert.Equal(2, request.LoopCount);
        Assert.Equal(25, request.LoopIntervalMs);
        Assert.Equal(5_000, request.TotalTimeoutMs);

        var inline = Assert.Single(request.Steps!);
        Assert.Equal("ping", inline.Name);
        Assert.Equal("AT", inline.Payload);
        Assert.Equal(TextEncodingKind.Ascii, inline.Encoding);
        Assert.Equal("lf", inline.LineEnding);
        Assert.Equal(30, inline.DelayAfterMs);
        Assert.Equal("retry_then_stop", inline.OnFailure);
        Assert.Equal(2, inline.MaxRetries);
        Assert.Equal(150, inline.RetryDelayMs);
        Assert.NotNull(inline.Expect);
        Assert.Equal("contains", inline.Expect!.MatchMode);
        Assert.Equal("OK", inline.Expect.Pattern);
        Assert.Equal(700, inline.Expect.TimeoutMs);

        var notification = await FirstNotificationAsync(harness, notifications);
        Assert.Equal("notifications/progress", notification["method"]!.GetValue<string>());
        var parameters = notification["params"]!.AsObject();
        Assert.Equal("tok-1", parameters["progressToken"]!.GetValue<string>());
        Assert.Equal(1, parameters["progress"]!.GetValue<int>());
        Assert.Equal(1, parameters["total"]!.GetValue<int>());
        Assert.Contains("ping", parameters["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SerialRunSequence_SavedSequence_MapsLoopOptions()
    {
        var agent = new FakeSerialAgentService();
        await using var harness = await McpServerHarness.StartAsync(agent);

        var response = await harness.CallToolAsync(
            "serial_run_sequence",
            new JsonObject
            {
                ["tab_id"] = _tabId,
                ["sequence_name"] = "boot",
                ["loop_count"] = 3,
                ["total_timeout_ms"] = 1_000,
                ["cancel_active_mcp_operation"] = true,
            });

        Assert.False(IsError(response));
        var request = Assert.IsType<McpRunSequenceRequest>(agent.LastSequenceRequest);
        Assert.Equal("boot", request.SequenceName);
        Assert.Null(request.Steps);
        Assert.Equal(3, request.LoopCount);
        Assert.Equal(1_000, request.TotalTimeoutMs);
        Assert.True(request.CancelActiveMcpOperation);
    }

    [Fact]
    public async Task SerialRunSequence_InfiniteLoopIsRejected()
    {
        await using var harness = await McpServerHarness.StartAsync();

        var response = await harness.CallToolAsync(
            "serial_run_sequence",
            new JsonObject
            {
                ["tab_id"] = _tabId,
                ["sequence_name"] = "boot",
                ["loop_count"] = 0,
            });

        Assert.True(IsError(response));
        Assert.Equal(
            McpErrorCodes.InfiniteLoopNotAllowed,
            Structured(response)["error_code"]!.GetValue<string>());
    }

    [Fact]
    public async Task SerialRunSequence_RequiresExactlyOneSource()
    {
        await using var harness = await McpServerHarness.StartAsync();

        var both = await harness.CallToolAsync(
            "serial_run_sequence",
            new JsonObject
            {
                ["tab_id"] = _tabId,
                ["sequence_name"] = "boot",
                ["steps"] = new JsonArray { new JsonObject { ["payload"] = "AT" } },
            });
        var neither = await harness.CallToolAsync(
            "serial_run_sequence",
            new JsonObject { ["tab_id"] = _tabId });

        Assert.True(IsError(both));
        Assert.Equal(McpErrorCodes.InvalidArgument, Structured(both)["error_code"]!.GetValue<string>());
        Assert.True(IsError(neither));
        Assert.Equal(McpErrorCodes.InvalidArgument, Structured(neither)["error_code"]!.GetValue<string>());
    }

    [Fact]
    public async Task SerialRunSequence_RejectsAnEmptyStepPayload()
    {
        await using var harness = await McpServerHarness.StartAsync();

        var response = await harness.CallToolAsync(
            "serial_run_sequence",
            new JsonObject
            {
                ["tab_id"] = _tabId,
                ["steps"] = new JsonArray { new JsonObject { ["payload"] = "" } },
            });

        Assert.True(IsError(response));
        Assert.Equal(McpErrorCodes.InvalidArgument, Structured(response)["error_code"]!.GetValue<string>());
    }

    [Fact]
    public async Task SerialRunSequence_DomainFailureIsAnErrorResult()
    {
        var agent = new FakeSerialAgentService
        {
            RunSequenceResult = AgentResult<McpRunSequenceResult>.Fail(
                McpErrorCodes.SequenceNotFound,
                "No sequence named 'missing'."),
        };

        await using var harness = await McpServerHarness.StartAsync(agent);

        var response = await harness.CallToolAsync(
            "serial_run_sequence",
            new JsonObject { ["tab_id"] = _tabId, ["sequence_name"] = "missing" });

        Assert.True(IsError(response));
        Assert.Equal(
            McpErrorCodes.SequenceNotFound,
            Structured(response)["error_code"]!.GetValue<string>());
    }

    [Fact]
    public async Task SerialWaveformSummary_MapsOptionsAndReturnsChannels()
    {
        var agent = new FakeSerialAgentService();
        await using var harness = await McpServerHarness.StartAsync(agent);

        var response = await harness.CallToolAsync(
            "serial_waveform_summary",
            new JsonObject
            {
                ["tab_id"] = _tabId,
                ["window_samples"] = 128,
                ["max_points"] = 25,
                ["channels"] = new JsonArray("temperature"),
            });

        var structured = Structured(response);
        Assert.False(IsError(response));
        var channel = structured["channels"]!.AsArray()[0]!.AsObject();
        Assert.Equal("temperature", channel["name"]!.GetValue<string>());
        Assert.Equal(10, channel["sample_count"]!.GetValue<int>());
        Assert.Equal(20.5, channel["min"]!.GetValue<double>());
        Assert.Equal(25.5, channel["max"]!.GetValue<double>());
        Assert.Equal(23.0, channel["mean"]!.GetValue<double>());
        Assert.Equal(24.5, channel["last"]!.GetValue<double>());

        Assert.True(agent.Contexts.Count > 0);
    }

    [Fact]
    public async Task SerialWaveformSummary_MalformedTabIdIsRejected()
    {
        await using var harness = await McpServerHarness.StartAsync();

        var response = await harness.CallToolAsync(
            "serial_waveform_summary",
            new JsonObject { ["tab_id"] = "nope" });

        Assert.True(IsError(response));
        Assert.Equal(McpErrorCodes.InvalidArgument, Structured(response)["error_code"]!.GetValue<string>());
    }

    [Fact]
    public async Task SerialWaveformSummary_NoParserIsAnErrorResult()
    {
        var agent = new FakeSerialAgentService
        {
            WaveformResult = AgentResult<McpWaveformSummaryResult>.Fail(
                McpErrorCodes.NoWaveformParser,
                "No waveform parser is active."),
        };

        await using var harness = await McpServerHarness.StartAsync(agent);

        var response = await harness.CallToolAsync(
            "serial_waveform_summary",
            new JsonObject { ["tab_id"] = _tabId });

        Assert.True(IsError(response));
        Assert.Equal(
            McpErrorCodes.NoWaveformParser,
            Structured(response)["error_code"]!.GetValue<string>());
    }

    [Fact]
    public async Task SerialControlPins_MapsSetAndReturnsPinState()
    {
        var agent = new FakeSerialAgentService();
        await using var harness = await McpServerHarness.StartAsync(agent);

        var response = await harness.CallToolAsync(
            "serial_control_pins",
            new JsonObject
            {
                ["tab_id"] = _tabId,
                ["action"] = "set",
                ["dtr"] = true,
                ["rts"] = false,
            });

        var structured = Structured(response);
        Assert.False(IsError(response));
        Assert.Equal(_tabId, structured["tab_id"]!.GetValue<string>());
        Assert.True(structured["completed"]!.GetValue<bool>());
        Assert.True(structured["pins"]!["dtr"]!.GetValue<bool>());
        Assert.False(structured["pins"]!["rts"]!.GetValue<bool>());
        Assert.True(structured["pins"]!["cts"]!.GetValue<bool>());
    }

    [Fact]
    public async Task SerialControlPins_UnknownActionIsRejected()
    {
        await using var harness = await McpServerHarness.StartAsync();

        var response = await harness.CallToolAsync(
            "serial_control_pins",
            new JsonObject { ["tab_id"] = _tabId, ["action"] = "wiggle" });

        Assert.True(IsError(response));
        Assert.Equal(McpErrorCodes.InvalidArgument, Structured(response)["error_code"]!.GetValue<string>());
    }

    [Fact]
    public async Task SerialControlPins_PolicyFailureIsAnErrorResult()
    {
        var agent = new FakeSerialAgentService
        {
            PinResult = AgentResult<PinControlResult>.Fail(
                McpErrorCodes.HwControlDisabled,
                "Hardware control is disabled."),
        };

        await using var harness = await McpServerHarness.StartAsync(agent);

        var response = await harness.CallToolAsync(
            "serial_control_pins",
            new JsonObject { ["tab_id"] = _tabId, ["action"] = "pulse_reset" });

        Assert.True(IsError(response));
        Assert.Equal(
            McpErrorCodes.HwControlDisabled,
            Structured(response)["error_code"]!.GetValue<string>());
    }

    [Fact]
    public async Task SerialLog_NoteStripsControlCharacters()
    {
        var agent = new FakeSerialAgentService();
        await using var harness = await McpServerHarness.StartAsync(agent);

        var response = await harness.CallToolAsync(
            "serial_log",
            new JsonObject
            {
                ["tab_id"] = _tabId,
                ["action"] = "note",
                ["text"] = "boot\u0000 marker\nready",
            });

        Assert.False(IsError(response));
        var request = Assert.IsType<McpLogRequest>(agent.LastLogRequest);
        Assert.Equal(McpLogAction.Note, request.Action);
        Assert.Equal("boot markerready", request.Text);
    }

    [Fact]
    public async Task SerialLog_CaptureStartMapsCaptureOptions()
    {
        var agent = new FakeSerialAgentService();
        await using var harness = await McpServerHarness.StartAsync(agent);

        var response = await harness.CallToolAsync(
            "serial_log",
            new JsonObject
            {
                ["tab_id"] = _tabId,
                ["action"] = "capture_start",
                ["file_name"] = "boot.log",
                ["format"] = "hex",
                ["max_mb"] = 8,
                ["max_duration_s"] = 120,
            });

        Assert.False(IsError(response));
        var request = Assert.IsType<McpLogRequest>(agent.LastLogRequest);
        Assert.Equal(McpLogAction.CaptureStart, request.Action);
        Assert.Equal("boot.log", request.FileName);
        Assert.Equal("hex", request.Format);
        Assert.Equal(8, request.MaxMb);
        Assert.Equal(120, request.MaxDurationSeconds);
        Assert.Null(request.Text);
    }

    [Fact]
    public async Task SerialLog_EmptyNoteIsRejected()
    {
        await using var harness = await McpServerHarness.StartAsync();

        var response = await harness.CallToolAsync(
            "serial_log",
            new JsonObject
            {
                ["tab_id"] = _tabId,
                ["action"] = "note",
                ["text"] = "\u0001\u0002",
            });

        Assert.True(IsError(response));
        Assert.Equal(McpErrorCodes.InvalidArgument, Structured(response)["error_code"]!.GetValue<string>());
    }

    [Fact]
    public async Task SerialLog_UnknownActionIsRejected()
    {
        await using var harness = await McpServerHarness.StartAsync();

        var response = await harness.CallToolAsync(
            "serial_log",
            new JsonObject { ["tab_id"] = _tabId, ["action"] = "delete_everything" });

        Assert.True(IsError(response));
        Assert.Equal(McpErrorCodes.InvalidArgument, Structured(response)["error_code"]!.GetValue<string>());
    }

    [Fact]
    public async Task SerialLog_CaptureConflictIsAnErrorResult()
    {
        var agent = new FakeSerialAgentService
        {
            LogResult = AgentResult<McpLogResult>.Fail(
                McpErrorCodes.CaptureAlreadyActive,
                "A capture is already running."),
        };

        await using var harness = await McpServerHarness.StartAsync(agent);

        var response = await harness.CallToolAsync(
            "serial_log",
            new JsonObject { ["tab_id"] = _tabId, ["action"] = "capture_start" });

        Assert.True(IsError(response));
        Assert.Equal(
            McpErrorCodes.CaptureAlreadyActive,
            Structured(response)["error_code"]!.GetValue<string>());
    }

    private static async Task<JsonObject> FirstNotificationAsync(
        McpServerHarness harness,
        List<JsonObject> notifications)
    {
        if (notifications.Count > 0)
        {
            return notifications[0];
        }

        var notification = await harness.ReadNotificationAsync();
        Assert.NotNull(notification);
        return notification;
    }

    private static bool IsError(JsonObject response) => response["result"]!["isError"]!.GetValue<bool>();

    private static JsonObject Structured(JsonObject response) =>
        response["result"]!["structuredContent"]!.AsObject();
}
