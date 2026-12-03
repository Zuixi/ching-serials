using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;

namespace ChingSerials.Core.Mcp;

public sealed partial class FrameReadQueryEngine
{
    private AgentResult<McpReadResult> ScanBudgetFailure(long scannedThroughSeq) =>
        AgentResult<McpReadResult>.Fail(
            McpErrorCodes.ScanBudgetExceeded,
            string.Create(
                CultureInfo.InvariantCulture,
                $"The scan budget ({_limits.MaxScannedFrames} frames / {_limits.MaxRegexCpuMilliseconds} ms of regex CPU) was exceeded after scanning through sequence {scannedThroughSeq}."));

    private static AgentResult<McpReadResult> Fail(string errorCode, string message) =>
        AgentResult<McpReadResult>.Fail(errorCode, message);

    private static McpReadResult BuildResult(
        IMcpReadableSession session,
        ReadPlan plan,
        ReadAccumulator acc,
        long nextSeq,
        bool evictedBefore,
        bool cleared)
    {
        var hint = ComputeBaudMismatchHint(plan, acc);
        var frames = new McpReadFrame[acc.Frames.Count];
        for (var i = 0; i < frames.Length; i++)
        {
            frames[i] = acc.Frames[i].Frame;
        }

        return new McpReadResult
        {
            Frames = frames,
            NextSeq = nextSeq,
            ScannedThroughSeq = nextSeq,
            Truncated = acc.Truncated,
            PayloadTruncated = acc.PayloadTruncated,
            EvictedBefore = evictedBefore,
            Cleared = cleared,
            Matched = acc.Matched,
            TimedOut = acc.TimedOut,
            Overflowed = acc.Overflowed,
            DroppedFrames = acc.DroppedFrames,
            ScanBudgetExceeded = acc.ScanBudgetExceeded,
            Framing = McpFramingInfo.FromOptions(session.FramingOptions),
            Diagnostics = new McpReadDiagnostics(acc.RegexTimeouts, hint),
        };
    }

    private static string? ComputeBaudMismatchHint(ReadPlan plan, ReadAccumulator acc)
    {
        if (plan.Format != ReceiveViewMode.Text
            || acc.RxSampleBytes < GarbledDataDetector.MinimumSampleBytes)
        {
            return null;
        }

        return GarbledDataDetector.LooksLikeBaudMismatch(
            acc.RxSampleBytes,
            acc.RxEscapedBytes,
            acc.RxControlBytes)
            ? "Baud rate mismatch suspected: received bytes did not decode cleanly."
            : null;
    }

    private static FormattedFrame? FormatIfSelected(ReadAccumulator acc, ReadPlan plan, in DataFrame frame)
    {
        if (!MatchesDirection(frame.Direction, plan.Direction)
            || !MatchesChannel(frame.ChannelId, plan.Channel))
        {
            return null;
        }

        var formatted = FormatFrame(in frame, plan);
        if (plan.Filter is not null
            && !MatchesRegex(acc, plan.Filter, SelectedOutput(formatted)))
        {
            return null;
        }

        return formatted;
    }

    private static FormattedFrame FormatFrame(in DataFrame frame, ReadPlan plan)
    {
        string? text = null;
        string? hex = null;
        string? hexAscii = null;
        var escapedBytes = 0;
        var controlBytes = 0;

        switch (plan.Format)
        {
            case ReceiveViewMode.Hex:
                hex = HexCodec.FormatHex(frame.Payload.Span);
                break;
            case ReceiveViewMode.HexAscii:
                hexAscii = HexCodec.FormatHexAscii(frame.Payload.Span);
                break;
            case ReceiveViewMode.Text:
            default:
                var decodeEncoding = frame.Direction == FrameDirection.Marker
                    ? TextEncodingKind.Utf8
                    : plan.Encoding;
                var decoded = EncodingRegistry.DecodeWithHexEscape(
                    frame.Payload.Span,
                    decodeEncoding,
                    out escapedBytes);
                if (plan.StripAnsi)
                {
                    decoded = StripControlCharacters(AnsiSgrParser.Strip(decoded));
                }

                controlBytes = GarbledDataDetector.CountUnexpectedControlBytes(frame.Payload.Span);
                text = decoded;
                break;
        }

        var output = text ?? hex ?? hexAscii ?? string.Empty;
        var readFrame = new McpReadFrame
        {
            Seq = frame.SequenceId,
            Ts = frame.Timestamp,
            Dir = DirectionName(frame.Direction),
            Channel = ChannelName(frame.ChannelId),
            Origin = OriginName(in frame),
            Text = text,
            Hex = hex,
            HexAscii = hexAscii,
        };

        return new FormattedFrame(
            readFrame,
            plan.Format,
            frame.Direction,
            Encoding.UTF8.GetByteCount(output),
            frame.Payload.Length,
            escapedBytes,
            controlBytes);
    }

