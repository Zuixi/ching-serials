using ChingSerials.Core;
using ChingSerials.Core.Mcp;

namespace ChingSerials.Mcp.Protocol;

/// <summary>
/// String/JSON to domain-model conversions shared by the tool wrappers. Every conversion returns
/// <c>false</c> instead of throwing so the wrapper can answer with an <c>INVALID_ARGUMENT</c> tool
/// error (Spec 12 §6.6) rather than an unhandled exception.
/// </summary>
internal static class McpToolArgumentParser
{
    public static bool TryParseTabId(string? raw, out Guid tabId) =>
        Guid.TryParse(raw, out tabId);

    public static bool TryParseConnectionAction(string? raw, out McpConnectionAction action)
    {
        action = default;
        return raw switch
        {
            null => false,
            _ => TryMap(raw, out action),
        };

        static bool TryMap(string value, out McpConnectionAction parsed)
        {
            switch (value.Trim().ToLowerInvariant())
            {
                case "open":
                    parsed = McpConnectionAction.Open;
                    return true;
                case "close":
                    parsed = McpConnectionAction.Close;
                    return true;
                case "release_for_flash":
                    parsed = McpConnectionAction.ReleaseForFlash;
                    return true;
                case "reconnect":
                    parsed = McpConnectionAction.Reconnect;
                    return true;
                default:
                    parsed = default;
                    return false;
            }
        }
    }

