using System.Globalization;
using System.Text;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Processing;

namespace ChingSerials.App.Panels.AutoReply;

public sealed partial class AutoReplyViewModel
{
    private void EvaluateDryRun()
    {
        DryRunMatches.Clear();
        HasDryRunError = false;

        if (string.IsNullOrEmpty(DryRunInput))
        {
            DryRunStatusText = _localization.GetString("AutoReply_DryRunPrompt");
            return;
        }

        byte[] sampleBytes;
        if (DryRunFormat == PayloadFormat.Hex)
        {
            var parsed = HexCodec.TryParse(DryRunInput);
            if (!parsed.IsSuccess)
            {
                HasDryRunError = true;
                DryRunStatusText = _localization.Format(parsed.ErrorCode ?? HexCodec.ErrorInvalidChar, (parsed.ErrorPosition ?? 0) + 1);
                return;
            }

            sampleBytes = parsed.Bytes;
        }
        else if (DryRunFormat == PayloadFormat.Mixed)
        {
            var parsed = MixedPayloadCodec.TryParse(DryRunInput, _workspace.DisplayOptions.Encoding);
            if (!parsed.IsSuccess)
            {
                HasDryRunError = true;
                DryRunStatusText = _localization.Format(parsed.ErrorCode ?? MixedPayloadCodec.ErrorInvalidEscape, (parsed.ErrorPosition ?? 0) + 1);
                return;
            }

            sampleBytes = parsed.Bytes;
        }
        else
        {
            sampleBytes = EncodingRegistry.GetEncoding(_workspace.DisplayOptions.Encoding).GetBytes(DryRunInput);
        }

        if (sampleBytes.Length == 0)
        {
            DryRunStatusText = _localization.GetString("AutoReply_DryRunPrompt");
            return;
        }

        var matches = AutoReplyMatcher.EvaluateDryRun(_store.GetAll(), sampleBytes, _checksumRegistry);
        for (var i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            var ruleName = string.IsNullOrWhiteSpace(m.Rule.Name) ? m.Rule.MatchPattern : m.Rule.Name;
            var checksumHex = m.ChecksumBytes.Length > 0 ? HexCodec.FormatHex(m.ChecksumBytes) : null;
            DryRunMatches.Add(new AutoReplyDryRunMatchItem(
                ruleName,
                _localization.Format("SendComposer_ByteCountFormat", m.ReplyBytes.Length),
                HexCodec.FormatHex(m.ReplyBytes),
                checksumHex));
        }

        DryRunStatusText = matches.Count == 0
            ? _localization.GetString("AutoReply_DryRunNoMatch")
            : _localization.Format("AutoReply_DryRunMatchCountFormat", matches.Count);
    }

    private string BuildMetaSummary(AutoReplyRule rule)
    {
        var parts = new List<string>(5);

        if (rule.DelayMs > 0)
        {
            parts.Add($"+{rule.DelayMs}ms");
        }

        if (rule.CooldownMs > 0)
        {
            var cd = rule.CooldownMs >= 1000 && rule.CooldownMs % 1000 == 0
                ? string.Create(CultureInfo.InvariantCulture, $"CD {rule.CooldownMs / 1000}s")
                : string.Create(CultureInfo.InvariantCulture, $"CD {rule.CooldownMs}ms");
            parts.Add(cd);
        }

        if (rule.MaxFires is int max)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"×{max}"));
        }

        if (rule.ReplyFormat != PayloadFormat.Hex && rule.ReplyLineEnding != LineEndingKind.None)
        {
            parts.Add(rule.ReplyLineEnding switch
            {
                LineEndingKind.Lf => "\\n",
                LineEndingKind.Cr => "\\r",
                LineEndingKind.CrLf => "\\r\\n",
                _ => string.Empty,
            });
        }

        if (!string.IsNullOrWhiteSpace(rule.ReplyChecksumProviderId))
        {
            var provider = _checksumRegistry.FindById(rule.ReplyChecksumProviderId);
            if (provider is not null && !provider.Id.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                parts.Add(_localization.GetString(provider.DisplayNameKey));
            }
        }

        return string.Join(" · ", parts);
    }

    private static string BuildTooltip(AutoReplyRule rule, string modeLabel, string meta)
    {
        var sb = new StringBuilder();
        var title = string.IsNullOrWhiteSpace(rule.Name) ? rule.MatchPattern : rule.Name;
        sb.Append(title).Append(" [").Append(modeLabel).Append(']');
        sb.AppendLine();
        sb.Append("RX: ").Append(rule.MatchPattern);
        sb.AppendLine();
        sb.Append("TX: ").Append(rule.ReplyPayload);
        if (!string.IsNullOrEmpty(meta))
        {
            sb.AppendLine();
            sb.Append(meta);
        }

        return sb.ToString();
    }

    private string LocalizedMatchMode(AutoReplyMatchMode mode) => _localization.GetString(mode switch
    {
        AutoReplyMatchMode.Contains => "AutoReply_MatchContains",
        AutoReplyMatchMode.Equals => "AutoReply_MatchEquals",
        AutoReplyMatchMode.StartsWith => "AutoReply_MatchStartsWith",
        AutoReplyMatchMode.Regex => "AutoReply_MatchRegex",
        AutoReplyMatchMode.HexPrefix => "AutoReply_MatchHexPrefix",
        _ => "AutoReply_MatchContains",
    });
}
