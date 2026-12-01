using ChingSerials.Core.Processing;

namespace ChingSerials.Core.Waveform;

/// <summary>
/// Shared byte-level line assembler for text waveform protocols with 4 KB partial-line ceiling
/// and clean distinction between mid-stream discontinuity and clean stream reset.
/// </summary>
internal sealed class LineStreamAccumulator
{
    public const int MaxLineBytes = 4096;

    private readonly byte[] _buffer = new byte[MaxLineBytes];
    private int _length;
    private bool _discardUntilNewline;
    private long _resyncCount;

    public long ResyncCount => _resyncCount;

    public void Feed(
        ReadOnlySpan<byte> payload,
        TextEncodingKind textEncoding,
        Action<string> onLine)
    {
        if (payload.IsEmpty)
        {
            return;
        }

        var encoding = EncodingRegistry.GetEncoding(textEncoding);
        var remaining = payload;

        while (!remaining.IsEmpty)
        {
            var nlIndex = remaining.IndexOf((byte)'\n');

            if (_discardUntilNewline)
            {
                if (nlIndex < 0)
                {
                    return;
                }

                remaining = remaining[(nlIndex + 1)..];
                _discardUntilNewline = false;
                _resyncCount++;
                continue;
            }

            if (nlIndex >= 0)
            {
                var segment = remaining[..nlIndex];
                remaining = remaining[(nlIndex + 1)..];

                if (_length + segment.Length > MaxLineBytes)
                {
                    _length = 0;
                    _resyncCount++;
                    continue;
                }

                string line;
                if (_length == 0)
                {
                    line = DecodeTrimmedCr(segment, encoding);
                }
                else
                {
                    segment.CopyTo(_buffer.AsSpan(_length));
                    var totalLen = _length + segment.Length;
                    _length = 0;
                    line = DecodeTrimmedCr(_buffer.AsSpan(0, totalLen), encoding);
                }

                onLine(line);
                continue;
            }

            // No newline in remaining bytes: buffer partial fragment up to MaxLineBytes.
            if (_length + remaining.Length > MaxLineBytes)
            {
                _length = 0;
                _discardUntilNewline = true;
                return;
            }

            remaining.CopyTo(_buffer.AsSpan(_length));
            _length += remaining.Length;
            return;
        }
    }

    public void OnStreamDiscontinuity()
    {
        _length = 0;
        _discardUntilNewline = true;
    }

    public void Reset()
    {
        _length = 0;
        _discardUntilNewline = false;
    }

    private static string DecodeTrimmedCr(ReadOnlySpan<byte> lineBytes, System.Text.Encoding encoding)
    {
        if (!lineBytes.IsEmpty && lineBytes[^1] == (byte)'\r')
        {
            lineBytes = lineBytes[..^1];
        }

        return lineBytes.IsEmpty ? string.Empty : encoding.GetString(lineBytes);
    }
}
