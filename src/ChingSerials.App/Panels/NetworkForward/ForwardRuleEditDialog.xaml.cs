using ChingSerials.App.Services;
using ChingSerials.Core.Forwarding;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Panels.NetworkForward;

/// <summary>
/// Editor for one <see cref="ForwardRule"/> with mode-adaptive fields, live
/// <see cref="ForwardRuleValidator"/> feedback, and an explicit LAN-exposure confirmation gate.
/// The dialog never starts a rule; it only produces validated configuration.
/// </summary>
public sealed partial class ForwardRuleEditDialog : ContentDialog
{
    private readonly ILocalizationService _localization;
    private readonly ForwardRule? _existing;

    private bool _isInitializing;
    private bool _hasUserInteracted;
    private string? _confirmedExposureTuple;

    public ForwardRuleEditDialog(ForwardRule? existing, ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(localization);

        _localization = localization;
        _existing = existing;

        InitializeComponent();

        _isInitializing = true;
        try
        {
            ApplyLocalizedText();

            NameBox.Text = existing?.Name ?? localization.GetString("Forward_NewRuleName");
            BindHostBox.Text = existing?.BindHost ?? ForwardingLimits.DefaultBindHost;
            ListenPortBox.Value = existing?.ListenPort ?? 0;
            RemoteHostBox.Text = existing?.RemoteHost ?? string.Empty;
            RemotePortBox.Value = existing?.RemotePort ?? 0;
            MaxClientsBox.Value = existing?.MaxClients ?? ForwardingLimits.DefaultMaxClients;
            UdpTtlBox.Value = existing?.UdpPeerIdleTtlSeconds ?? ForwardingLimits.DefaultUdpPeerIdleTtlSeconds;
            MirrorTxCheck.IsChecked = existing?.MirrorLocalTx ?? false;

            ModeCombo.SelectedValue = existing?.Mode ?? ForwardMode.TcpServer;
            DirectionCombo.SelectedValue = existing?.Direction ?? ForwardDirection.SerialToNetworkOnly;
        }
        finally
        {
            _isInitializing = false;
        }

        Opened += OnDialogOpened;
        Closed += OnDialogClosed;
        UpdateAdaptiveFieldStates();
        UpdateValidation();
    }

    /// <summary>The saved rule, populated only after a successful validation and LAN confirmation.</summary>
    public ForwardRule? Result { get; private set; }

    private void ApplyLocalizedText()
    {
        Title = _localization.GetString(_existing is null ? "Forward_DialogAddTitle" : "Forward_DialogEditTitle");
        PrimaryButtonText = _localization.GetString("Dialog_Save");
        CloseButtonText = _localization.GetString("Dialog_Cancel");

        NameBox.Header = _localization.GetString("Forward_NameLabel");
        NameBox.PlaceholderText = _localization.GetString("Forward_NamePlaceholder");
        ModeCombo.Header = _localization.GetString("Forward_ModeLabel");
        BindHostBox.Header = _localization.GetString("Forward_BindHostLabel");
        BindHostBox.PlaceholderText = ForwardingLimits.DefaultBindHost;
        ListenPortBox.Header = _localization.GetString("Forward_ListenPortLabel");
        EphemeralHintText.Text = _localization.GetString("Forward_EphemeralPortHint");
        RemoteHostBox.Header = _localization.GetString("Forward_RemoteHostLabel");
        RemoteHostBox.PlaceholderText = "127.0.0.1";
        RemotePortBox.Header = _localization.GetString("Forward_RemotePortLabel");
        DirectionCombo.Header = _localization.GetString("Forward_DirectionLabel");
        MaxClientsBox.Header = _localization.Format("Forward_MaxClientsLabel", 1, ForwardingLimits.HardMaxClients);
        UdpTtlBox.Header = _localization.GetString("Forward_UdpTtlLabel");
        MirrorTxCheck.Content = _localization.GetString("Forward_MirrorTxLabel");
        MirrorHintText.Text = _localization.GetString("Forward_MirrorTxBidirectionalHint");
        LanWarningTitle.Text = _localization.GetString("Forward_LanConfirmTitle");
        LanWarningBody.Text = _localization.GetString("Forward_LanConfirmBody");
        LanConfirmCheck.Content = _localization.GetString("Forward_LanConfirmCheck");

        var mode = ModeCombo.SelectedValue is ForwardMode currentMode
            ? currentMode
            : _existing?.Mode ?? ForwardMode.TcpServer;
        ModeCombo.ItemsSource = new[]
        {
            new KeyValuePair<ForwardMode, string>(ForwardMode.TcpServer, _localization.GetString("Forward_Mode_Server")),
            new KeyValuePair<ForwardMode, string>(ForwardMode.TcpClient, _localization.GetString("Forward_Mode_Client")),
            new KeyValuePair<ForwardMode, string>(ForwardMode.Udp, _localization.GetString("Forward_Mode_UdpOption")),
        };
        ModeCombo.SelectedValue = mode;

        var direction = DirectionCombo.SelectedValue is ForwardDirection currentDirection
            ? currentDirection
            : _existing?.Direction ?? ForwardDirection.SerialToNetworkOnly;
        DirectionCombo.ItemsSource = new[]
        {
            new KeyValuePair<ForwardDirection, string>(
                ForwardDirection.SerialToNetworkOnly,
                _localization.GetString("Forward_DirectionRxOnlyOption")),
            new KeyValuePair<ForwardDirection, string>(
                ForwardDirection.Bidirectional,
                _localization.GetString("Forward_DirectionBidirectionalOption")),
        };
        DirectionCombo.SelectedValue = direction;
    }

