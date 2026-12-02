using System.Globalization;
using ChingSerials.Core.Processing;

namespace ChingSerials.Core.Waveform;

public sealed class CsvFireWaterWaveformParser : IWaveformParser
{
    private static readonly string[] _channelKeys =
    [
        "CH0", "CH1", "CH2", "CH3", "CH4", "CH5", "CH6", "CH7",
        "CH8", "CH9", "CH10", "CH11", "CH12", "CH13", "CH14", "CH15",
    ];

    private static readonly char[] _whitespaceSeparators = [' ', '\t'];

    private readonly LineStreamAccumulator _lines = new();
    private readonly ParsedChannelValue[] _rowScratch = new ParsedChannelValue[IWaveformEngine.MaxChannels];

    private long _rejectedNonFiniteCount;

    public WaveformProtocolKind Kind => WaveformProtocolKind.CsvFireWater;

    public long RejectedNonFiniteCount => _rejectedNonFiniteCount;

    public long ResyncCount => _lines.ResyncCount;

    public string? LastError => null;

    public void Feed(
        ReadOnlySpan<byte> payload,
        double timestampSeconds,
        WaveformParserOptions options,
        Action<ReadOnlySpan<ParsedChannelValue>, double> emitRow)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(emitRow);

        var prefixFilter = string.IsNullOrWhiteSpace(options.CsvPrefixFilter)
            ? null
            : options.CsvPrefixFilter.Trim();

        _lines.Feed(
            payload,
            options.TextEncoding,
            line => ParseLine(line, timestampSeconds, prefixFilter, emitRow));
    }

    public void OnStreamDiscontinuity() => _lines.OnStreamDiscontinuity();

    public void Reset() => _lines.Reset();

    private void ParseLine(
        string rawLine,
        double timestampSeconds,
        string? prefixFilter,
        Action<ReadOnlySpan<ParsedChannelValue>, double> emitRow)
    {
        if (string.IsNullOrWhiteSpace(rawLine))
        {
            return;
        }

        var stripped = AnsiSgrParser.Strip(rawLine).Trim();
        if (stripped.Length == 0)
        {
            return;
        }

        ReadOnlySpan<char> valueSpan = stripped.AsSpan();
        var colonIndex = valueSpan.IndexOf(':');
        if (colonIndex >= 0)
        {
            var labelSpan = valueSpan[..colonIndex].Trim();
            if (prefixFilter is not null)
            {
                if (!labelSpan.Equals(prefixFilter.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            valueSpan = valueSpan[(colonIndex + 1)..].Trim();
        }
        else if (prefixFilter is not null)
        {
            return;
        }

        if (valueSpan.IsEmpty)
        {
            return;
        }

        var useComma = valueSpan.IndexOf(',') >= 0;
        var count = 0;
        var hasNonFinite = false;

        if (useComma)
        {
            var cursor = valueSpan;
            while (!cursor.IsEmpty)
            {
                var sep = cursor.IndexOf(',');
                ReadOnlySpan<char> token;
                if (sep >= 0)
                {
                    token = cursor[..sep].Trim();
                    cursor = cursor[(sep + 1)..];
                }
                else
                {
                    token = cursor.Trim();
                    cursor = ReadOnlySpan<char>.Empty;
                }

                if (token.IsEmpty)
                {
                    // Trailing comma (e.g. "1.0,2.0,") is ignored only at end of line; empty middle field invalidates row.
                    if (cursor.IsEmpty)
                    {
                        break;
                    }

                    return;
                }

                if (!TryParseFiniteDouble(token, out var value, out var nonFinite))
                {
                    if (nonFinite)
                    {
                        hasNonFinite = true;
                    }
                    else
                    {
                        return;
                    }
                }
                else if (count < IWaveformEngine.MaxChannels)
                {
                    _rowScratch[count] = new ParsedChannelValue(_channelKeys[count], value);
                    count++;
                }
            }
        }
        else
        {
            var cursor = valueSpan;
            while (!cursor.IsEmpty)
            {
                cursor = cursor.TrimStart(_whitespaceSeparators);
                if (cursor.IsEmpty)
                {
                    break;
                }

                var sep = cursor.IndexOfAny(_whitespaceSeparators);
                ReadOnlySpan<char> token;
                if (sep >= 0)
                {
                    token = cursor[..sep];
                    cursor = cursor[(sep + 1)..];
                }
                else
                {
                    token = cursor;
                    cursor = ReadOnlySpan<char>.Empty;
                }

                if (!TryParseFiniteDouble(token, out var value, out var nonFinite))
                {
                    if (nonFinite)
                    {
                        hasNonFinite = true;
                    }
                    else
                    {
                        return;
                    }
                }
                else if (count < IWaveformEngine.MaxChannels)
                {
                    _rowScratch[count] = new ParsedChannelValue(_channelKeys[count], value);
                    count++;
                }
            }
        }

        if (hasNonFinite)
        {
            _rejectedNonFiniteCount++;
            return;
        }

        if (count > 0)
        {
            emitRow(_rowScratch.AsSpan(0, count), timestampSeconds);
        }
    }

    private static bool TryParseFiniteDouble(ReadOnlySpan<char> token, out double value, out bool isNonFinite)
    {
        if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            if (double.IsFinite(value))
            {
                isNonFinite = false;
                return true;
            }

            isNonFinite = true;
            return false;
        }

        isNonFinite = false;
        return false;
    }
}
