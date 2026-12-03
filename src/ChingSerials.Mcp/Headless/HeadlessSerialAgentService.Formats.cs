using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;

namespace ChingSerials.Mcp.Headless;

/// <summary>Shared parsing, formatting, and capture-sandbox helpers for the headless agent.</summary>
internal sealed partial class HeadlessSerialAgentService
{
    private const string CaptureNameFallback = "capture";
    private const int MinCaptureMegabytes = 1;
    private const int MaxCaptureMegabytes = 1_024;
    private const int MaxSequenceTimeoutMs = 55_000;
    private const int MaxSequenceAggregatePayloadBytes = 262_144;
    private const int MaxNotesPerSecond = 5;

    private static readonly HashSet<string> _reservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static long DescribeDuration(HeadlessTab tab) =>
        tab.CaptureStartedUtc is { } started
            ? Math.Max(0, (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds)
            : 0;

    private static string SanitizeCaptureFileName(string? fileName, Guid tabId, RecordingFormat format)
    {
        var extension = format switch
        {
            RecordingFormat.TimestampedTextLog => ".txt",
            RecordingFormat.TimestampedHexLog => ".hex",
            _ => ".bin",
        };

        var defaultName = $"{CaptureNameFallback}-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss-fff}-{tabId.ToString("N")[..4]}{extension}";
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return defaultName;
        }

        var name = Path.GetFileName(fileName.Trim());
        var builder = new System.Text.StringBuilder(name.Length);
        foreach (var character in name)
        {
            var isAllowedAscii = (character is >= 'A' and <= 'Z')
                || (character is >= 'a' and <= 'z')
                || (character is >= '0' and <= '9')
                || character is '.' or '_' or '-';
            builder.Append(isAllowedAscii ? character : '_');
        }

        var sanitized = builder.ToString().Trim('.', ' ');
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return defaultName;
        }

        var stem = Path.GetFileNameWithoutExtension(sanitized);
        if (_reservedWindowsNames.Contains(sanitized) || _reservedWindowsNames.Contains(stem))
        {
            sanitized = "_" + sanitized;
        }

        return sanitized;
    }

    private static SequenceStepExpectation ParseExpectation(McpExpectSpec spec, AutoReplyMatchMode mode) => new(
        spec.Pattern ?? string.Empty,
        mode,
        spec.CaseSensitive,
        spec.MatchEncoding,
        spec.TimeoutMs);

    private static bool TryParseMatchMode(string? mode, out AutoReplyMatchMode parsed)
    {
        switch (mode?.Trim().ToLowerInvariant())
        {
            case null or "" or "contains":
                parsed = AutoReplyMatchMode.Contains;
                return true;
            case "equals":
                parsed = AutoReplyMatchMode.Equals;
                return true;
            case "starts_with" or "startswith":
                parsed = AutoReplyMatchMode.StartsWith;
                return true;
            case "regex":
                parsed = AutoReplyMatchMode.Regex;
                return true;
            case "hex_prefix" or "hexprefix":
                parsed = AutoReplyMatchMode.HexPrefix;
                return true;
            default:
                parsed = default;
                return false;
        }
    }

    private static bool TryParseFailurePolicy(string? policy, out SequenceFailurePolicy parsed)
    {
        switch (policy?.Trim().ToLowerInvariant())
        {
            case null or "" or "stop":
                parsed = SequenceFailurePolicy.Stop;
                return true;
            case "retry_then_stop":
                parsed = SequenceFailurePolicy.RetryThenStop;
                return true;
            case "continue":
                parsed = SequenceFailurePolicy.Continue;
                return true;
            default:
                parsed = default;
                return false;
        }
    }

    private static bool TryParsePayloadFormat(string? format, out PayloadFormat parsed)
    {
        switch (format?.Trim().ToLowerInvariant())
        {
            case null or "" or "text":
                parsed = PayloadFormat.Text;
                return true;
            case "hex":
                parsed = PayloadFormat.Hex;
                return true;
            case "mixed":
                parsed = PayloadFormat.Mixed;
                return true;
            default:
                parsed = PayloadFormat.Text;
                return false;
        }
    }

    private static bool TryParseLineEnding(string? lineEnding, out LineEndingKind parsed)
    {
        switch (lineEnding?.Trim().ToLowerInvariant())
        {
            case null or "" or "none":
                parsed = LineEndingKind.None;
                return true;
            case "lf":
                parsed = LineEndingKind.Lf;
                return true;
            case "cr":
                parsed = LineEndingKind.Cr;
                return true;
            case "crlf":
                parsed = LineEndingKind.CrLf;
                return true;
            default:
                parsed = LineEndingKind.None;
                return false;
        }
    }

    private static bool TryParseRecordingFormat(string? format, out RecordingFormat parsed)
    {
        switch (format?.Trim().ToLowerInvariant())
        {
            case null or "" or "raw":
                parsed = RecordingFormat.RawBinary;
                return true;
            case "text":
                parsed = RecordingFormat.TimestampedTextLog;
                return true;
            case "hex":
                parsed = RecordingFormat.TimestampedHexLog;
                return true;
            default:
                parsed = default;
                return false;
        }
    }

    private static string DescribeStepState(SequenceStepState state) => state switch
    {
        SequenceStepState.Idle => "idle",
        SequenceStepState.Sending => "sending",
        SequenceStepState.WaitingExpect => "waiting_expect",
        SequenceStepState.Delaying => "delaying",
        SequenceStepState.Passed => "passed",
        SequenceStepState.FailedTimeout => "failed_timeout",
        SequenceStepState.FailedQueueOverflow => "failed_queue_overflow",
        SequenceStepState.FailedTransport => "failed_transport",
        SequenceStepState.Skipped => "skipped",
        SequenceStepState.Cancelled => "cancelled",
        _ => "unknown",
    };
}
