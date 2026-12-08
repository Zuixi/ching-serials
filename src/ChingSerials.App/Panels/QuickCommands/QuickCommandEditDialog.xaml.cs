using ChingSerials.App.Services;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Processing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Panels.QuickCommands;

public sealed partial class QuickCommandEditDialog : ContentDialog
{
    private const string CreateNewGroupSentinel = "__create_new_group__";

    private readonly IChecksumRegistry _checksumRegistry;
    private readonly ILocalizationService _localization;
    private readonly IReadOnlyList<QuickCommandGroup> _groups;
    private readonly TextEncodingKind _encoding;
    private readonly bool _isEditing;
    private string _defaultGroupName = string.Empty;
    private readonly bool _isInitializing;

    public QuickCommandEditDialog(
        QuickCommand? existing,
        IReadOnlyList<QuickCommandGroup> groups,
        IChecksumRegistry checksumRegistry,
        ILocalizationService localization,
        TextEncodingKind encoding,
        string? defaultGroupId = null,
        SendRequest? prefillDraft = null,
        LineEndingKind defaultLineEnding = LineEndingKind.Cr)
    {
        ArgumentNullException.ThrowIfNull(groups);
        ArgumentNullException.ThrowIfNull(checksumRegistry);
        ArgumentNullException.ThrowIfNull(localization);

        _groups = groups;
        _checksumRegistry = checksumRegistry;
        _localization = localization;
        _encoding = existing?.Encoding ?? prefillDraft?.Encoding ?? encoding;

        InitializeComponent();

        _isEditing = existing is not null;
        ApplyLocalizedText();

        _isInitializing = true;
        try
        {
            NameBox.Text = existing?.Name ?? SuggestAliasFromDraft(prefillDraft);

            var groupItems = new List<KeyValuePair<string, string>>(_groups.Count + 1);
            foreach (var group in _groups)
            {
                groupItems.Add(new KeyValuePair<string, string>(group.Id, group.Name));
            }

            groupItems.Add(new KeyValuePair<string, string>(
                CreateNewGroupSentinel,
                localization.GetString("QuickCommands_CreateNewGroupOption")));

            GroupCombo.ItemsSource = groupItems;

            var initialGroupId = existing?.GroupId
                ?? defaultGroupId
                ?? (_groups.Count > 0 ? _groups[0].Id : QuickCommandStore.DefaultGroupId);
            if (!groupItems.Any(g => g.Key.Equals(initialGroupId, StringComparison.OrdinalIgnoreCase)) && _groups.Count > 0)
            {
                initialGroupId = _groups[0].Id;
            }

            GroupCombo.SelectedValue = initialGroupId;

            FormatCombo.ItemsSource = new[]
            {
                new KeyValuePair<PayloadFormat, string>(PayloadFormat.Text, localization.GetString("QuickCommands_FormatText")),
                new KeyValuePair<PayloadFormat, string>(PayloadFormat.Hex, localization.GetString("QuickCommands_FormatHex")),
                new KeyValuePair<PayloadFormat, string>(PayloadFormat.Mixed, localization.GetString("QuickCommands_FormatMixed")),
            };
            FormatCombo.SelectedValue = existing?.Format ?? prefillDraft?.Format ?? PayloadFormat.Text;

            PayloadBox.Text = existing?.Payload ?? prefillDraft?.RawInput ?? string.Empty;
            EolCombo.ItemsSource = new[]
            {
                new KeyValuePair<LineEndingKind, string>(LineEndingKind.None, localization.GetString("SendComposer_LineEndingNone")),
                new KeyValuePair<LineEndingKind, string>(LineEndingKind.Lf, "\\n"),
                new KeyValuePair<LineEndingKind, string>(LineEndingKind.Cr, "\\r"),
                new KeyValuePair<LineEndingKind, string>(LineEndingKind.CrLf, "\\r\\n"),
            };
            EolCombo.SelectedValue = existing?.LineEnding ?? prefillDraft?.LineEnding ?? defaultLineEnding;

            ChecksumCombo.ItemsSource = checksumRegistry.All
                .Select(p => new KeyValuePair<string, string>(p.Id, localization.GetString(p.DisplayNameKey)))
                .ToArray();
            var initialChecksum = existing?.ChecksumProviderId ?? prefillDraft?.ChecksumProviderId;
            ChecksumCombo.SelectedValue = string.IsNullOrWhiteSpace(initialChecksum)
                ? "none"
                : initialChecksum;

            var shortcutItems = new List<KeyValuePair<int, string>>(10)
            {
                new(0, localization.GetString("QuickCommands_ShortcutNone")),
            };
            for (var i = 1; i <= 9; i++)
            {
                shortcutItems.Add(new KeyValuePair<int, string>(i, $"Ctrl+{i}"));
            }

            ShortcutCombo.ItemsSource = shortcutItems;
            ShortcutCombo.SelectedValue = existing?.ShortcutSlot ?? 0;

            DelayAfterBox.Value = existing?.DelayAfterMs is int delay ? delay : double.NaN;
        }
        finally
        {
            _isInitializing = false;
        }

        Opened += OnDialogOpened;
        _localization.LanguageChanged += OnLanguageChanged;
        Closed += OnDialogClosed;
        UpdateValidationAndPreview();
    }

