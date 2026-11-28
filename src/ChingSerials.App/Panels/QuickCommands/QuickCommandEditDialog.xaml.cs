using ChingSerials.App.Services;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Processing;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Panels.QuickCommands;

public sealed partial class QuickCommandEditDialog : ContentDialog
{
    private readonly string _defaultGroupName;

    public QuickCommandEditDialog(
        QuickCommand? existing,
        IChecksumRegistry checksumRegistry,
        ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(checksumRegistry);
        ArgumentNullException.ThrowIfNull(localization);

        InitializeComponent();

        _defaultGroupName = localization.GetString("QuickCommands_DefaultGroup");

        Title = existing is null
            ? localization.GetString("QuickCommands_DialogAddTitle")
            : localization.GetString("QuickCommands_DialogEditTitle");
        PrimaryButtonText = localization.GetString("Dialog_Save");
        CloseButtonText = localization.GetString("Dialog_Cancel");

        NameBox.Header = localization.GetString("QuickCommands_NameLabel");
        NameBox.Text = existing?.Name ?? string.Empty;

        GroupBox.Header = localization.GetString("QuickCommands_GroupLabel");
        GroupBox.Text = existing?.GroupName ?? _defaultGroupName;

        FormatCombo.Header = localization.GetString("QuickCommands_FormatLabel");
        FormatCombo.ItemsSource = new[] { PayloadFormat.Text, PayloadFormat.Hex };
        FormatCombo.SelectedItem = existing?.Format ?? PayloadFormat.Text;

        PayloadBox.Header = localization.GetString("QuickCommands_PayloadLabel");
        PayloadBox.Text = existing?.Payload ?? string.Empty;

        EolCombo.Header = localization.GetString("QuickCommands_LineEndingLabel");
        EolCombo.ItemsSource = new[]
        {
            new KeyValuePair<LineEndingKind, string>(LineEndingKind.None, localization.GetString("SendComposer_LineEndingNone")),
            new KeyValuePair<LineEndingKind, string>(LineEndingKind.Lf, "\\n"),
            new KeyValuePair<LineEndingKind, string>(LineEndingKind.Cr, "\\r"),
            new KeyValuePair<LineEndingKind, string>(LineEndingKind.CrLf, "\\r\\n"),
        };
        EolCombo.SelectedValue = existing?.LineEnding ?? LineEndingKind.CrLf;

        ChecksumCombo.Header = localization.GetString("QuickCommands_ChecksumLabel");
        ChecksumCombo.ItemsSource = checksumRegistry.All
            .Select(p => new KeyValuePair<string, string>(p.Id, localization.GetString(p.DisplayNameKey)))
            .ToArray();
        ChecksumCombo.SelectedValue = string.IsNullOrWhiteSpace(existing?.ChecksumProviderId)
            ? "none"
            : existing.ChecksumProviderId;

        var shortcutItems = new List<KeyValuePair<int, string>>(10)
        {
            new(0, localization.GetString("QuickCommands_ShortcutNone")),
        };
        for (var i = 1; i <= 9; i++)
        {
            shortcutItems.Add(new KeyValuePair<int, string>(i, $"Ctrl+{i}"));
        }

        ShortcutCombo.Header = localization.GetString("QuickCommands_ShortcutLabel");
        ShortcutCombo.ItemsSource = shortcutItems;
        ShortcutCombo.SelectedValue = existing?.ShortcutSlot ?? 0;
    }

    public QuickCommand BuildCommand(QuickCommand? existing, TextEncodingKind encoding)
    {
        var checksumId = ChecksumCombo.SelectedValue as string;
        if (string.Equals(checksumId, "none", StringComparison.OrdinalIgnoreCase))
        {
            checksumId = null;
        }

        var slotValue = ShortcutCombo.SelectedValue is int s && s is >= 1 and <= 9 ? s : (int?)null;
        var payloadText = PayloadBox.Text ?? string.Empty;
        return new QuickCommand(
            Id: existing?.Id ?? Guid.NewGuid().ToString("N"),
            Name: string.IsNullOrWhiteSpace(NameBox.Text) ? payloadText : NameBox.Text.Trim(),
            Payload: payloadText,
            Format: FormatCombo.SelectedItem is PayloadFormat fmt ? fmt : PayloadFormat.Text,
            Encoding: encoding,
            LineEnding: EolCombo.SelectedValue is LineEndingKind eol ? eol : LineEndingKind.None,
            ChecksumProviderId: checksumId,
            GroupName: string.IsNullOrWhiteSpace(GroupBox.Text) ? _defaultGroupName : GroupBox.Text.Trim(),
            Order: existing?.Order ?? 0,
            ShortcutSlot: slotValue);
    }
}
