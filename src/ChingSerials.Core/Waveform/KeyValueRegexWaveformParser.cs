using System.Globalization;
using System.Text.RegularExpressions;
using ChingSerials.Core.Processing;

namespace ChingSerials.Core.Waveform;

public sealed class KeyValueRegexWaveformParser : IWaveformParser
{
    private const int MaxCachedKeys = 64;
    private const int MaxUnitLength = 8;

    private static readonly TimeSpan _customRegexTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly char[] _tokenSeparators = [' ', '\t', ',', ';'];
    private static readonly char[] _kvSeparators = ['=', ':'];

    private readonly LineStreamAccumulator _lines = new();
    private readonly ParsedChannelValue[] _rowScratch = new ParsedChannelValue[IWaveformEngine.MaxChannels];
    private readonly Dictionary<string, string> _keyCache = new(StringComparer.Ordinal);

    private string? _cachedPattern;
    private Regex? _compiledCustomRegex;
    private string[] _customNamedGroups = [];
    private string? _lastError;
    private long _rejectedNonFiniteCount;

    public WaveformProtocolKind Kind => WaveformProtocolKind.KeyValueRegex;

    public long RejectedNonFiniteCount => _rejectedNonFiniteCount;

    public long ResyncCount => _lines.ResyncCount;

    public string? LastError => _lastError;

