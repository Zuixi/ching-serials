using ChingSerials.App.Services;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Processing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Panels.AutoReply;

/// <summary>
/// Editor for a single <see cref="AutoReplyRule"/> with live field adaptation, byte/checksum preview,
/// and strict validation so an invalid rule can never be saved.
/// </summary>
public sealed partial class AutoReplyRuleEditDialog : ContentDialog
{
    private readonly IChecksumRegistry _checksumRegistry;
    private readonly ILocalizationService _localization;
    private readonly AutoReplyRule? _existing;
    private readonly bool _isInitializing;

    public AutoReplyRuleEditDialog(
        AutoReplyRule? existing,
        IChecksumRegistry checksumRegistry,
        ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(checksumRegistry);
        ArgumentNullException.ThrowIfNull(localization);

        _checksumRegistry = checksumRegistry;
        _localization = localization;
        _existing = existing;

        InitializeComponent();

        ApplyLocalizedText();

        _isInitializing = true;
        try
        {
            NameBox.Text = existing?.Name ?? string.Empty;

            MatchModeCombo.ItemsSource = new[]
            {
                new KeyValuePair<AutoReplyMatchMode, string>(AutoReplyMatchMode.Contains, localization.GetString("AutoReply_MatchContains")),
                new KeyValuePair<AutoReplyMatchMode, string>(AutoReplyMatchMode.Equals, localization.GetString("AutoReply_MatchEquals")),
                new KeyValuePair<AutoReplyMatchMode, string>(AutoReplyMatchMode.StartsWith, localization.GetString("AutoReply_MatchStartsWith")),
                new KeyValuePair<AutoReplyMatchMode, string>(AutoReplyMatchMode.Regex, localization.GetString("AutoReply_MatchRegex")),
                new KeyValuePair<AutoReplyMatchMode, string>(AutoReplyMatchMode.HexPrefix, localization.GetString("AutoReply_MatchHexPrefix")),
            };
            MatchModeCombo.SelectedValue = existing?.MatchMode ?? AutoReplyMatchMode.Contains;

            MatchEncodingCombo.ItemsSource = EncodingOptions();
            MatchEncodingCombo.SelectedValue = existing?.MatchEncoding ?? TextEncodingKind.Utf8;

            MatchPatternBox.Text = existing?.MatchPattern ?? string.Empty;

            CaseSensitiveCheck.IsChecked = existing?.CaseSensitive ?? false;

            ReplyFormatCombo.ItemsSource = new[]
            {
                new KeyValuePair<PayloadFormat, string>(PayloadFormat.Text, localization.GetString("QuickCommands_FormatText")),
                new KeyValuePair<PayloadFormat, string>(PayloadFormat.Hex, localization.GetString("QuickCommands_FormatHex")),
                new KeyValuePair<PayloadFormat, string>(PayloadFormat.Mixed, localization.GetString("QuickCommands_FormatMixed")),
            };
            ReplyFormatCombo.SelectedValue = existing?.ReplyFormat ?? PayloadFormat.Text;

            ReplyEncodingCombo.ItemsSource = EncodingOptions();
            ReplyEncodingCombo.SelectedValue = existing?.ReplyEncoding ?? TextEncodingKind.Utf8;

            ReplyPayloadBox.Text = existing?.ReplyPayload ?? string.Empty;
            ReplyLineEndingCombo.ItemsSource = new[]
            {
                new KeyValuePair<LineEndingKind, string>(LineEndingKind.None, localization.GetString("SendComposer_LineEndingNone")),
                new KeyValuePair<LineEndingKind, string>(LineEndingKind.Lf, "\\n"),
                new KeyValuePair<LineEndingKind, string>(LineEndingKind.Cr, "\\r"),
                new KeyValuePair<LineEndingKind, string>(LineEndingKind.CrLf, "\\r\\n"),
            };
            ReplyLineEndingCombo.SelectedValue = existing?.ReplyLineEnding ?? LineEndingKind.None;

            ReplyChecksumCombo.ItemsSource = checksumRegistry.All
                .Select(p => new KeyValuePair<string, string>(p.Id, localization.GetString(p.DisplayNameKey)))
                .ToArray();
            ReplyChecksumCombo.SelectedValue = string.IsNullOrWhiteSpace(existing?.ReplyChecksumProviderId)
                ? "none"
                : existing.ReplyChecksumProviderId;

            DelayBox.Value = existing?.DelayMs ?? 0;

            CooldownBox.Value = existing?.CooldownMs ?? 1000;

            MaxFiresBox.Value = existing?.MaxFires ?? 0;

            RuleEnabledCheck.IsChecked = existing?.IsEnabled ?? true;
        }
        finally
        {
            _isInitializing = false;
        }

        Opened += OnDialogOpened;
        _localization.LanguageChanged += OnLanguageChanged;
        Closed += OnDialogClosed;
        UpdateAdaptiveFieldStates();
        UpdateValidationAndPreview(showMissingInputErrors: false);
    }

