using System.Buffers;
using System.Globalization;
using System.Text;
using ChingSerials.Core.Processing;

namespace ChingSerials.Core.Storage;

public sealed class FrameExporter : IFrameExporter
{
    private static readonly Encoding _utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly SearchValues<char> _csvSpecialChars = SearchValues.Create(",\"\r\n");

    public async Task ExportAsync(
        IEnumerable<DataFrame> frames,
        string filePath,
        ExportOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(options);

        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        try
        {
            if (options.Format == ExportFormat.RawBinary)
            {
                await ExportBinaryAsync(frames, filePath, options, ct);
                return;
            }

            await using var stream = new FileStream(
                filePath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 65536,
                useAsync: true);
            await using var writer = new StreamWriter(stream, _utf8NoBom, bufferSize: 65536);

            if (options.Format == ExportFormat.Csv)
            {
                await writer.WriteLineAsync("SequenceId,Timestamp,Direction,ByteLength,Payload");
            }

            foreach (var frame in frames)
            {
                ct.ThrowIfCancellationRequested();

                if (!options.IncludeTx && frame.Direction == FrameDirection.Tx)
                {
                    continue;
                }

                var rendered = FormatPayload(frame, options);
                switch (options.Format)
                {
                    case ExportFormat.PlainText:
                        await writer.WriteLineAsync(rendered);
                        break;

                    case ExportFormat.TimestampedLog:
                        var timestamp = frame.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                        var dir = GetDirectionTag(frame.Direction);
                        await writer.WriteLineAsync($"[{timestamp}] [{dir}] {rendered}");
                        break;

                    case ExportFormat.Csv:
                        var iso = frame.Timestamp.ToString("O", CultureInfo.InvariantCulture);
                        var dirCsv = GetDirectionTag(frame.Direction);
                        var line = string.Create(
                            CultureInfo.InvariantCulture,
                            $"{frame.SequenceId},{EscapeCsvField(iso)},{dirCsv},{frame.Payload.Length},{EscapeCsvField(rendered)}");
                        await writer.WriteLineAsync(line);
                        break;

                    default:
                        throw new ArgumentOutOfRangeException(nameof(options), $"Unsupported export format: {options.Format}.");
                }
            }

            await writer.FlushAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new StorageException(
                AtomicJsonStore.ClassifyIoException(ex),
                $"Failed to export frames to '{filePath}': {ex.Message}",
                filePath,
                ex);
        }
    }

    internal static string EscapeCsvField(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (value.AsSpan().IndexOfAny(_csvSpecialChars) < 0)
        {
            return value;
        }

        return $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    private static async Task ExportBinaryAsync(
        IEnumerable<DataFrame> frames,
        string filePath,
        ExportOptions options,
        CancellationToken ct)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 65536,
            useAsync: true);

        foreach (var frame in frames)
        {
            ct.ThrowIfCancellationRequested();

            if (frame.Direction == FrameDirection.Marker)
            {
                continue;
            }

            if (!options.IncludeTx && frame.Direction == FrameDirection.Tx)
            {
                continue;
            }

            if (!frame.Payload.IsEmpty)
            {
                await stream.WriteAsync(frame.Payload, ct);
            }
        }

        await stream.FlushAsync(ct);
    }

    private static string FormatPayload(in DataFrame frame, ExportOptions options)
    {
        if (frame.Direction == FrameDirection.Marker)
        {
            return Encoding.UTF8.GetString(frame.Payload.Span);
        }

        var span = frame.Payload.Span;
        return options.ViewMode switch
        {
            ReceiveViewMode.Hex => HexCodec.FormatHex(span),
            ReceiveViewMode.HexAscii => HexCodec.FormatHexAscii(span),
            _ => FormatTextPayload(span, options.Encoding, options.StripAnsi),
        };
    }

    private static string FormatTextPayload(ReadOnlySpan<byte> span, TextEncodingKind encoding, bool stripAnsi)
    {
        var text = EncodingRegistry.DecodeWithHexEscape(span, encoding, out _);
        return stripAnsi ? AnsiSgrParser.Strip(text) : text;
    }

    private static string GetDirectionTag(FrameDirection direction) =>
        direction switch
        {
            FrameDirection.Rx => "RX",
            FrameDirection.Tx => "TX",
            FrameDirection.Marker => "SYS",
            _ => "UNK",
        };
}
