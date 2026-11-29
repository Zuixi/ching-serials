using System.Text.RegularExpressions;
using ChingSerials.Core.Processing;

namespace ChingSerials.Core.Automation;

/// <summary>
/// Pure, side-effect-free rule matching and validation used by <see cref="AutoReplyTap"/>.
/// Kept separate so the matching semantics are exhaustively unit-testable without a session.
/// </summary>
public static class AutoReplyMatcher
{
    public const int MaxDelayMs = 60_000;
    public const int MaxCooldownMs = 3_600_000;

    /// <summary>
    /// Upper bound for regex evaluation so a pathological pattern can never stall the matcher worker.
    /// </summary>
    public static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Returns <c>true</c> when the inbound payload satisfies the rule's match pattern.
    /// Empty patterns never match. Invalid HEX or regex patterns fail closed.
    /// </summary>
    public static bool Matches(AutoReplyRule rule, ReadOnlySpan<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(rule);

        if (string.IsNullOrEmpty(rule.MatchPattern) || payload.IsEmpty)
        {
            return false;
        }

        var compiled = CompiledAutoReplyRule.Compile(rule);
        var decodeCache = new FrameDecodeCache();
        return compiled.Matches(payload, ref decodeCache);
    }

    /// <summary>Decodes an inbound payload using the rule's match encoding.</summary>
    public static string Decode(AutoReplyRule rule, ReadOnlySpan<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(rule);

        if (payload.IsEmpty)
        {
            return string.Empty;
        }

        return EncodingRegistry.GetEncoding(rule.MatchEncoding).GetString(payload);
    }

    /// <summary>
    /// Validates a rule and returns a structured result with localized error key and optional 1-based position.
    /// </summary>
    public static AutoReplyValidationResult Validate(AutoReplyRule rule, IChecksumRegistry? checksumRegistry = null)
    {
        ArgumentNullException.ThrowIfNull(rule);

        if (string.IsNullOrWhiteSpace(rule.MatchPattern))
        {
            return AutoReplyValidationResult.Failure("AutoReply_ErrorPatternRequired");
        }

        if (rule.MatchMode == AutoReplyMatchMode.HexPrefix)
        {
            var parsed = HexCodec.TryParse(rule.MatchPattern);
            if (!parsed.IsSuccess)
            {
                return AutoReplyValidationResult.Failure(
                    parsed.ErrorCode ?? HexCodec.ErrorInvalidChar,
                    (parsed.ErrorPosition ?? 0) + 1);
            }

            if (parsed.Bytes.Length == 0)
            {
                return AutoReplyValidationResult.Failure("AutoReply_ErrorPatternRequired");
            }
        }
        else if (rule.MatchMode == AutoReplyMatchMode.Regex)
        {
            try
            {
                _ = new Regex(rule.MatchPattern, RegexOptions.CultureInvariant, RegexTimeout);
            }
            catch (ArgumentException)
            {
                return AutoReplyValidationResult.Failure("AutoReply_ErrorInvalidRegex");
            }
        }

        if (rule.ReplyFormat == PayloadFormat.Text)
        {
            if (string.IsNullOrEmpty(rule.ReplyPayload))
            {
                return AutoReplyValidationResult.Failure("AutoReply_ErrorReplyRequired");
            }
        }
        else if (rule.ReplyFormat == PayloadFormat.Hex)
        {
            if (string.IsNullOrWhiteSpace(rule.ReplyPayload))
            {
                return AutoReplyValidationResult.Failure("AutoReply_ErrorReplyRequired");
            }

            var parsed = HexCodec.TryParse(rule.ReplyPayload);
            if (!parsed.IsSuccess)
            {
                return AutoReplyValidationResult.Failure(
                    parsed.ErrorCode ?? HexCodec.ErrorInvalidChar,
                    (parsed.ErrorPosition ?? 0) + 1);
            }

            if (parsed.Bytes.Length == 0)
            {
                return AutoReplyValidationResult.Failure("AutoReply_ErrorReplyRequired");
            }
        }
        else if (rule.ReplyFormat == PayloadFormat.Mixed)
        {
            if (string.IsNullOrEmpty(rule.ReplyPayload))
            {
                return AutoReplyValidationResult.Failure("AutoReply_ErrorReplyRequired");
            }

            var parsed = MixedPayloadCodec.TryParse(rule.ReplyPayload, rule.ReplyEncoding);
            if (!parsed.IsSuccess)
            {
                return AutoReplyValidationResult.Failure(
                    parsed.ErrorCode ?? MixedPayloadCodec.ErrorInvalidEscape,
                    (parsed.ErrorPosition ?? 0) + 1);
            }

            if (parsed.Bytes.Length == 0)
            {
                return AutoReplyValidationResult.Failure("AutoReply_ErrorReplyRequired");
            }
        }

        if (!string.IsNullOrWhiteSpace(rule.ReplyChecksumProviderId)
            && checksumRegistry is not null
            && checksumRegistry.FindById(rule.ReplyChecksumProviderId) is null)
        {
            return AutoReplyValidationResult.Failure("AutoReply_ErrorGeneric");
        }

        if (rule.DelayMs < 0 || rule.DelayMs > MaxDelayMs)
        {
            return AutoReplyValidationResult.Failure("AutoReply_ErrorDelayRange");
        }

        if (rule.CooldownMs < 0 || rule.CooldownMs > MaxCooldownMs)
        {
            return AutoReplyValidationResult.Failure("AutoReply_ErrorCooldownRange");
        }

        if (rule.MaxFires is <= 0)
        {
            return AutoReplyValidationResult.Failure("AutoReply_ErrorMaxFiresRange");
        }

        return AutoReplyValidationResult.Success;
    }

