using System.Text.RegularExpressions;
using ChingSerials.App.Services;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Processing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Panels.SequenceRunner;

/// <summary>
/// Editor for a single interactive sequence step: TX payload (Text/Hex/Mixed + EOL + checksum)
/// with a live byte preview and a toggleable expected-RX assertion section.
/// </summary>
public sealed partial class SequenceStepEditDialog : ContentDialog
{
    private static readonly TimeSpan _regexValidationTimeout = TimeSpan.FromMilliseconds(100);

    private readonly IChecksumRegistry _checksumRegistry;
    private readonly ILocalizationService _localization;
    private readonly SequenceStep? _existing;
    private readonly bool _isInitializing;

    public SequenceStepEditDialog(
        SequenceStep? existing,
        IChecksumRegistry checksumRegistry,
        ILocalizationService localization,
        TextEncodingKind defaultEncoding,
        LineEndingKind defaultLineEnding = LineEndingKind.Cr)
    {
        ArgumentNullException.ThrowIfNull(checksumRegistry);
        ArgumentNullException.ThrowIfNull(localization);

        _checksumRegistry = checksumRegistry;
        _localization = localization;
        _existing = existing;

        InitializeComponent();

        _isInitializing = true;
        try
        {
            Title = localization.GetString(existing is null ? "SequenceStep_DialogAddTitle" : "SequenceStep_DialogEditTitle");
            PrimaryButtonText = localization.GetString("Dialog_Save");
            CloseButtonText = localization.GetString("Dialog_Cancel");

            NameBox.Header = localization.GetString("SequenceStep_NameLabel");
            NameBox.PlaceholderText = localization.GetString("SequenceStep_NamePlaceholder");
            NameBox.Text = existing?.Name ?? string.Empty;

            FormatCombo.Header = localization.GetString("SequenceStep_FormatLabel");
            FormatCombo.ItemsSource = new[]
            {
                new KeyValuePair<PayloadFormat, string>(PayloadFormat.Text, localization.GetString("QuickCommands_FormatText")),
                new KeyValuePair<PayloadFormat, string>(PayloadFormat.Hex, localization.GetString("QuickCommands_FormatHex")),
                new KeyValuePair<PayloadFormat, string>(PayloadFormat.Mixed, localization.GetString("QuickCommands_FormatMixed")),
            };
            FormatCombo.SelectedValue = existing?.Format ?? PayloadFormat.Text;

            EncodingCombo.Header = localization.GetString("SequenceStep_EncodingLabel");
            EncodingCombo.ItemsSource = EncodingOptions();
            EncodingCombo.SelectedValue = existing?.Encoding ?? defaultEncoding;

            PayloadBox.Header = localization.GetString("SequenceStep_PayloadLabel");
            PayloadBox.PlaceholderText = localization.GetString("SequenceStep_PayloadPlaceholder");
            PayloadBox.Text = existing?.Payload ?? string.Empty;
            MixedHintText.Text = localization.GetString("QuickCommands_MixedEscapeHint");

            LineEndingCombo.Header = localization.GetString("SequenceStep_LineEndingLabel");
            LineEndingCombo.ItemsSource = new[]
            {
                new KeyValuePair<LineEndingKind, string>(LineEndingKind.None, localization.GetString("SendComposer_LineEndingNone")),
                new KeyValuePair<LineEndingKind, string>(LineEndingKind.Lf, "\\n"),
                new KeyValuePair<LineEndingKind, string>(LineEndingKind.Cr, "\\r"),
                new KeyValuePair<LineEndingKind, string>(LineEndingKind.CrLf, "\\r\\n"),
            };
            LineEndingCombo.SelectedValue = existing?.LineEnding ?? defaultLineEnding;

            ChecksumCombo.Header = localization.GetString("SequenceStep_ChecksumLabel");
            ChecksumCombo.ItemsSource = checksumRegistry.All
                .Select(provider => new KeyValuePair<string, string>(provider.Id, localization.GetString(provider.DisplayNameKey)))
                .ToArray();
            ChecksumCombo.SelectedValue = string.IsNullOrWhiteSpace(existing?.ChecksumProviderId)
                ? "none"
                : existing.ChecksumProviderId;

            DelayAfterBox.Header = localization.GetString("SequenceStep_DelayAfterLabel");
            DelayAfterBox.Value = existing?.DelayAfterMs ?? 100;

            StepEnabledCheck.Content = localization.GetString("SequenceStep_StepEnabledLabel");
            StepEnabledCheck.IsChecked = existing?.IsEnabled ?? true;

            ExpectCheck.Content = localization.GetString("SequenceStep_ExpectToggle");
            ExpectCheck.IsChecked = existing?.Expectation is not null;

            MatchModeCombo.Header = localization.GetString("SequenceStep_ExpectModeLabel");
            MatchModeCombo.ItemsSource = new[]
            {
                new KeyValuePair<AutoReplyMatchMode, string>(AutoReplyMatchMode.Contains, localization.GetString("AutoReply_MatchContains")),
                new KeyValuePair<AutoReplyMatchMode, string>(AutoReplyMatchMode.Equals, localization.GetString("AutoReply_MatchEquals")),
                new KeyValuePair<AutoReplyMatchMode, string>(AutoReplyMatchMode.StartsWith, localization.GetString("AutoReply_MatchStartsWith")),
                new KeyValuePair<AutoReplyMatchMode, string>(AutoReplyMatchMode.Regex, localization.GetString("AutoReply_MatchRegex")),
                new KeyValuePair<AutoReplyMatchMode, string>(AutoReplyMatchMode.HexPrefix, localization.GetString("AutoReply_MatchHexPrefix")),
            };
            MatchModeCombo.SelectedValue = existing?.Expectation?.MatchMode ?? AutoReplyMatchMode.Contains;

            MatchEncodingCombo.Header = localization.GetString("SequenceStep_ExpectEncodingLabel");
            MatchEncodingCombo.ItemsSource = EncodingOptions();
            MatchEncodingCombo.SelectedValue = existing?.Expectation?.MatchEncoding ?? defaultEncoding;

            MatchPatternBox.Header = localization.GetString("SequenceStep_ExpectPatternLabel");
            MatchPatternBox.PlaceholderText = localization.GetString("SequenceStep_ExpectPatternPlaceholder");
            MatchPatternBox.Text = existing?.Expectation?.MatchPattern ?? string.Empty;

            CaseSensitiveCheck.Content = localization.GetString("SequenceStep_CaseSensitiveLabel");
            CaseSensitiveCheck.IsChecked = existing?.Expectation?.CaseSensitive ?? false;

            TimeoutBox.Header = localization.GetString("SequenceStep_TimeoutLabel");
            TimeoutBox.Value = existing?.Expectation?.TimeoutMs ?? 1000;

            OnFailureCombo.Header = localization.GetString("SequenceStep_OnFailureLabel");
            OnFailureCombo.ItemsSource = new[]
            {
                new KeyValuePair<SequenceFailurePolicy, string>(SequenceFailurePolicy.Stop, localization.GetString("SequenceStep_FailureStop")),
                new KeyValuePair<SequenceFailurePolicy, string>(SequenceFailurePolicy.RetryThenStop, localization.GetString("SequenceStep_FailureRetryThenStop")),
                new KeyValuePair<SequenceFailurePolicy, string>(SequenceFailurePolicy.Continue, localization.GetString("SequenceStep_FailureContinue")),
            };
            OnFailureCombo.SelectedValue = existing?.OnFailure ?? SequenceFailurePolicy.Stop;

            MaxRetriesBox.Header = localization.GetString("SequenceStep_MaxRetriesLabel");
            MaxRetriesBox.Value = existing?.MaxRetries ?? 0;

            RetryDelayBox.Header = localization.GetString("SequenceStep_RetryDelayLabel");
            RetryDelayBox.Value = existing?.RetryDelayMs ?? 200;
        }
        finally
        {
            _isInitializing = false;
        }

        Opened += OnDialogOpened;
        UpdateAdaptiveFieldStates();
        UpdateValidationAndPreview(showMissingInputErrors: false);
    }

