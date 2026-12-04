using System.Buffers;

namespace ChingSerials.Cli.Cli.Text;

/// <summary>
/// Stateful diagnostic hex-dump formatter for the <c>--hex</c> RX path.
/// Emits lowercase bytes separated by single spaces, sixteen bytes per line, and a
/// trailing CRLF per emitted line. Partial lines are held until completed or flushed.
/// </summary>
internal sealed class HexDumpFormatter
{
    internal const int BytesPerLine = 16;

    private const string HexDigits = "0123456789abcdef";

    private readonly byte[] _line = new byte[BytesPerLine];
    private int _count;

    /// <summary>
    /// Formats <paramref name="bytes"/> incrementally; a full line is emitted only when sixteen
    /// bytes have accumulated, so chunk boundaries never break a line.
    /// </summary>
    public void Write(ReadOnlySpan<byte> bytes, IBufferWriter<char> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        foreach (var value in bytes)
        {
            if (_count == BytesPerLine)
            {
                EmitLine(writer);
            }

            _line[_count++] = value;
        }
    }

    /// <summary>Emits the buffered partial line (if any) and resets the formatter.</summary>
    public void FlushLine(IBufferWriter<char> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        if (_count > 0)
        {
            EmitLine(writer);
        }
    }

    /// <summary>Convenience overload that formats the span and flushes the trailing partial line.</summary>
    public string Format(ReadOnlySpan<byte> bytes)
    {
        var writer = new ArrayBufferWriter<char>(Math.Max(8, ((bytes.Length + BytesPerLine) * 3) + 2));
        Write(bytes, writer);
        FlushLine(writer);
        return new string(writer.WrittenSpan);
    }

    private void EmitLine(IBufferWriter<char> writer)
    {
        var span = writer.GetSpan((_count * 3) + 2);
        var position = 0;
        for (var index = 0; index < _count; index++)
        {
            if (index > 0)
            {
                span[position++] = ' ';
            }

            var value = _line[index];
            span[position++] = HexDigits[value >> 4];
            span[position++] = HexDigits[value & 0x0F];
        }

        span[position++] = '\r';
        span[position++] = '\n';
        writer.Advance(position);
        _count = 0;
    }
}