    // Combo item labels are rebuilt when the dialog reopens; scalar chrome hot-swaps while it is open.
    private void ApplyLocalizedText()
    {
        Title = _localization.GetString(_existing is null ? "AutoReply_DialogAddTitle" : "AutoReply_DialogEditTitle");
        PrimaryButtonText = _localization.GetString("Dialog_Save");
        CloseButtonText = _localization.GetString("Dialog_Cancel");
        NameBox.Header = _localization.GetString("AutoReply_NameLabel");
        NameBox.PlaceholderText = _localization.GetString("AutoReply_NamePlaceholder");
        MatchModeCombo.Header = _localization.GetString("AutoReply_MatchModeLabel");
        MatchEncodingCombo.Header = _localization.GetString("AutoReply_MatchEncodingLabel");
        MatchPatternBox.Header = _localization.GetString("AutoReply_MatchPatternLabel");
        MatchPatternBox.PlaceholderText = _localization.GetString("AutoReply_MatchPatternPlaceholder");
        CaseSensitiveCheck.Content = _localization.GetString("AutoReply_CaseSensitiveLabel");
        ReplyFormatCombo.Header = _localization.GetString("AutoReply_ReplyFormatLabel");
        ReplyEncodingCombo.Header = _localization.GetString("AutoReply_ReplyEncodingLabel");
        ReplyPayloadBox.Header = _localization.GetString("AutoReply_ReplyPayloadLabel");
        ReplyPayloadBox.PlaceholderText = _localization.GetString("AutoReply_ReplyPayloadPlaceholder");
        MixedHintText.Text = _localization.GetString("QuickCommands_MixedEscapeHint");
        ReplyLineEndingCombo.Header = _localization.GetString("AutoReply_ReplyLineEndingLabel");
        ReplyChecksumCombo.Header = _localization.GetString("AutoReply_ReplyChecksumLabel");
        DelayBox.Header = _localization.GetString("AutoReply_DelayShortLabel");
        CooldownBox.Header = _localization.GetString("AutoReply_CooldownShortLabel");
        MaxFiresBox.Header = _localization.GetString("AutoReply_MaxFiresShortLabel");
        RuleEnabledCheck.Content = _localization.GetString("AutoReply_RuleEnabledLabel");
    }

    private void OnLanguageChanged(object? sender, string language) => ApplyLocalizedText();

    private void OnDialogClosed(ContentDialog sender, ContentDialogClosedEventArgs args) =>
        _localization.LanguageChanged -= OnLanguageChanged;

    /// <summary>The saved rule, populated only after a successful validation.</summary>
    public AutoReplyRule? Result { get; private set; }

    private static KeyValuePair<TextEncodingKind, string>[] EncodingOptions() =>
    [
        new(TextEncodingKind.Utf8, "UTF-8"),
        new(TextEncodingKind.Gbk, "GBK"),
        new(TextEncodingKind.Gb18030, "GB18030"),
        new(TextEncodingKind.Ascii, "ASCII"),
    ];

