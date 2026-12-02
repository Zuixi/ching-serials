using System.Text;
using ChingSerials.App.Services;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Processing;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ChingSerials.App.Panels.QuickCommands;

public sealed class GroupFilterItem
{
    public required string? GroupId { get; init; }

    public required string Name { get; init; }

    public required int Count { get; init; }

    public required int DefaultDelayMs { get; init; }

    public bool IsAllGroups => GroupId is null;

    public string DisplayText => $"{Name} ({Count})";

    public override string ToString() => DisplayText;
}

public sealed partial class QuickCommandListItem : ObservableObject
{
    public required QuickCommand Command { get; init; }

    public required bool ShowGroupBadge { get; init; }

    public required string PayloadPreview { get; init; }

    public required string FormatBadge { get; init; }

    public required bool HasChecksum { get; init; }

    public required bool HasLineEnding { get; init; }

    public required string LineEndingBadge { get; init; }

    public required bool HasShortcut { get; init; }

    public required string ShortcutBadge { get; init; }

    public required string FullTooltip { get; init; }

    [ObservableProperty]
    public partial bool IsExecuting { get; set; }

    [ObservableProperty]
    public partial bool ShowDragHandle { get; set; }

    /// <summary>False while the interactive sequence runner locks manual TX.</summary>
    [ObservableProperty]
    public partial bool IsSendEnabled { get; set; } = true;
    [ObservableProperty]
    public partial bool IsHovered { get; set; }

    [ObservableProperty]
    public partial bool IsActionFocused { get; set; }

    partial void OnIsHoveredChanged(bool value) => OnPropertyChanged(nameof(ShowRowActions));

    partial void OnIsActionFocusedChanged(bool value) => OnPropertyChanged(nameof(ShowRowActions));

    /// <summary>
    /// Row actions (send / overflow) stay quiet until the row is hovered or keyboard-focused.
    /// </summary>
    public bool ShowRowActions => IsHovered || IsActionFocused;

    public string Name => Command.Name;

    public string GroupName => Command.GroupName;

    public string ChecksumBadge => HasChecksum ? "CRC" : string.Empty;
}

internal static class QuickCommandItemFactory
{
    public static QuickCommandListItem Create(
        QuickCommand cmd,
        bool showGroupBadge,
        bool showDragHandle,
        bool isExecuting,
        IChecksumRegistry checksumRegistry,
        ILocalizationService localization)
    {
        var hasLineEnding = cmd.Format != PayloadFormat.Hex && cmd.LineEnding != LineEndingKind.None;
        return new QuickCommandListItem
        {
            Command = cmd,
            ShowGroupBadge = showGroupBadge,
            ShowDragHandle = showDragHandle,
            IsExecuting = isExecuting,
            PayloadPreview = FormatPreview(cmd.Payload),
            FormatBadge = cmd.Format switch
            {
                PayloadFormat.Hex => "HEX",
                PayloadFormat.Mixed => "MIX",
                _ => "TXT",
            },
            HasChecksum = !string.IsNullOrWhiteSpace(cmd.ChecksumProviderId),
            HasLineEnding = hasLineEnding,
            LineEndingBadge = hasLineEnding
                ? cmd.LineEnding switch
                {
                    LineEndingKind.CrLf => "\\r\\n",
                    LineEndingKind.Lf => "\\n",
                    LineEndingKind.Cr => "\\r",
                    _ => string.Empty,
                }
                : string.Empty,
            HasShortcut = cmd.ShortcutSlot.HasValue,
            ShortcutBadge = cmd.ShortcutSlot is int slot ? $"Ctrl+{slot}" : string.Empty,
            FullTooltip = BuildTooltip(cmd, checksumRegistry, localization),
        };
    }

    private static string FormatPreview(string payload)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return string.Empty;
        }

        if (payload.IndexOfAny(['\r', '\n']) < 0)
        {
            return payload;
        }

        return payload
            .Replace("\r\n", "↵", StringComparison.Ordinal)
            .Replace("\n", "↵", StringComparison.Ordinal)
            .Replace("\r", "↵", StringComparison.Ordinal);
    }

    private static string BuildTooltip(
        QuickCommand cmd,
        IChecksumRegistry checksumRegistry,
        ILocalizationService localization)
    {
        var sb = new StringBuilder(cmd.Name.Length + cmd.Payload.Length + 48);
        sb.Append(cmd.Name);
        sb.Append(" [");
        sb.Append(cmd.GroupName);
        sb.AppendLine("]");
        sb.Append(cmd.Payload);

        var hasExtras = false;
        if (cmd.Format != PayloadFormat.Hex && cmd.LineEnding != LineEndingKind.None)
        {
            sb.AppendLine();
            sb.Append("EOL: ");
            sb.Append(cmd.LineEnding);
            hasExtras = true;
        }

        if (!string.IsNullOrWhiteSpace(cmd.ChecksumProviderId))
        {
            sb.Append(hasExtras ? " · " : Environment.NewLine);
            var provider = checksumRegistry.FindById(cmd.ChecksumProviderId);
            sb.Append(provider is not null
                ? localization.GetString(provider.DisplayNameKey)
                : cmd.ChecksumProviderId);
            hasExtras = true;
        }

        if (cmd.DelayAfterMs is int delay)
        {
            sb.Append(hasExtras ? " · " : Environment.NewLine);
            sb.Append(delay);
            sb.Append(" ms");
        }

        return sb.ToString();
    }
}