    // Combo item labels are rebuilt when the dialog reopens; scalar chrome hot-swaps while it is open.
    private void ApplyLocalizedText()
    {
        _defaultGroupName = _localization.GetString("QuickCommands_DefaultGroup");
        Title = _isEditing
            ? _localization.GetString("QuickCommands_DialogEditTitle")
            : _localization.GetString("QuickCommands_DialogAddTitle");
        PrimaryButtonText = _localization.GetString("Dialog_Save");
        CloseButtonText = _localization.GetString("Dialog_Cancel");
        NameBox.Header = _localization.GetString("QuickCommands_NameLabel");
        NameBox.PlaceholderText = _localization.GetString("QuickCommands_NamePlaceholder");
        GroupCombo.Header = _localization.GetString("QuickCommands_GroupLabel");
        NewGroupNameBox.Header = _localization.GetString("QuickCommands_NewGroupNameLabel");
        NewGroupNameBox.PlaceholderText = _localization.GetString("QuickCommands_NewGroupPlaceholder");
        FormatCombo.Header = _localization.GetString("QuickCommands_FormatLabel");
        PayloadBox.Header = _localization.GetString("QuickCommands_PayloadLabel");
        MixedHintText.Text = _localization.GetString("QuickCommands_MixedEscapeHint");
        EolCombo.Header = _localization.GetString("QuickCommands_LineEndingLabel");
        ChecksumCombo.Header = _localization.GetString("QuickCommands_ChecksumLabel");
        ShortcutCombo.Header = _localization.GetString("QuickCommands_ShortcutLabel");
        DelayAfterBox.Header = _localization.GetString("QuickCommands_DelayAfterLabel");
        DelayAfterBox.PlaceholderText = _localization.GetString("QuickCommands_DelayInheritPlaceholder");
    }

    private void OnLanguageChanged(object? sender, string language) => ApplyLocalizedText();

    private void OnDialogClosed(ContentDialog sender, ContentDialogClosedEventArgs args) =>
        _localization.LanguageChanged -= OnLanguageChanged;