    private static string StripControlCharacters(string value)
    {
        if (value.Length == 0)
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is '\r' or '\n' or '\t' || !char.IsControl(c))
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    private static bool MatchesRegex(ReadAccumulator acc, McpSafeRegex regex, string input)
    {
        using (acc.Meter.Measure())
        {
            var matched = regex.IsMatch(input, out var timedOut);
            if (timedOut)
            {
                acc.RegexTimeouts++;
            }

            return matched;
        }
    }

    private static bool MatchesDirection(FrameDirection direction, McpReadDirection filter) =>
        filter switch
        {
            McpReadDirection.Rx => direction == FrameDirection.Rx,
            McpReadDirection.Tx => direction == FrameDirection.Tx,
            McpReadDirection.Marker => direction == FrameDirection.Marker,
            McpReadDirection.All => true,
            _ => false,
        };

    private static bool MatchesChannel(byte channelId, McpReadChannel filter) =>
        filter switch
        {
            McpReadChannel.A => channelId == BusChannelIds.ChannelA,
            McpReadChannel.B => channelId == BusChannelIds.ChannelB,
            McpReadChannel.Both => true,
            _ => false,
        };

    private static string DirectionName(FrameDirection direction) =>
        direction switch
        {
            FrameDirection.Tx => "tx",
            FrameDirection.Marker => "marker",
            _ => "rx",
        };

    private static string? ChannelName(byte channelId) =>
        channelId switch
        {
            BusChannelIds.ChannelA => "a",
            BusChannelIds.ChannelB => "b",
            _ => null,
        };

    private static string? OriginName(in DataFrame frame) =>
        frame.Direction switch
        {
            FrameDirection.Tx => frame.Origin switch
            {
                FrameOrigin.Automation => "automation",
                FrameOrigin.Mcp => "mcp",
                _ => "user",
            },
            FrameDirection.Marker when frame.Origin == FrameOrigin.Mcp => "mcp",
            _ => null,
        };

    private static string SelectedOutput(in FormattedFrame formatted) =>
        formatted.Format switch
        {
            ReceiveViewMode.Hex => formatted.Frame.Hex ?? string.Empty,
            ReceiveViewMode.HexAscii => formatted.Frame.HexAscii ?? string.Empty,
            _ => formatted.Frame.Text ?? string.Empty,
        };

    private static AppendOutcome TryAppend(ReadAccumulator acc, ReadPlan plan, FormattedFrame formatted)
    {
        if (acc.Frames.Count == 0 && formatted.ByteCount > plan.MaxBytes)
        {
            // ADR-0011 §3.3: never return an empty page with an unchanged cursor.
            var truncated = TruncateFormatted(formatted, plan.MaxBytes);
            AddFrame(acc, truncated);
            acc.PayloadTruncated = true;
            acc.Truncated = true;
            acc.CapReached = true;
            return AppendOutcome.FirstTruncated;
        }

        if (acc.Frames.Count >= plan.MaxFrames
            || acc.TotalBytes + formatted.ByteCount > plan.MaxBytes)
        {
            acc.Truncated = true;
            acc.CapReached = true;
            return AppendOutcome.CapReached;
        }

        AddFrame(acc, formatted);
        return AppendOutcome.Appended;
    }

    private static void AddFrame(ReadAccumulator acc, in FormattedFrame formatted)
    {
        acc.Frames.Add(formatted);
        acc.TotalBytes += formatted.ByteCount;
        if (formatted.Format == ReceiveViewMode.Text && formatted.Direction == FrameDirection.Rx)
        {
            acc.RxSampleBytes += formatted.RawBytes;
            acc.RxEscapedBytes += formatted.EscapedBytes;
            acc.RxControlBytes += formatted.ControlBytes;
        }
    }

    private static FormattedFrame TruncateFormatted(in FormattedFrame formatted, int maxBytes)
    {
        var truncated = TruncateUtf8(SelectedOutput(formatted), maxBytes);
        var frame = formatted.Format switch
        {
            ReceiveViewMode.Hex => formatted.Frame with { Hex = truncated },
            ReceiveViewMode.HexAscii => formatted.Frame with { HexAscii = truncated },
            _ => formatted.Frame with { Text = truncated },
        };

        return formatted with
        {
            Frame = frame,
            ByteCount = Encoding.UTF8.GetByteCount(truncated),
        };
    }

    private static string TruncateUtf8(string value, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes)
        {
            return value;
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        var cut = maxBytes;
        while (cut > 0 && (bytes[cut] & 0xC0) == 0x80)
        {
            cut--;
        }

        return Encoding.UTF8.GetString(bytes, 0, cut);
    }

    private enum AppendOutcome
    {
        Appended,
        FirstTruncated,
        CapReached,
    }

    private readonly record struct FormattedFrame(
        McpReadFrame Frame,
        ReceiveViewMode Format,
        FrameDirection Direction,
        int ByteCount,
        int RawBytes,
        int EscapedBytes,
        int ControlBytes);

    private readonly record struct ForwardScanOutcome(
        long NextSeq,
        long LastScannedSeq,
        bool EvictedBefore,
        bool Cleared,
        int DirectedFrames);