    private void OnDialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        NameBox.Focus(FocusState.Programmatic);
        NameBox.SelectAll();
    }

    private void OnRuleInputChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        UpdateAdaptiveFieldStates();
        UpdateValidationAndPreview(showMissingInputErrors: false);
    }

    private void OnTextInputChanged(object sender, TextChangedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        UpdateValidationAndPreview(showMissingInputErrors: false);
    }

    private void OnNumberInputChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_isInitializing)
        {
            return;
        }

        UpdateValidationAndPreview(showMissingInputErrors: false);
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var rule = BuildRule();
        var validation = AutoReplyMatcher.Validate(rule, _checksumRegistry);

        if (!validation.IsValid)
        {
            args.Cancel = true;
            ShowValidationError(validation);
            return;
        }

        Result = rule;
    }

    private void UpdateAdaptiveFieldStates()
    {
        var matchMode = MatchModeCombo.SelectedValue is AutoReplyMatchMode mode ? mode : AutoReplyMatchMode.Contains;
        var isHexMatch = matchMode == AutoReplyMatchMode.HexPrefix;
        MatchEncodingCombo.IsEnabled = !isHexMatch;
        CaseSensitiveCheck.IsEnabled = !isHexMatch;

        var replyFormat = ReplyFormatCombo.SelectedValue is PayloadFormat fmt ? fmt : PayloadFormat.Text;
        var isHexReply = replyFormat == PayloadFormat.Hex;
        ReplyEncodingCombo.IsEnabled = !isHexReply;
        ReplyLineEndingCombo.IsEnabled = !isHexReply;
        MixedHintText.Visibility = replyFormat == PayloadFormat.Mixed ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateValidationAndPreview(bool showMissingInputErrors)
    {
        var rule = BuildRule();
        var validation = AutoReplyMatcher.Validate(rule, _checksumRegistry);

        if (!validation.IsValid)
        {
            PreviewText.Visibility = Visibility.Collapsed;

            var isOnlyMissingRequired = validation.ErrorKey is "AutoReply_ErrorPatternRequired" or "AutoReply_ErrorReplyRequired"
                && (string.IsNullOrWhiteSpace(rule.MatchPattern) || string.IsNullOrEmpty(rule.ReplyPayload));

            if (showMissingInputErrors || !isOnlyMissingRequired)
            {
                ShowValidationError(validation);
            }
            else
            {
                ErrorText.Visibility = Visibility.Collapsed;
            }

            return;
        }

        ErrorText.Visibility = Visibility.Collapsed;
        UpdateReplyPreview(rule);
    }

    private void UpdateReplyPreview(AutoReplyRule rule)
    {
        byte[] baseBytes;
        if (rule.ReplyFormat == PayloadFormat.Hex)
        {
            var parsed = HexCodec.TryParse(rule.ReplyPayload);
            if (!parsed.IsSuccess)
            {
                PreviewText.Visibility = Visibility.Collapsed;
                return;
            }

            baseBytes = parsed.Bytes;
        }
        else if (rule.ReplyFormat == PayloadFormat.Mixed)
        {
            var parsed = MixedPayloadCodec.TryParse(rule.ReplyPayload, rule.ReplyEncoding);
            if (!parsed.IsSuccess)
            {
                PreviewText.Visibility = Visibility.Collapsed;
                return;
            }

            baseBytes = parsed.Bytes;
        }
        else
        {
            baseBytes = EncodingRegistry.GetEncoding(rule.ReplyEncoding).GetBytes(rule.ReplyPayload);
        }

        var effectiveEol = rule.ReplyFormat == PayloadFormat.Hex ? LineEndingKind.None : rule.ReplyLineEnding;
        var withEol = LineEndingHelper.Append(baseBytes, effectiveEol);

        if (!string.IsNullOrWhiteSpace(rule.ReplyChecksumProviderId))
        {
            var provider = _checksumRegistry.FindById(rule.ReplyChecksumProviderId);
            if (provider is not null && !provider.Id.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                var checksum = provider.Compute(withEol);
                if (!checksum.IsEmpty)
                {
                    PreviewText.Text = _localization.Format(
                        "AutoReply_PreviewBytesWithCrcFormat",
                        withEol.Length + checksum.Length,
                        _localization.GetString(provider.DisplayNameKey),
                        HexCodec.FormatHex(checksum.Span));
                    PreviewText.Visibility = Visibility.Visible;
                    return;
                }
            }
        }

        PreviewText.Text = _localization.Format("AutoReply_PreviewBytesFormat", withEol.Length);
        PreviewText.Visibility = Visibility.Visible;
    }

    private void ShowValidationError(AutoReplyValidationResult validation)
    {
        ErrorText.Text = FormatValidationError(validation);
        ErrorText.Visibility = Visibility.Visible;
    }

    private string FormatValidationError(AutoReplyValidationResult validation)
    {
        if (string.IsNullOrEmpty(validation.ErrorKey))
        {
            return _localization.GetString("AutoReply_ErrorGeneric");
        }

        return validation.ErrorPosition is int pos
            ? _localization.Format(validation.ErrorKey, pos)
            : _localization.GetString(validation.ErrorKey);
    }

    private AutoReplyRule BuildRule()
    {
        var checksumId = ReplyChecksumCombo.SelectedValue as string;
        if (string.Equals(checksumId, "none", StringComparison.OrdinalIgnoreCase))
        {
            checksumId = null;
        }

        var delay = ToInt(DelayBox.Value);
        var cooldown = ToInt(CooldownBox.Value);
        var maxFires = ToInt(MaxFiresBox.Value);

        return new AutoReplyRule(
            Id: _existing?.Id ?? Guid.NewGuid().ToString("N"),
            Name: NameBox.Text?.Trim() ?? string.Empty,
            MatchPattern: MatchPatternBox.Text ?? string.Empty,
            MatchMode: MatchModeCombo.SelectedValue is AutoReplyMatchMode mode ? mode : AutoReplyMatchMode.Contains,
            CaseSensitive: CaseSensitiveCheck.IsChecked == true,
            MatchEncoding: MatchEncodingCombo.SelectedValue is TextEncodingKind me ? me : TextEncodingKind.Utf8,
            ReplyPayload: ReplyPayloadBox.Text ?? string.Empty,
            ReplyFormat: ReplyFormatCombo.SelectedValue is PayloadFormat fmt ? fmt : PayloadFormat.Text,
            ReplyEncoding: ReplyEncodingCombo.SelectedValue is TextEncodingKind re ? re : TextEncodingKind.Utf8,
            ReplyLineEnding: ReplyLineEndingCombo.SelectedValue is LineEndingKind eol ? eol : LineEndingKind.None,
            ReplyChecksumProviderId: checksumId,
            DelayMs: delay,
            CooldownMs: cooldown,
            MaxFires: maxFires > 0 ? maxFires : null,
            IsEnabled: RuleEnabledCheck.IsChecked == true);
    }

    private static int ToInt(double value) =>
        double.IsNaN(value) ? 0 : (int)Math.Round(Math.Clamp(value, 0, int.MaxValue));
}