    /// <summary>
    /// True when the rule has enough information to be armed. Convenience wrapper over <see cref="Validate"/>.
    /// </summary>
    public static bool IsValid(AutoReplyRule rule, out string? errorKey)
    {
        var result = Validate(rule);
        errorKey = result.ErrorKey;
        return result.IsValid;
    }

    /// <summary>
    /// Evaluates enabled rules against a simulated RX payload with zero side effects (no port TX, no cooldown mutation).
    /// Returns every matched rule together with the exact encoded wire bytes and appended checksum bytes.
    /// </summary>
    public static IReadOnlyList<AutoReplyDryRunMatch> EvaluateDryRun(
        IReadOnlyList<AutoReplyRule> rules,
        ReadOnlySpan<byte> payload,
        IChecksumRegistry? checksumRegistry = null)
    {
        ArgumentNullException.ThrowIfNull(rules);

        if (rules.Count == 0 || payload.IsEmpty)
        {
            return [];
        }

        var decodeCache = new FrameDecodeCache();
        var matches = new List<AutoReplyDryRunMatch>();

        for (var i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            if (!rule.IsEnabled)
            {
                continue;
            }

            var compiled = CompiledAutoReplyRule.Compile(rule);
            if (!compiled.Matches(payload, ref decodeCache))
            {
                continue;
            }

            if (TryBuildReplyBytes(rule, checksumRegistry, out var wireBytes, out var checksumBytes))
            {
                matches.Add(new AutoReplyDryRunMatch(rule, wireBytes, checksumBytes));
            }
        }

        return matches;
    }

    private static bool TryBuildReplyBytes(
        AutoReplyRule rule,
        IChecksumRegistry? checksumRegistry,
        out byte[] wireBytes,
        out byte[] checksumBytes)
    {
        wireBytes = [];
        checksumBytes = [];

        byte[] baseBytes;
        if (rule.ReplyFormat == PayloadFormat.Hex)
        {
            var parsed = HexCodec.TryParse(rule.ReplyPayload ?? string.Empty);
            if (!parsed.IsSuccess || parsed.Bytes.Length == 0)
            {
                return false;
            }

            baseBytes = parsed.Bytes;
        }
        else if (rule.ReplyFormat == PayloadFormat.Mixed)
        {
            var parsed = MixedPayloadCodec.TryParse(rule.ReplyPayload ?? string.Empty, rule.ReplyEncoding);
            if (!parsed.IsSuccess || parsed.Bytes.Length == 0)
            {
                return false;
            }

            baseBytes = parsed.Bytes;
        }
        else
        {
            var raw = rule.ReplyPayload ?? string.Empty;
            if (raw.Length == 0)
            {
                return false;
            }

            baseBytes = EncodingRegistry.GetEncoding(rule.ReplyEncoding).GetBytes(raw);
        }

        var withEol = rule.ReplyFormat == PayloadFormat.Hex
            ? baseBytes
            : LineEndingHelper.Append(baseBytes, rule.ReplyLineEnding);

        if (!string.IsNullOrWhiteSpace(rule.ReplyChecksumProviderId)
            && !rule.ReplyChecksumProviderId.Equals("none", StringComparison.OrdinalIgnoreCase)
            && checksumRegistry?.FindById(rule.ReplyChecksumProviderId) is { } provider)
        {
            var computed = provider.Compute(withEol);
            if (computed.Length > 0)
            {
                checksumBytes = computed.ToArray();
                wireBytes = new byte[withEol.Length + checksumBytes.Length];
                Buffer.BlockCopy(withEol, 0, wireBytes, 0, withEol.Length);
                Buffer.BlockCopy(checksumBytes, 0, wireBytes, withEol.Length, checksumBytes.Length);
                return true;
            }
        }

        wireBytes = withEol;
        return true;
    }
}

