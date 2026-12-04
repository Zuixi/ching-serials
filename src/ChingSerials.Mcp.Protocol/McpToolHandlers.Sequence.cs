using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using ChingSerials.Core.Mcp;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ChingSerials.Mcp.Protocol;

public sealed partial class McpToolHandlers
{
    /// <summary>Runs a saved or inline send/expect sequence.</summary>
    [Description("Run a saved (sequence_name) or inline (steps) send + expect sequence with retries, loops and per-step progress notifications.")]
    public async Task<CallToolResult> SerialRunSequenceAsync(
        [Description("Target tab UUID.")] string tab_id,
        [Description("Name of a saved sequence (mutually exclusive with steps).")] string? sequence_name = null,
        [Description("Inline sequence steps (1..32, mutually exclusive with sequence_name).")] IReadOnlyList<McpSequenceStepArguments>? steps = null,
        [Description("Number of times to run the sequence (0 is rejected).")]
        [Range(0, 100)]
        int loop_count = 1,
        [Description("Delay between loop iterations, in milliseconds.")]
        [Range(0, 60_000)]
        int loop_interval_ms = 0,
        [Description("Total wall-clock budget for the run, in milliseconds.")]
        [Range(500, 55_000)]
        int total_timeout_ms = 30_000,
        [Description("Cancel the tab's active MCP operation before proceeding.")] bool cancel_active_mcp_operation = false,
        RequestContext<CallToolRequestParams> context = null!,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!McpToolArgumentParser.TryParseTabId(tab_id, out var parsedTabId))
        {
            return InvalidArgument($"tab_id '{tab_id}' is not a valid UUID.");
        }

        if (loop_count == 0)
        {
            return McpToolResultFactory.CreateError(
                McpErrorCodes.InfiniteLoopNotAllowed,
                "loop_count=0 (infinite) is not allowed; use 1..100.");
        }

        if (loop_count is < 0 or > 100)
        {
            return InvalidArgument("loop_count must be between 1 and 100.");
        }

        if (loop_interval_ms is < 0 or > 60_000)
        {
            return InvalidArgument("loop_interval_ms must be between 0 and 60000.");
        }

        if (total_timeout_ms is < 500 or > 55_000)
        {
            return InvalidArgument("total_timeout_ms must be between 500 and 55000.");
        }

        var hasName = !string.IsNullOrWhiteSpace(sequence_name);
        var hasSteps = steps is { Count: > 0 };
        if (hasName == hasSteps)
        {
            return InvalidArgument("Provide exactly one of sequence_name or steps.");
        }

        if (!McpToolArgumentParser.TryBuildInlineSteps(steps, out var inlineSteps, out var stepError))
        {
            return InvalidArgument(stepError ?? "Invalid inline steps.");
        }

        var request = new McpRunSequenceRequest(
            TabId: parsedTabId,
            SequenceName: sequence_name,
            Steps: inlineSteps,
            LoopCount: loop_count,
            LoopIntervalMs: loop_interval_ms,
            TotalTimeoutMs: total_timeout_ms,
            CancelActiveMcpOperation: cancel_active_mcp_operation);

        var progress = CreateProgressReporter(context);
        var result = await _agentService
            .RunSequenceAsync(_contextResolver.Resolve(), request, progress, cancellationToken)
            .ConfigureAwait(false);