    private sealed record ReadPlan(
        long SinceSeq,
        bool HasSince,
        McpReadDirection Direction,
        McpReadChannel Channel,
        ReceiveViewMode Format,
        TextEncodingKind Encoding,
        bool StripAnsi,
        int MaxFrames,
        int MaxBytes,
        int WaitTimeoutMs,
        int SettleIdleMs,
        McpSafeRegex? WaitPattern,
        McpSafeRegex? Filter);

    private sealed class ReadAccumulator(Func<IRegexCpuMeter> meterFactory)
    {
        public List<FormattedFrame> Frames { get; } = [];

        public IRegexCpuMeter Meter { get; } = meterFactory();

        public long TotalBytes { get; set; }

        public int ScannedFrames { get; set; }

        public int RegexTimeouts { get; set; }

        public bool Truncated { get; set; }

        public bool PayloadTruncated { get; set; }

        public bool ScanBudgetExceeded { get; set; }

        public bool CapReached { get; set; }

        public bool Matched { get; set; }

        public bool TimedOut { get; set; }

        public bool Overflowed { get; set; }

        public int DroppedFrames { get; set; }

        public int MarkerDroppedFrames { get; set; }

        public int RxSampleBytes { get; set; }

        public int RxEscapedBytes { get; set; }

        public int RxControlBytes { get; set; }
    }

    /// <summary>Rolling raw-byte circular window used for wait-pattern matching (Spec 12 §5.1).</summary>
    private sealed class ByteWindow(int capacity)
    {
        private readonly byte[] _buffer = new byte[capacity];
        private int _start;
        private int _count;

        public void Append(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty)
            {
                return;
            }

            if (data.Length >= capacity)
            {
                data[^capacity..].CopyTo(_buffer);
                _start = 0;
                _count = capacity;
                return;
            }

            var writePos = (_start + _count) % capacity;
            var firstChunk = Math.Min(data.Length, capacity - writePos);
            data[..firstChunk].CopyTo(_buffer.AsSpan(writePos, firstChunk));
            if (firstChunk < data.Length)
            {
                data[firstChunk..].CopyTo(_buffer.AsSpan(0, data.Length - firstChunk));
            }

            var overflow = (_count + data.Length) - capacity;
            if (overflow > 0)
            {
                _start = (_start + overflow) % capacity;
                _count = capacity;
            }
            else
            {
                _count += data.Length;
            }
        }

        public byte[] ToArray()
        {
            if (_count == 0)
            {
                return [];
            }

            var result = new byte[_count];
            var firstPart = Math.Min(_count, capacity - _start);
            Buffer.BlockCopy(_buffer, _start, result, 0, firstPart);
            if (firstPart < _count)
            {
                Buffer.BlockCopy(_buffer, 0, result, firstPart, _count - firstPart);
            }

            return result;
        }
    }

    private sealed class WaitTap(string id, ChannelWriter<DataFrame> writer) : ISessionTap
    {
        private int _droppedFrames;

        public string Id { get; } = id;

        public bool IsEnabled { get; set; } = true;

        public int DroppedFrames => Volatile.Read(ref _droppedFrames);

        public void OnFrame(in DataFrame frame)
        {
            if (!writer.TryWrite(frame))
            {
                Interlocked.Increment(ref _droppedFrames);
            }
        }
    }

    /// <summary>Regex constrained to ≤512 chars and safe execution semantics (Spec 12 §5.3).</summary>
    private sealed class McpSafeRegex
    {
        private const int MaxPatternLength = 512;
        private static readonly TimeSpan _fallbackTimeout = TimeSpan.FromMilliseconds(100);

        private readonly Regex _regex;

        private McpSafeRegex(Regex regex) => _regex = regex;

        public static bool TryCreate(string? pattern, out McpSafeRegex? regex, out string? error)
        {
            regex = null;
            error = null;

            if (string.IsNullOrEmpty(pattern))
            {
                return true;
            }

            if (pattern.Length > MaxPatternLength)
            {
                error = string.Create(
                    CultureInfo.InvariantCulture,
                    $"the pattern must be at most {MaxPatternLength} characters.");
                return false;
            }

            try
            {
                regex = new McpSafeRegex(
                    new Regex(
                        pattern,
                        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant));
                return true;
            }
            catch (NotSupportedException)
            {
                // Constructs such as backreferences/lookarounds are unsupported by NonBacktracking;
                // fall back to a bounded backtracking regex instead.
            }
            catch (ArgumentException ex)
            {
                error = ex.Message;
                return false;
            }

            try
            {
                regex = new McpSafeRegex(
                    new Regex(
                        pattern,
                        RegexOptions.CultureInvariant,
                        _fallbackTimeout));
                return true;
            }
            catch (ArgumentException ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public bool IsMatch(string input, out bool timedOut)
        {
            timedOut = false;
            try
            {
                return _regex.IsMatch(input);
            }
            catch (RegexMatchTimeoutException)
            {
                timedOut = true;
                return false;
            }
        }
    }
}