    private void OnLanguageChanged(object? sender, string language)
    {
        _isInitializing = true;
        try
        {
            ApplyLocalizedText();
        }
        finally
        {
            _isInitializing = false;
        }

        UpdateAdaptiveFieldStates();
        UpdateValidation();
    }

    private void OnDialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        _localization.LanguageChanged -= OnLanguageChanged;
        _localization.LanguageChanged += OnLanguageChanged;

        _isInitializing = true;
        try
        {
            ApplyLocalizedText();
        }
        finally
        {
            _isInitializing = false;
        }

        UpdateAdaptiveFieldStates();
        UpdateValidation();
    }

    private void OnDialogClosed(ContentDialog sender, ContentDialogClosedEventArgs args) =>
        _localization.LanguageChanged -= OnLanguageChanged;

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _hasUserInteracted = true;
        InvalidateStaleLanConfirmation();
        UpdateAdaptiveFieldStates();
        UpdateValidation();
    }

    private void OnTextInputChanged(object sender, TextChangedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _hasUserInteracted = true;
        InvalidateStaleLanConfirmation();
        UpdateValidation();
    }

    private void OnNumberInputChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_isInitializing)
        {
            return;
        }

        _hasUserInteracted = true;
        InvalidateStaleLanConfirmation();
        UpdateAdaptiveFieldStates();
        UpdateValidation();
    }

    private void OnInputChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _hasUserInteracted = true;
        if (ReferenceEquals(sender, LanConfirmCheck))
        {
            _confirmedExposureTuple = LanConfirmCheck.IsChecked == true
                ? FormatExposureTuple(BuildRule())
                : null;
        }

        UpdateValidation();
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        _hasUserInteracted = true;
        var rule = BuildRule();
        var validation = ForwardRuleValidator.Validate(rule);
        if (!validation.IsValid)
        {
            args.Cancel = true;
            ShowValidationError(validation);
            return;
        }

        if (ForwardRuleValidator.IsLanExposed(rule) && LanConfirmCheck.IsChecked != true)
        {
            args.Cancel = true;
            LanWarningPanel.Visibility = Visibility.Visible;
            return;
        }

        Result = rule;
    }

    private void UpdateAdaptiveFieldStates()
    {
        var mode = ModeCombo.SelectedValue is ForwardMode selectedMode ? selectedMode : ForwardMode.TcpServer;
        var direction = DirectionCombo.SelectedValue is ForwardDirection selectedDirection
            ? selectedDirection
            : ForwardDirection.SerialToNetworkOnly;

        BindHostBox.IsEnabled = mode != ForwardMode.TcpClient;
        ListenPortBox.IsEnabled = mode != ForwardMode.TcpClient;
        RemoteHostBox.IsEnabled = mode != ForwardMode.TcpServer;
        RemotePortBox.IsEnabled = mode != ForwardMode.TcpServer;
        MaxClientsBox.IsEnabled = mode == ForwardMode.TcpServer;
        UdpTtlBox.IsEnabled = mode == ForwardMode.Udp;

        var ephemeral = ToInt(ListenPortBox.Value, 0) == 0;
        EphemeralHintText.Visibility = mode != ForwardMode.TcpClient && ephemeral
            ? Visibility.Visible
            : Visibility.Collapsed;

        var isBidirectional = direction == ForwardDirection.Bidirectional;
        MirrorTxCheck.IsEnabled = !isBidirectional;
        MirrorHintText.Visibility = isBidirectional ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateValidation()
    {
        var rule = BuildRule();
        var validation = ForwardRuleValidator.Validate(rule);

        if (!validation.IsValid)
        {
            if (_hasUserInteracted)
            {
                ShowValidationError(validation);
            }
            else
            {
                ErrorText.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            ErrorText.Visibility = Visibility.Collapsed;
        }

        // Only present the LAN exposure gate once the rule configuration is valid; otherwise
        // invalid bind strings like "localhost" would pair validation errors with "Save anyway".
        var exposed = validation.IsValid && ForwardRuleValidator.IsLanExposed(rule);
        LanWarningPanel.Visibility = exposed ? Visibility.Visible : Visibility.Collapsed;
        PrimaryButtonText = exposed
            ? _localization.GetString("Forward_SaveAnyway")
            : _localization.GetString("Dialog_Save");
    }

    private void InvalidateStaleLanConfirmation()
    {
        if (_confirmedExposureTuple is null)
        {
            return;
        }

        if (!string.Equals(_confirmedExposureTuple, FormatExposureTuple(BuildRule()), StringComparison.Ordinal))
        {
            _confirmedExposureTuple = null;
            _isInitializing = true;
            try
            {
                LanConfirmCheck.IsChecked = false;
            }
            finally
            {
                _isInitializing = false;
            }
        }
    }

    private static string FormatExposureTuple(ForwardRule rule) =>
        $"{rule.Mode}|{rule.BindHost.Trim().ToLowerInvariant()}|{rule.ListenPort}";

    private void ShowValidationError(ForwardValidationResult validation)
    {
        ErrorText.Text = string.IsNullOrWhiteSpace(validation.ErrorKey)
            ? _localization.GetString("Forward_ErrorGeneric")
            : NetworkForwardViewModel.FormatError(_localization, validation.ErrorKey);
        ErrorText.Visibility = Visibility.Visible;
    }

    private ForwardRule BuildRule()
    {
        var direction = DirectionCombo.SelectedValue is ForwardDirection selectedDirection
            ? selectedDirection
            : ForwardDirection.SerialToNetworkOnly;
        var remotePort = ToNullablePort(RemotePortBox.Value);

        return new ForwardRule(
            Id: _existing?.Id ?? Guid.NewGuid().ToString("N"),
            Name: NameBox.Text?.Trim() ?? string.Empty,
            Mode: ModeCombo.SelectedValue is ForwardMode mode ? mode : ForwardMode.TcpServer,
            Direction: direction,
            BindHost: string.IsNullOrWhiteSpace(BindHostBox.Text)
                ? ForwardingLimits.DefaultBindHost
                : BindHostBox.Text.Trim(),
            ListenPort: ToInt(ListenPortBox.Value, 0),
            RemoteHost: string.IsNullOrWhiteSpace(RemoteHostBox.Text) ? null : RemoteHostBox.Text.Trim(),
            RemotePort: remotePort,
            MaxClients: ToInt(MaxClientsBox.Value, ForwardingLimits.DefaultMaxClients),
            MirrorLocalTx: direction != ForwardDirection.Bidirectional && MirrorTxCheck.IsChecked == true,
            UdpPeerIdleTtlSeconds: ToInt(
                UdpTtlBox.Value,
                ForwardingLimits.DefaultUdpPeerIdleTtlSeconds),
            Order: _existing?.Order ?? 0);
    }

    private static int ToInt(double value, int fallback) =>
        double.IsNaN(value) ? fallback : (int)Math.Round(Math.Clamp(value, 0, int.MaxValue));

    private static int? ToNullablePort(double value)
    {
        if (double.IsNaN(value) || value < ForwardingLimits.MinPort)
        {
            return null;
        }

        return (int)Math.Round(Math.Clamp(value, ForwardingLimits.MinPort, ForwardingLimits.MaxPort));
    }
}