    public static bool TryParseLineAction(string? raw, out McpLineAction action)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "set":
                action = McpLineAction.Set;
                return true;
            case "pulse_reset":
                action = McpLineAction.PulseReset;
                return true;
            case "send_break":
                action = McpLineAction.SendBreak;
                return true;
            default:
                action = default;
                return false;
        }
    }

    public static bool TryParseLogAction(string? raw, out McpLogAction action)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "note":
                action = McpLogAction.Note;
                return true;
            case "capture_start":
                action = McpLogAction.CaptureStart;
                return true;
            case "capture_stop":
                action = McpLogAction.CaptureStop;
                return true;
            case "capture_status":
                action = McpLogAction.CaptureStatus;
                return true;
            default:
                action = default;
                return false;
        }
    }

    public static bool TryParseDirection(string? raw, out McpReadDirection direction)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "rx":
                direction = McpReadDirection.Rx;
                return true;
            case "tx":
                direction = McpReadDirection.Tx;
                return true;
            case "marker":
                direction = McpReadDirection.Marker;
                return true;
            case "all":
                direction = McpReadDirection.All;
                return true;
            default:
                direction = default;
                return false;
        }
    }

    public static bool TryParseChannel(string? raw, out McpReadChannel channel)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "both":
                channel = McpReadChannel.Both;
                return true;
            case "a":
                channel = McpReadChannel.A;
                return true;
            case "b":
                channel = McpReadChannel.B;
                return true;
            default:
                channel = default;
                return false;
        }
    }

    public static bool TryParseViewMode(string? raw, out ReceiveViewMode mode)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "text":
                mode = ReceiveViewMode.Text;
                return true;
            case "hex":
                mode = ReceiveViewMode.Hex;
                return true;
            case "hex_ascii":
            case "hex+ascii":
                mode = ReceiveViewMode.HexAscii;
                return true;
            default:
                mode = default;
                return false;
        }
    }

    public static bool TryParseTextEncoding(string? raw, out TextEncodingKind encoding)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "utf8":
            case "utf-8":
                encoding = TextEncodingKind.Utf8;
                return true;
            case "gbk":
                encoding = TextEncodingKind.Gbk;
                return true;
            case "gb18030":
                encoding = TextEncodingKind.Gb18030;
                return true;
            case "ascii":
                encoding = TextEncodingKind.Ascii;
                return true;
            default:
                encoding = default;
                return false;
        }
    }

    public static bool TryParseParity(string? raw, out SerialParity parity)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "none":
                parity = SerialParity.None;
                return true;
            case "odd":
                parity = SerialParity.Odd;
                return true;
            case "even":
                parity = SerialParity.Even;
                return true;
            case "mark":
                parity = SerialParity.Mark;
                return true;
            case "space":
                parity = SerialParity.Space;
                return true;
            default:
                parity = default;
                return false;
        }
    }

    public static bool TryParseStopBits(string? raw, out SerialStopBits stopBits)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "one":
            case "1":
                stopBits = SerialStopBits.One;
                return true;
            case "one_point_five":
            case "oneandhalf":
            case "1.5":
                stopBits = SerialStopBits.OnePointFive;
                return true;
            case "two":
            case "2":
                stopBits = SerialStopBits.Two;
                return true;
            default:
                stopBits = default;
                return false;
        }
    }

    public static bool TryParseFlowControl(string? raw, out SerialFlowControl flowControl)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "none":
                flowControl = SerialFlowControl.None;
                return true;
            case "rts_cts":
            case "rtscts":
                flowControl = SerialFlowControl.RtsCts;
                return true;
            case "xon_xoff":
            case "xonxoff":
                flowControl = SerialFlowControl.XonXoff;
                return true;
            case "rts_cts_xon_xoff":
            case "rtsctsxonxoff":
                flowControl = SerialFlowControl.RtsCtsXonXoff;
                return true;
            default:
                flowControl = default;
                return false;
        }
    }

    public static bool TryBuildConfig(
        int? baudRate,
        int? dataBits,
        string? parity,
        string? stopBits,
        string? flowControl,
        out SerialConfig? config)
    {
        config = null;
        if (baudRate is null && dataBits is null && parity is null && stopBits is null && flowControl is null)
        {
            return true;
        }

        if (baudRate is <= 0 || dataBits is < 5 or > 8)
        {
            return false;
        }

        var defaults = new SerialConfig();

        var parsedParity = SerialParity.None;
        if (parity is not null && !TryParseParity(parity, out parsedParity))
        {
            return false;
        }

        var parsedStopBits = SerialStopBits.One;
        if (stopBits is not null && !TryParseStopBits(stopBits, out parsedStopBits))
        {
            return false;
        }

        var parsedFlowControl = SerialFlowControl.None;
        if (flowControl is not null && !TryParseFlowControl(flowControl, out parsedFlowControl))
        {
            return false;
        }

        config = defaults with
        {
            BaudRate = baudRate ?? defaults.BaudRate,
            DataBits = dataBits ?? defaults.DataBits,
            Parity = parsedParity,
            StopBits = parsedStopBits,
            FlowControl = parsedFlowControl,
        };

        return true;
    }

    public static bool TryBuildExpectSpec(
        McpExpectArguments? expect,
        out McpExpectSpec? spec,
        out string? error)
    {
        spec = null;
        error = null;
        if (expect is null)
        {
            return true;
        }

        if (expect.TimeoutMs is < 50 or > 30_000)
        {
            error = "expect.timeout_ms must be between 50 and 30000.";
            return false;
        }

        if (!TryParseMatchMode(expect.MatchMode))
        {
            error = "match_mode must be contains, equals, starts_with, regex, or hex_prefix.";
            return false;
        }

        if (!TryParseTextEncoding(expect.MatchEncoding, out var encoding))
        {
            error = $"Unknown match_encoding '{expect.MatchEncoding}'.";
            return false;
        }

        spec = new McpExpectSpec(
            MatchMode: expect.MatchMode,
            Pattern: expect.Pattern,
            TimeoutMs: expect.TimeoutMs,
            CaseSensitive: expect.CaseSensitive,
            MatchEncoding: encoding);
        return true;
    }

    public static bool TryBuildInlineSteps(
        IReadOnlyList<McpSequenceStepArguments>? steps,
        out IReadOnlyList<McpInlineSequenceStep>? result,
        out string? error)
    {
        result = null;
        error = null;

        if (steps is null)
        {
            return true;
        }

        if (steps.Count is < 1 or > 32)
        {
            error = "steps must contain between 1 and 32 inline steps.";
            return false;
        }

        var list = new List<McpInlineSequenceStep>(steps.Count);
        foreach (var step in steps)
        {
            if (string.IsNullOrEmpty(step.Payload))
            {
                error = "Every inline step requires a payload.";
                return false;
            }

            if (!TryParseTextEncoding(step.Encoding, out var encoding))
            {
                error = $"Unknown step encoding '{step.Encoding}'.";
                return false;
            }

            if (!TryParseFormat(step.Format))
            {
                error = "step.format must be text, hex, or mixed.";
                return false;
            }

            if (!TryParseLineEnding(step.LineEnding))
            {
                error = "step.line_ending must be none, lf, cr, or crlf.";
                return false;
            }

            if (!TryParseFailurePolicy(step.OnFailure))
            {
                error = "step.on_failure must be stop, retry_then_stop, or continue.";
                return false;
            }

            if (step.DelayAfterMs is < 0 or > 60_000)
            {
                error = "step.delay_after_ms must be between 0 and 60000.";
                return false;
            }

            if (step.MaxRetries is < 0 or > 10)
            {
                error = "step.max_retries must be between 0 and 10.";
                return false;
            }

            if (step.RetryDelayMs is < 0 or > 10_000)
            {
                error = "step.retry_delay_ms must be between 0 and 10000.";
                return false;
            }

            if (!TryBuildExpectSpec(step.Expect, out var expectSpec, out var expectError))
            {
                error = expectError;
                return false;
            }

            list.Add(
                new McpInlineSequenceStep(
                    Payload: step.Payload,
                    Name: step.Name,
                    Format: step.Format,
                    Encoding: encoding,
                    LineEnding: step.LineEnding,
                    ChecksumId: step.ChecksumId,
                    DelayAfterMs: step.DelayAfterMs,
                    Expect: expectSpec,
                    OnFailure: step.OnFailure,
                    MaxRetries: step.MaxRetries,
                    RetryDelayMs: step.RetryDelayMs));
        }

        result = list;
        return true;
    }

    /// <summary>Validates a <c>match_mode</c> value; null/blank means the schema default (<c>contains</c>).</summary>
    internal static bool TryParseMatchMode(string? raw) =>
        IsBlankOrDefault(raw, "contains", "equals", "starts_with", "startswith", "regex", "hex_prefix", "hexprefix");

    /// <summary>Validates a payload <c>format</c>; null/blank means the schema default (<c>text</c>).</summary>
    internal static bool TryParseFormat(string? raw) =>
        IsBlankOrDefault(raw, "text", "hex", "mixed");

    /// <summary>Validates a <c>line_ending</c>; null/blank means the schema default (<c>none</c>).</summary>
    internal static bool TryParseLineEnding(string? raw) =>
        IsBlankOrDefault(raw, "none", "lf", "cr", "crlf");

    /// <summary>Validates an <c>on_failure</c> policy; null/blank means the schema default (<c>stop</c>).</summary>
    internal static bool TryParseFailurePolicy(string? raw) =>
        IsBlankOrDefault(raw, "stop", "retry_then_stop", "continue");

    /// <summary>Validates a capture <c>format</c>; null/blank means the schema default (<c>raw</c>).</summary>
    internal static bool TryParseCaptureFormat(string? raw) =>
        IsBlankOrDefault(raw, "raw", "text", "hex");

    private static bool IsBlankOrDefault(string? raw, params string[] allowed)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        var normalized = raw.Trim().ToLowerInvariant();
        foreach (var candidate in allowed)
        {
            if (string.Equals(normalized, candidate, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