/// <summary>
/// Per-frame decoded string cache so multiple rules sharing an encoding decode each RX payload at most once.
/// </summary>
internal ref struct FrameDecodeCache
{
    private string? _utf8;
    private string? _gbk;
    private string? _gb18030;
    private string? _ascii;

    public string GetDecoded(TextEncodingKind encoding, ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
        {
            return string.Empty;
        }

        return encoding switch
        {
            TextEncodingKind.Utf8 => _utf8 ??= EncodingRegistry.GetEncoding(TextEncodingKind.Utf8).GetString(payload),
            TextEncodingKind.Gbk => _gbk ??= EncodingRegistry.GetEncoding(TextEncodingKind.Gbk).GetString(payload),
            TextEncodingKind.Gb18030 => _gb18030 ??= EncodingRegistry.GetEncoding(TextEncodingKind.Gb18030).GetString(payload),
            TextEncodingKind.Ascii => _ascii ??= EncodingRegistry.GetEncoding(TextEncodingKind.Ascii).GetString(payload),
            _ => EncodingRegistry.GetEncoding(encoding).GetString(payload),
        };
    }
}

/// <summary>
/// Precompiled representation of an <see cref="AutoReplyRule"/> built once on <see cref="IAutoReplyEngine.SetRules"/>
/// so hot-path RX evaluation allocates zero regex objects and zero HEX byte arrays.
/// </summary>
internal sealed class CompiledAutoReplyRule
{
    private readonly byte[]? _hexPrefix;
    private readonly Regex? _regex;
    private readonly StringComparison _comparison;
    private readonly bool _canMatch;

    private CompiledAutoReplyRule(
        AutoReplyRule rule,
        byte[]? hexPrefix,
        Regex? regex,
        StringComparison comparison,
        bool canMatch)
    {
        Rule = rule;
        _hexPrefix = hexPrefix;
        _regex = regex;
        _comparison = comparison;
        _canMatch = canMatch;
    }

    public AutoReplyRule Rule { get; }

    public static CompiledAutoReplyRule Compile(AutoReplyRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);

        if (string.IsNullOrEmpty(rule.MatchPattern))
        {
            return new CompiledAutoReplyRule(rule, null, null, StringComparison.Ordinal, canMatch: false);
        }

        if (rule.MatchMode == AutoReplyMatchMode.HexPrefix)
        {
            var parsed = HexCodec.TryParse(rule.MatchPattern);
            var valid = parsed.IsSuccess && parsed.Bytes.Length > 0;
            return new CompiledAutoReplyRule(
                rule,
                valid ? parsed.Bytes : null,
                null,
                StringComparison.Ordinal,
                canMatch: valid);
        }

        if (rule.MatchMode == AutoReplyMatchMode.Regex)
        {
            var options = RegexOptions.Compiled
                | RegexOptions.CultureInvariant
                | (rule.CaseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
            try
            {
                var compiled = new Regex(rule.MatchPattern, options, AutoReplyMatcher.RegexTimeout);
                return new CompiledAutoReplyRule(rule, null, compiled, StringComparison.Ordinal, canMatch: true);
            }
            catch (ArgumentException)
            {
                return new CompiledAutoReplyRule(rule, null, null, StringComparison.Ordinal, canMatch: false);
            }
        }

        var comparison = rule.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return new CompiledAutoReplyRule(rule, null, null, comparison, canMatch: true);
    }

    public bool Matches(ReadOnlySpan<byte> payload, ref FrameDecodeCache decodeCache)
    {
        if (!_canMatch || payload.IsEmpty)
        {
            return false;
        }

        if (Rule.MatchMode == AutoReplyMatchMode.HexPrefix)
        {
            return _hexPrefix is not null && payload.StartsWith(_hexPrefix);
        }

        var text = decodeCache.GetDecoded(Rule.MatchEncoding, payload);
        if (text.Length == 0)
        {
            return false;
        }

        if (Rule.MatchMode == AutoReplyMatchMode.Regex)
        {
            if (_regex is null)
            {
                return false;
            }

            try
            {
                return _regex.IsMatch(text);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }

        return Rule.MatchMode switch
        {
            AutoReplyMatchMode.Contains => text.Contains(Rule.MatchPattern, _comparison),
            AutoReplyMatchMode.Equals => text.Equals(Rule.MatchPattern, _comparison),
            AutoReplyMatchMode.StartsWith => text.StartsWith(Rule.MatchPattern, _comparison),
            _ => false,
        };
    }
}