    private void OnDialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        NameBox.Focus(FocusState.Programmatic);
        NameBox.SelectAll();
    }

    public QuickCommand BuildCommand(QuickCommand? existing, TextEncodingKind fallbackEncoding)
    {
        var checksumId = ChecksumCombo.SelectedValue as string;
        if (string.Equals(checksumId, "none", StringComparison.OrdinalIgnoreCase))
        {
            checksumId = null;
        }

        var format = FormatCombo.SelectedValue is PayloadFormat fmt ? fmt : PayloadFormat.Text;
        var slotValue = ShortcutCombo.SelectedValue is int s && s is >= 1 and <= 9 ? s : (int?)null;
        var payloadText = PayloadBox.Text ?? string.Empty;

        string? groupId = null;
        string groupName = _defaultGroupName;
        var selectedGroupKey = GroupCombo.SelectedValue as string;
        if (string.Equals(selectedGroupKey, CreateNewGroupSentinel, StringComparison.Ordinal))
        {
            var newName = NewGroupNameBox.Text?.Trim();
            groupName = string.IsNullOrWhiteSpace(newName) ? _defaultGroupName : newName;
            groupId = null;
        }
        else if (!string.IsNullOrWhiteSpace(selectedGroupKey))
        {
            var match = _groups.FirstOrDefault(g => g.Id.Equals(selectedGroupKey, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                groupId = match.Id;
                groupName = match.Name;
            }
        }

        int? delayAfterMs = double.IsNaN(DelayAfterBox.Value)
            ? null
            : Math.Clamp((int)Math.Round(DelayAfterBox.Value), QuickCommandStore.MinDelayMs, QuickCommandStore.MaxDelayMs);

        return new QuickCommand(
            Id: existing?.Id ?? Guid.NewGuid().ToString("N"),
            Name: string.IsNullOrWhiteSpace(NameBox.Text) ? BuildDefaultAlias(payloadText) : NameBox.Text.Trim(),
            Payload: payloadText,
            Format: format,
            Encoding: existing?.Encoding ?? fallbackEncoding,
            LineEnding: format == PayloadFormat.Hex
                ? LineEndingKind.None
                : (EolCombo.SelectedValue is LineEndingKind eol ? eol : LineEndingKind.None),
            ChecksumProviderId: checksumId,
            GroupName: groupName,
            Order: existing?.Order ?? 0,
            ShortcutSlot: slotValue,
            GroupId: groupId,
            DelayAfterMs: delayAfterMs);
    }

    private void OnGroupComboSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var isNew = string.Equals(GroupCombo.SelectedValue as string, CreateNewGroupSentinel, StringComparison.Ordinal);
        NewGroupNameBox.Visibility = isNew ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnPayloadTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isInitializing)
        {
            UpdateValidationAndPreview();
        }
    }

    private void OnPayloadAffectingOptionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitializing)
        {
            UpdateValidationAndPreview();
        }
    }

    private void UpdateValidationAndPreview()
    {
        var format = FormatCombo.SelectedValue is PayloadFormat fmt ? fmt : PayloadFormat.Text;
        EolCombo.IsEnabled = format != PayloadFormat.Hex;
        MixedHintText.Visibility = format == PayloadFormat.Mixed ? Visibility.Visible : Visibility.Collapsed;

        var raw = PayloadBox.Text ?? string.Empty;
        if (string.IsNullOrEmpty(raw))
        {
            ValidationErrorText.Visibility = Visibility.Collapsed;
            PayloadPreviewText.Text = _localization.Format("SendComposer_ByteCountFormat", 0);
            IsPrimaryButtonEnabled = false;
            return;
        }

        byte[] baseBytes;
        if (format == PayloadFormat.Hex)
        {
            var parsed = HexCodec.TryParse(raw);
            if (!parsed.IsSuccess)
            {
                ShowValidationError(parsed.ErrorCode ?? HexCodec.ErrorInvalidChar, (parsed.ErrorPosition ?? 0) + 1);
                return;
            }

            baseBytes = parsed.Bytes;
        }
        else if (format == PayloadFormat.Mixed)
        {
            var parsed = MixedPayloadCodec.TryParse(raw, _encoding);
            if (!parsed.IsSuccess)
            {
                ShowValidationError(parsed.ErrorCode ?? MixedPayloadCodec.ErrorInvalidEscape, (parsed.ErrorPosition ?? 0) + 1);
                return;
            }

            baseBytes = parsed.Bytes;
        }
        else
        {
            baseBytes = EncodingRegistry.GetEncoding(_encoding).GetBytes(raw);
        }

        var eol = format == PayloadFormat.Hex
            ? LineEndingKind.None
            : (EolCombo.SelectedValue is LineEndingKind kind ? kind : LineEndingKind.None);
        var withEol = LineEndingHelper.Append(baseBytes, eol);

        var totalBytes = withEol.Length;
        string? checksumHex = null;
        var checksumId = ChecksumCombo.SelectedValue as string;
        if (!string.IsNullOrWhiteSpace(checksumId) && !checksumId.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            var provider = _checksumRegistry.FindById(checksumId);
            if (provider is not null)
            {
                var checksumBytes = provider.Compute(withEol);
                totalBytes += checksumBytes.Length;
                if (!checksumBytes.IsEmpty)
                {
                    checksumHex = HexCodec.FormatHex(checksumBytes.Span);
                }
            }
        }

        ValidationErrorText.Visibility = Visibility.Collapsed;
        PayloadPreviewText.Text = checksumHex is null
            ? _localization.Format("SendComposer_ByteCountFormat", totalBytes)
            : _localization.Format("QuickCommands_ByteCountWithCrcFormat", totalBytes, checksumHex);
        IsPrimaryButtonEnabled = true;
    }

    private void ShowValidationError(string errorKey, int positionOneBased)
    {
        ValidationErrorText.Text = _localization.Format(errorKey, positionOneBased);
        ValidationErrorText.Visibility = Visibility.Visible;
        PayloadPreviewText.Text = string.Empty;
        IsPrimaryButtonEnabled = false;
    }

    private static string SuggestAliasFromDraft(SendRequest? draft) =>
        draft is null || string.IsNullOrWhiteSpace(draft.RawInput)
            ? string.Empty
            : BuildDefaultAlias(draft.RawInput);

    private static string BuildDefaultAlias(string payload)
    {
        var trimmed = payload.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return trimmed.Length <= 24 ? trimmed : $"{trimmed[..24]}...";
    }
}
