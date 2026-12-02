using ChingSerials.Core;
using ChingSerials.Core.Automation;

namespace ChingSerials.App.Panels.AutoReply;

public sealed class AutoReplyDryRunMatchItem(
    string ruleName,
    string byteCountBadge,
    string wireHexPreview,
    string? checksumHex)
{
    public string RuleName { get; } = ruleName;

    public string ByteCountBadge { get; } = byteCountBadge;

    public string WireHexPreview { get; } = wireHexPreview;

    public string ChecksumBadge { get; } = string.IsNullOrEmpty(checksumHex) ? string.Empty : $"+{checksumHex}";

    public bool HasChecksum => !string.IsNullOrEmpty(ChecksumBadge);
}

/// <summary>Presentation wrapper for a single auto-reply rule in the panel list.</summary>
public sealed class AutoReplyRuleListItem(
    AutoReplyRule rule,
    string matchModeLabel,
    string metaSummary,
    string fullTooltip,
    bool canMoveUp,
    bool canMoveDown)
{
    public AutoReplyRule Rule { get; } = rule;

    public string Id => Rule.Id;

    public string Name => string.IsNullOrWhiteSpace(Rule.Name) ? Rule.MatchPattern : Rule.Name;

    public string MatchModeLabel { get; } = matchModeLabel;

    public string MatchPreview => Rule.MatchPattern;

    public string ReplyPreview => Rule.ReplyPayload;

    public string FormatBadge => Rule.ReplyFormat switch
    {
        PayloadFormat.Hex => "HEX",
        PayloadFormat.Mixed => "MIX",
        _ => "TXT",
    };

    public bool IsEnabled => Rule.IsEnabled;

    public double CardOpacity => Rule.IsEnabled ? 1.0 : 0.55;

    public string MetaSummary { get; } = metaSummary;

    public bool HasMetaSummary => !string.IsNullOrEmpty(MetaSummary);

    public string FullTooltip { get; } = fullTooltip;

    public bool CanMoveUp { get; } = canMoveUp;

    public bool CanMoveDown { get; } = canMoveDown;
}
