using ChingSerials.Core.Session;

namespace ChingSerials.Core.Automation;

/// <summary>
/// How an <see cref="AutoReplyRule"/> matches an inbound frame payload.
/// </summary>
public enum AutoReplyMatchMode : byte
{
    /// <summary>Decoded text contains the pattern.</summary>
    Contains = 0,

    /// <summary>Decoded text equals the pattern.</summary>
    Equals = 1,

    /// <summary>Decoded text starts with the pattern.</summary>
    StartsWith = 2,

    /// <summary>Decoded text matches the pattern as a regular expression.</summary>
    Regex = 3,

    /// <summary>Raw payload starts with the bytes parsed from the HEX pattern.</summary>
    HexPrefix = 4,
}

/// <summary>
/// Structured validation result for an <see cref="AutoReplyRule"/>.
/// When <see cref="ErrorPosition"/> is populated, it is a 1-based character index suitable for localized format strings.
/// </summary>
public readonly record struct AutoReplyValidationResult(
    bool IsValid,
    string? ErrorKey = null,
    int? ErrorPosition = null)
{
    public static AutoReplyValidationResult Success { get; } = new(true);

    public static AutoReplyValidationResult Failure(string errorKey, int? errorPosition = null) =>
        new(false, errorKey, errorPosition);
}

/// <summary>
/// A declarative "when this is received, send that" automation rule.
/// Rules are evaluated only against RX frames and only while the engine master switch is ON.
/// </summary>
public sealed record AutoReplyRule(
    string Id,
    string Name,
    string MatchPattern,
    AutoReplyMatchMode MatchMode = AutoReplyMatchMode.Contains,
    bool CaseSensitive = false,
    TextEncodingKind MatchEncoding = TextEncodingKind.Utf8,
    string ReplyPayload = "",
    PayloadFormat ReplyFormat = PayloadFormat.Text,
    TextEncodingKind ReplyEncoding = TextEncodingKind.Utf8,
    LineEndingKind ReplyLineEnding = LineEndingKind.None,
    string? ReplyChecksumProviderId = null,
    int DelayMs = 0,
    int CooldownMs = 1000,
    int? MaxFires = null,
    bool IsEnabled = true)
{
    /// <summary>
    /// Builds the outbound request for this rule. HEX replies never carry a line ending,
    /// mirroring the send composer and quick-command behaviour.
    /// </summary>
    public SendRequest ToSendRequest(FrameOrigin origin = FrameOrigin.Automation) => new(
        RawInput: ReplyPayload ?? string.Empty,
        Format: ReplyFormat,
        Encoding: ReplyEncoding,
        LineEnding: ReplyFormat == PayloadFormat.Hex ? LineEndingKind.None : ReplyLineEnding,
        ChecksumProviderId: ReplyChecksumProviderId,
        Origin: origin);
}

/// <summary>Result of a zero-hardware dry-run match against a simulated RX payload.</summary>
public sealed record AutoReplyDryRunMatch(
    AutoReplyRule Rule,
    byte[] ReplyBytes,
    byte[] ChecksumBytes);

/// <summary>Live engine counters surfaced to the panel.</summary>
public readonly record struct AutoReplyStatus(
    bool IsEnabled,
    long RepliesSent,
    long SuppressedReplies,
    string? LastRuleName,
    DateTimeOffset? LastReplyUtc)
{
    public static AutoReplyStatus Initial { get; } = new(false, 0, 0, null, null);
}

/// <summary>
/// Auto-Reply orchestrator attached to a session's tap fan-out.
/// Safety contract: <see cref="ISessionTap.IsEnabled"/> always starts <c>false</c> on every launch,
/// is never persisted as ON, and automatically disarms when the attached session leaves Connected.
/// </summary>
public interface IAutoReplyEngine : ISessionTap, IAsyncDisposable
{
    AutoReplyStatus Status { get; }

    event EventHandler<AutoReplyStatus>? StatusChanged;

    /// <summary>Binds the engine to a session used for outbound replies.</summary>
    void Attach(IPortSession session);

    /// <summary>Unbinds the session, disarms, and drops pending replies.</summary>
    void Detach();

    /// <summary>Replaces the active rule set (thread-safe precompiled snapshot swap).</summary>
    void SetRules(IReadOnlyList<AutoReplyRule> rules);

    /// <summary>Clears reply, per-rule fire-count, and cooldown history.</summary>
    void ResetCounters();
}

/// <summary>Persists auto-reply rules as atomic JSON, mirroring <see cref="IQuickCommandStore"/>.</summary>
public interface IAutoReplyRuleStore
{
    IReadOnlyList<AutoReplyRule> GetAll();

    event EventHandler? Changed;

    Task LoadAsync(CancellationToken ct = default);

    Task UpsertAsync(AutoReplyRule rule, CancellationToken ct = default);

    Task DeleteAsync(string id, CancellationToken ct = default);

    Task ReorderAsync(IReadOnlyList<string> orderedIds, CancellationToken ct = default);

    Task<int> ImportAsync(string filePath, bool merge = true, CancellationToken ct = default);

    Task ExportAsync(string filePath, CancellationToken ct = default);
}