        return FromResult(result, static value =>
            $"Sequence completed={value.Completed}, cancelled={value.Cancelled}, disconnected={value.Disconnected}; {value.Steps.Count} step result(s).");
    }

    /// <summary>Returns compact waveform statistics for a tab.</summary>
    [Description("Summarize the active waveform channels of a tab: min, max, mean and last sample per channel.")]
    public async Task<CallToolResult> SerialWaveformSummaryAsync(
        [Description("Target tab UUID.")] string tab_id,
        [Description("Number of recent samples to analyze.")]
        [Range(1, 5_000)]
        int window_samples = 500,
        [Description("Maximum number of points per channel (0 = summary only).")]
        [Range(0, 100)]
        int max_points = 0,
        [Description("Optional channel names to include.")] IReadOnlyList<string>? channels = null,
        RequestContext<CallToolRequestParams> context = null!,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!McpToolArgumentParser.TryParseTabId(tab_id, out var parsedTabId))
        {
            return InvalidArgument($"tab_id '{tab_id}' is not a valid UUID.");
        }

        if (window_samples is < 1 or > 5_000)
        {
            return InvalidArgument("window_samples must be between 1 and 5000.");
        }

        if (max_points is < 0 or > 100)
        {
            return InvalidArgument("max_points must be between 0 and 100.");
        }

        var request = new McpWaveformSummaryRequest(
            TabId: parsedTabId,
            WindowSamples: window_samples,
            MaxPoints: max_points,
            Channels: channels);

        var result = await _agentService
            .GetWaveformSummaryAsync(_contextResolver.Resolve(), request, cancellationToken)
            .ConfigureAwait(false);

        return FromResult(result, static value =>
            $"Returned {value.Channels.Count} waveform channel(s).");
    }

    /// <summary>Mutation-only DTR/RTS/reset/break control.</summary>
    [Description("Mutate DTR/RTS, pulse a reset profile, or send a break. Pin state is read through serial_discover.")]
    public async Task<CallToolResult> SerialControlPinsAsync(
        [Description("Target tab UUID.")] string tab_id,
        [Description("Action: set, pulse_reset, or send_break.")] string action,
        [Description("DTR level (set action).")] bool? dtr = null,
        [Description("RTS level (set action).")] bool? rts = null,
        [Description("Reset pulse duration in milliseconds.")]
        [Range(10, 2_000)]
        int pulse_ms = 100,
        [Description("Reset profile: rts_low, dtr_low, or esp32_reset.")] string? reset_profile = null,
        [Description("Break duration in milliseconds.")]
        [Range(10, 2_000)]
        int break_ms = 250,
        [Description("Cancel the tab's active MCP operation before proceeding.")] bool cancel_active_mcp_operation = false,
        RequestContext<CallToolRequestParams> context = null!,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!McpToolArgumentParser.TryParseTabId(tab_id, out var parsedTabId))
        {
            return InvalidArgument($"tab_id '{tab_id}' is not a valid UUID.");
        }

        if (!McpToolArgumentParser.TryParseLineAction(action, out var parsedAction))
        {
            return InvalidArgument($"Unknown pin action '{action}'.");
        }

        if (pulse_ms is < 10 or > 2_000)
        {
            return InvalidArgument("pulse_ms must be between 10 and 2000.");
        }

        if (break_ms is < 10 or > 2_000)
        {
            return InvalidArgument("break_ms must be between 10 and 2000.");
        }

        var request = new McpLineControlRequest(
            TabId: parsedTabId,
            Action: parsedAction,
            Dtr: dtr,
            Rts: rts,
            PulseMs: pulse_ms,
            ResetProfile: reset_profile,
            BreakMs: break_ms,
            CancelActiveMcpOperation: cancel_active_mcp_operation);

        var result = await _agentService
            .ControlPinsAsync(_contextResolver.Resolve(), request, cancellationToken)
            .ConfigureAwait(false);

        return FromResult(result, static value =>
            $"tab {value.TabId}: pins dtr={value.Pins.Dtr}, rts={value.Pins.Rts}, completed={value.Completed}.");
    }

    /// <summary>Agent notes and sandboxed capture control.</summary>
    [Description("Write an agent note marker (action=note) or start/stop/query a sandboxed capture (capture_start, capture_stop, capture_status).")]
    public async Task<CallToolResult> SerialLogAsync(
        [Description("Target tab UUID.")] string tab_id,
        [Description("Action: note, capture_start, capture_stop, or capture_status.")] string action,
        [Description("Note text (1-200 characters after control characters are stripped).")]
        [MinLength(1)]
        [MaxLength(200)]
        string? text = null,
        [Description("Capture file name (sanitized to [A-Za-z0-9._-]).")]
        [MaxLength(128)]
        string? file_name = null,
        [Description("Capture format: raw, text, or hex.")] string format = "raw",
        [Description("Maximum capture size in megabytes.")]
        [Range(1, 1_024)]
        int max_mb = 64,
        [Description("Maximum capture duration in seconds.")]
        [Range(10, 86_400)]
        int max_duration_s = 600,
        RequestContext<CallToolRequestParams> context = null!,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!McpToolArgumentParser.TryParseTabId(tab_id, out var parsedTabId))
        {
            return InvalidArgument($"tab_id '{tab_id}' is not a valid UUID.");
        }

        if (!McpToolArgumentParser.TryParseLogAction(action, out var parsedAction))
        {
            return InvalidArgument($"Unknown log action '{action}'.");
        }

        if (max_mb is < 1 or > 1_024)
        {
            return InvalidArgument("max_mb must be between 1 and 1024.");
        }

        if (max_duration_s is < 10 or > 86_400)
        {
            return InvalidArgument("max_duration_s must be between 10 and 86400.");
        }

        if (file_name is { Length: > 128 })
        {
            return InvalidArgument("file_name must not exceed 128 characters.");
        }

        if (parsedAction == McpLogAction.CaptureStart
            && !McpToolArgumentParser.TryParseCaptureFormat(format))
        {
            return InvalidArgument("format must be raw, text, or hex.");
        }

        string? noteText = null;
        if (parsedAction == McpLogAction.Note)
        {
            noteText = SanitizeNoteText(text);
            if (noteText.Length is < 1 or > 200)
            {
                return InvalidArgument("A note requires text of 1-200 characters (excluding control characters).");
            }
        }

        var request = new McpLogRequest(
            TabId: parsedTabId,
            Action: parsedAction,
            Text: noteText,
            FileName: file_name,
            Format: format,
            MaxMb: max_mb,
            MaxDurationSeconds: max_duration_s);

        var result = await _agentService
            .ExecuteLogAsync(_contextResolver.Resolve(), request, cancellationToken)
            .ConfigureAwait(false);

        return FromResult(result, static value =>
            $"Log action {value.Action} on tab {value.TabId}; capture_active={value.CaptureActive}, file={value.FilePath ?? "none"}.");
    }

    private static string SanitizeNoteText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return new string([.. text.Where(static character => !char.IsControl(character))]);
    }
}