    public static bool ValidateCustomPattern(string? pattern, out string? error)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            error = null;
            return true;
        }

        try
        {
            _ = new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.Compiled, _customRegexTimeout);
            error = null;
            return true;
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public void Feed(
        ReadOnlySpan<byte> payload,
        double timestampSeconds,
        WaveformParserOptions options,
        Action<ReadOnlySpan<ParsedChannelValue>, double> emitRow)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(emitRow);

        EnsureCustomRegex(options.CustomRegexPattern);

        _lines.Feed(
            payload,
            options.TextEncoding,
            line => ParseLine(line, timestampSeconds, options.CustomRegexPattern, emitRow));
    }

    public void OnStreamDiscontinuity() => _lines.OnStreamDiscontinuity();

    public void Reset()
    {
        _lines.Reset();
        if (_keyCache.Count > IWaveformEngine.MaxChannels)
        {
            _keyCache.Clear();
        }
    }

    private void EnsureCustomRegex(string? pattern)
    {
        var normalized = string.IsNullOrWhiteSpace(pattern) ? null : pattern;
        if (string.Equals(_cachedPattern, normalized, StringComparison.Ordinal))
        {
            return;
        }

        _cachedPattern = normalized;
        _compiledCustomRegex = null;
        _customNamedGroups = [];
        _lastError = null;

        if (normalized is null)
        {
            return;
        }

        try
        {
            var regex = new Regex(normalized, RegexOptions.CultureInvariant | RegexOptions.Compiled, _customRegexTimeout);
            var groupNames = regex.GetGroupNames();
            var named = new List<string>(groupNames.Length);
            foreach (var name in groupNames)
            {
                if (!int.TryParse(name, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                {
                    named.Add(name);
                }
            }

            _compiledCustomRegex = regex;
            _customNamedGroups = [.. named];
        }
        catch (ArgumentException ex)
        {
            _lastError = ex.Message;
        }
    }

    private void ParseLine(
        string rawLine,
        double timestampSeconds,
        string? customPattern,
        Action<ReadOnlySpan<ParsedChannelValue>, double> emitRow)
    {
        if (string.IsNullOrWhiteSpace(rawLine))
        {
            return;
        }

        var cleanLine = AnsiSgrParser.Strip(rawLine);
        if (string.IsNullOrWhiteSpace(cleanLine))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(customPattern))
        {
            ParseWithCustomRegex(cleanLine, timestampSeconds, emitRow);
            return;
        }

        ParseZeroConfigTokens(cleanLine, timestampSeconds, emitRow);
    }

    private void ParseWithCustomRegex(
        string cleanLine,
        double timestampSeconds,
        Action<ReadOnlySpan<ParsedChannelValue>, double> emitRow)
    {
        if (_compiledCustomRegex is null || _customNamedGroups.Length == 0)
        {
            return;
        }

        var count = 0;
        try
        {
            foreach (Match match in _compiledCustomRegex.Matches(cleanLine))
            {
                if (!match.Success)
                {
                    continue;
                }

                for (var i = 0; i < _customNamedGroups.Length; i++)
                {
                    var groupName = _customNamedGroups[i];
                    var group = match.Groups[groupName];
                    if (!group.Success)
                    {
                        continue;
                    }

                    if (!double.TryParse(group.ValueSpan.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                    {
                        continue;
                    }

                    if (!double.IsFinite(value))
                    {
                        _rejectedNonFiniteCount++;
                        continue;
                    }

                    AddOrUpdateRowValue(groupName, value, ref count);
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Fail closed on catastrophic backtracking.
            return;
        }

        if (count > 0)
        {
            emitRow(_rowScratch.AsSpan(0, count), timestampSeconds);
        }
    }

    private void ParseZeroConfigTokens(
        string cleanLine,
        double timestampSeconds,
        Action<ReadOnlySpan<ParsedChannelValue>, double> emitRow)
    {
        var count = 0;
        var span = cleanLine.AsSpan();

        while (!span.IsEmpty)
        {
            span = span.TrimStart(_tokenSeparators);
            if (span.IsEmpty)
            {
                break;
            }

            var sep = span.IndexOfAny(_tokenSeparators);
            ReadOnlySpan<char> token;
            if (sep >= 0)
            {
                token = span[..sep];
                span = span[(sep + 1)..];
            }
            else
            {
                token = span;
                span = ReadOnlySpan<char>.Empty;
            }

            var kvSep = token.IndexOfAny(_kvSeparators);
            if (kvSep <= 0 || kvSep >= token.Length - 1)
            {
                continue;
            }

            var keySpan = token[..kvSep];
            var rawValSpan = token[(kvSep + 1)..];

            if (!IsValidKey(keySpan))
            {
                continue;
            }

            if (!TryParseValueWithUnit(rawValSpan, out var value, out var nonFinite))
            {
                if (nonFinite)
                {
                    _rejectedNonFiniteCount++;
                }

                continue;
            }

            AddOrUpdateRowValue(InternKey(keySpan), value, ref count);
        }

        if (count > 0)
        {
            emitRow(_rowScratch.AsSpan(0, count), timestampSeconds);
        }
    }

    private string InternKey(ReadOnlySpan<char> keySpan)
    {
        var lookup = _keyCache.GetAlternateLookup<ReadOnlySpan<char>>();
        if (lookup.TryGetValue(keySpan, out var cached))
        {
            return cached;
        }

        var key = new string(keySpan);
        if (_keyCache.Count < MaxCachedKeys)
        {
            _keyCache[key] = key;
        }

        return key;
    }

    private void AddOrUpdateRowValue(string key, double value, ref int count)
    {
        for (var i = 0; i < count; i++)
        {
            if (string.Equals(_rowScratch[i].ChannelKey, key, StringComparison.Ordinal))
            {
                _rowScratch[i] = new ParsedChannelValue(key, value);
                return;
            }
        }

        if (count < IWaveformEngine.MaxChannels)
        {
            _rowScratch[count++] = new ParsedChannelValue(key, value);
        }
    }

    private static bool IsValidKey(ReadOnlySpan<char> key)
    {
        if (key.IsEmpty)
        {
            return false;
        }

        var first = key[0];
        if (first is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '_'))
        {
            return false;
        }

        for (var i = 1; i < key.Length; i++)
        {
            var c = key[i];
            if (c is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '.'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryParseValueWithUnit(ReadOnlySpan<char> rawVal, out double value, out bool isNonFinite)
    {
        value = 0.0;
        isNonFinite = false;

        if (rawVal.IsEmpty || HasHexOrBinaryRadixPrefix(rawVal))
        {
            return false;
        }

        if (!TrySplitNumberAndUnit(rawVal, out var numSpan, out var unitSpan))
        {
            return false;
        }

        if (!unitSpan.IsEmpty && IsUnsignedInteger(numSpan) && IsHexLettersOnly(unitSpan))
        {
            if (!IsAllowedHexLikeSiUnit(unitSpan))
            {
                return false;
            }
        }

        if (!double.TryParse(numSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return false;
        }

        if (!double.IsFinite(value))
        {
            isNonFinite = true;
            return false;
        }

        return true;
    }

    private static bool TrySplitNumberAndUnit(
        ReadOnlySpan<char> rawVal,
        out ReadOnlySpan<char> numSpan,
        out ReadOnlySpan<char> unitSpan)
    {
        numSpan = ReadOnlySpan<char>.Empty;
        unitSpan = ReadOnlySpan<char>.Empty;

        var pos = 0;
        if (rawVal[pos] is '+' or '-')
        {
            pos++;
        }

        var intStart = pos;
        while (pos < rawVal.Length && rawVal[pos] is >= '0' and <= '9')
        {
            pos++;
        }

        if (pos == intStart)
        {
            return false;
        }

        if (pos < rawVal.Length && rawVal[pos] == '.')
        {
            if (pos + 1 >= rawVal.Length || rawVal[pos + 1] is < '0' or > '9')
            {
                return false;
            }

            pos++;
            while (pos < rawVal.Length && rawVal[pos] is >= '0' and <= '9')
            {
                pos++;
            }
        }

        if (pos < rawVal.Length && rawVal[pos] is 'e' or 'E')
        {
            var expStart = pos;
            var expPos = pos + 1;
            if (expPos < rawVal.Length && rawVal[expPos] is '+' or '-')
            {
                expPos++;
            }

            var expDigitsStart = expPos;
            while (expPos < rawVal.Length && rawVal[expPos] is >= '0' and <= '9')
            {
                expPos++;
            }

            pos = expPos > expDigitsStart ? expPos : expStart;
        }

        var unit = rawVal[pos..];
        if (unit.Length > MaxUnitLength)
        {
            return false;
        }

        for (var i = 0; i < unit.Length; i++)
        {
            if (!IsAllowedUnitChar(unit[i]))
            {
                return false;
            }
        }

        numSpan = rawVal[..pos];
        unitSpan = unit;
        return true;
    }

    private static bool IsAllowedUnitChar(char c) =>
        c is (>= 'A' and <= 'Z')
            or (>= 'a' and <= 'z')
            or '%' or '°' or 'µ' or 'μ' or 'Ω' or 'Ω' or '²' or '³' or '/';

    private static bool IsAllowedHexLikeSiUnit(ReadOnlySpan<char> unit) =>
        unit is "C" or "A" or "F" or "dB";

    private static bool HasHexOrBinaryRadixPrefix(ReadOnlySpan<char> rawVal)
    {
        var cursor = rawVal;
        if (cursor[0] is '+' or '-')
        {
            cursor = cursor[1..];
        }

        return cursor.Length >= 2
            && cursor[0] == '0'
            && cursor[1] is 'x' or 'X' or 'b' or 'B';
    }

    private static bool IsUnsignedInteger(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty)
        {
            return false;
        }

        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsHexLettersOnly(ReadOnlySpan<char> span)
    {
        for (var i = 0; i < span.Length; i++)
        {
            var c = span[i];
            if (c is not ((>= 'A' and <= 'F') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return !span.IsEmpty;
    }
}