    /// <summary>The edited step, populated only when validation succeeds.</summary>
    public SequenceStep? Result { get; private set; }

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

    private void OnInputChanged(object sender, SelectionChangedEventArgs e)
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
        if (!_isInitializing)
        {
            UpdateValidationAndPreview(showMissingInputErrors: false);
        }
    }

    private void OnCheckBoxChanged(object sender, RoutedEventArgs e)
    {
        if (!_isInitializing)
        {
            UpdateValidationAndPreview(showMissingInputErrors: false);
        }
    }

    private void OnNumberInputChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!_isInitializing)
        {
            UpdateValidationAndPreview(showMissingInputErrors: false);
        }
    }

    private void OnExpectationToggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        UpdateAdaptiveFieldStates();
        UpdateValidationAndPreview(showMissingInputErrors: false);
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (!UpdateValidationAndPreview(showMissingInputErrors: true))
        {
            args.Cancel = true;
            return;
        }

        Result = BuildStep();
    }

    private void UpdateAdaptiveFieldStates()
    {
        var isExpectation = ExpectCheck.IsChecked == true;
        ExpectationSection.Visibility = isExpectation ? Visibility.Visible : Visibility.Collapsed;

        var isHexPayload = FormatCombo.SelectedValue is PayloadFormat.Hex;
        EncodingCombo.IsEnabled = !isHexPayload;
        LineEndingCombo.IsEnabled = !isHexPayload;
        MixedHintText.Visibility = FormatCombo.SelectedValue is PayloadFormat.Mixed
            ? Visibility.Visible
            : Visibility.Collapsed;

        var matchMode = MatchModeCombo.SelectedValue is AutoReplyMatchMode mode ? mode : AutoReplyMatchMode.Contains;
        var isHexMatch = matchMode == AutoReplyMatchMode.HexPrefix;
        MatchEncodingCombo.IsEnabled = !isHexMatch;
        CaseSensitiveCheck.IsEnabled = !isHexMatch;

        var retriesEnabled = OnFailureCombo.SelectedValue is SequenceFailurePolicy.RetryThenStop;
        MaxRetriesBox.IsEnabled = retriesEnabled;
        RetryDelayBox.IsEnabled = retriesEnabled;
    }

    private bool UpdateValidationAndPreview(bool showMissingInputErrors)
    {
        var step = BuildStep();
        var nameMissing = string.IsNullOrWhiteSpace(step.Name);
        var payloadMissing = string.IsNullOrEmpty(step.Payload);

        if (nameMissing || payloadMissing)
        {
            PreviewText.Visibility = Visibility.Collapsed;
            if (showMissingInputErrors)
            {
                ShowErrorText(_localization.GetString(
                    nameMissing ? "SequenceStep_ErrorNameRequired" : "SequenceStep_ErrorPayloadRequired"));
            }
            else
            {
                ErrorText.Visibility = Visibility.Collapsed;
            }

            return false;
        }

        if (!TryGetPayloadBytes(step, out var baseBytes, out var errorKey, out var errorPosition))
        {
            PreviewText.Visibility = Visibility.Collapsed;
            ShowErrorText(_localization.Format(errorKey!, errorPosition + 1));
            return false;
        }

        if (step.Expectation is { } expectation && !TryValidateExpectation(expectation, out var expectationError))
        {
            PreviewText.Visibility = Visibility.Collapsed;
            ShowErrorText(_localization.GetString(expectationError));
            return false;
        }

        ShowPreview(step, baseBytes);
        ErrorText.Visibility = Visibility.Collapsed;
        return true;
    }

    private static bool TryValidateExpectation(SequenceStepExpectation expectation, out string errorKey)
    {
        errorKey = string.Empty;
        if (string.IsNullOrWhiteSpace(expectation.MatchPattern))
        {
            errorKey = "SequenceStep_ErrorExpectPatternRequired";
            return false;
        }

        if (expectation.MatchMode == AutoReplyMatchMode.Regex)
        {
            try
            {
                _ = new Regex(
                    expectation.MatchPattern,
                    expectation.CaseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase,
                    _regexValidationTimeout);
            }
            catch (ArgumentException)
            {
                errorKey = "SequenceStep_ErrorInvalidExpectPattern";
                return false;
            }
        }
        else if (expectation.MatchMode == AutoReplyMatchMode.HexPrefix
            && !HexCodec.TryParse(expectation.MatchPattern).IsSuccess)
        {
            errorKey = "SequenceStep_ErrorInvalidExpectPattern";
            return false;
        }

        return true;
    }

    private static bool TryGetPayloadBytes(
        SequenceStep step,
        out byte[] bytes,
        out string? errorKey,
        out int errorPosition)
    {
        bytes = [];
        errorKey = null;
        errorPosition = 0;

        if (step.Format == PayloadFormat.Hex)
        {
            var parsed = HexCodec.TryParse(step.Payload);
            if (!parsed.IsSuccess)
            {
                errorKey = parsed.ErrorCode ?? HexCodec.ErrorInvalidChar;
                errorPosition = parsed.ErrorPosition ?? 0;
                return false;
            }

            bytes = parsed.Bytes;
            return true;
        }

        if (step.Format == PayloadFormat.Mixed)
        {
            var parsed = MixedPayloadCodec.TryParse(step.Payload, step.Encoding);
            if (!parsed.IsSuccess)
            {
                errorKey = parsed.ErrorCode ?? MixedPayloadCodec.ErrorInvalidEscape;
                errorPosition = parsed.ErrorPosition ?? 0;
                return false;
            }

            bytes = parsed.Bytes;
            return true;
        }

        bytes = EncodingRegistry.GetEncoding(step.Encoding).GetBytes(step.Payload);
        return true;
    }

    private void ShowPreview(SequenceStep step, byte[] baseBytes)
    {
        var effectiveEol = step.Format == PayloadFormat.Hex ? LineEndingKind.None : step.LineEnding;
        var withEol = LineEndingHelper.Append(baseBytes, effectiveEol);
        var totalLength = withEol.Length;
        string? checksumLabel = null;
        string? checksumHex = null;

        if (!string.IsNullOrWhiteSpace(step.ChecksumProviderId))
        {
            var provider = _checksumRegistry.FindById(step.ChecksumProviderId);
            if (provider is not null && !provider.Id.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                var checksum = provider.Compute(withEol);
                if (!checksum.IsEmpty)
                {
                    totalLength += checksum.Length;
                    checksumLabel = _localization.GetString(provider.DisplayNameKey);
                    checksumHex = HexCodec.FormatHex(checksum.Span);
                }
            }
        }

        PreviewText.Text = checksumHex is null
            ? _localization.Format("SequenceStep_PreviewFormat", totalLength)
            : _localization.Format("SequenceStep_PreviewWithCrcFormat", totalLength, checksumLabel!, checksumHex);
        PreviewText.Visibility = Visibility.Visible;
    }

    private void ShowErrorText(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }

    private SequenceStep BuildStep()
    {
        var checksumId = ChecksumCombo.SelectedValue as string;
        if (string.Equals(checksumId, "none", StringComparison.OrdinalIgnoreCase))
        {
            checksumId = null;
        }

        var format = FormatCombo.SelectedValue is PayloadFormat selectedFormat ? selectedFormat : PayloadFormat.Text;
        var lineEnding = format == PayloadFormat.Hex
            ? LineEndingKind.None
            : (LineEndingCombo.SelectedValue is LineEndingKind selectedEnding ? selectedEnding : LineEndingKind.CrLf);

        SequenceStepExpectation? expectation = null;
        if (ExpectCheck.IsChecked == true)
        {
            expectation = new SequenceStepExpectation(
                MatchPattern: MatchPatternBox.Text?.Trim() ?? string.Empty,
                MatchMode: MatchModeCombo.SelectedValue is AutoReplyMatchMode mode ? mode : AutoReplyMatchMode.Contains,
                CaseSensitive: CaseSensitiveCheck.IsChecked == true,
                MatchEncoding: MatchEncodingCombo.SelectedValue is TextEncodingKind matchEncoding ? matchEncoding : TextEncodingKind.Utf8,
                TimeoutMs: ClampInt(TimeoutBox.Value, 50, 60_000, 1000));
        }

        return new SequenceStep(
            Id: _existing?.Id ?? Guid.NewGuid().ToString("N"),
            Name: NameBox.Text?.Trim() ?? string.Empty,
            Payload: PayloadBox.Text ?? string.Empty,
            Format: format,
            Encoding: EncodingCombo.SelectedValue is TextEncodingKind payloadEncoding ? payloadEncoding : TextEncodingKind.Utf8,
            LineEnding: lineEnding,
            ChecksumProviderId: checksumId,
            Expectation: expectation,
            DelayAfterMs: ClampInt(DelayAfterBox.Value, 0, 60_000, 100),
            OnFailure: OnFailureCombo.SelectedValue is SequenceFailurePolicy policy ? policy : SequenceFailurePolicy.Stop,
            MaxRetries: ClampInt(MaxRetriesBox.Value, 0, 10, 0),
            RetryDelayMs: ClampInt(RetryDelayBox.Value, 0, 60_000, 200),
            IsEnabled: StepEnabledCheck.IsChecked == true);
    }

    private static int ClampInt(double value, int min, int max, int fallback) =>
        double.IsNaN(value) ? fallback : (int)Math.Round(Math.Clamp(value, min, max));
}
