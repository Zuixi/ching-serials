using System.Net;
using ChingSerials.App.Services;
using ChingSerials.Core.Forwarding;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Panels.NetworkForward;

/// <summary>
/// Presents deterministic <c>socat</c>, <c>ssh -R</c>, and <c>pyserial</c> commands for a live
/// TCP server forwarding rule, with theme tokens and live localization hot-swap.
/// </summary>
public sealed partial class LinuxInteropDialog : ContentDialog
{
    private readonly ForwardRule _rule;
    private readonly int _boundPort;
    private readonly ILocalizationService _localization;
    private readonly IDialogService _dialogService;
    private readonly string? _wildcardFallbackHost;

    public LinuxInteropDialog(
        ForwardRule rule,
        int boundPort,
        ILocalizationService localization,
        IDialogService dialogService)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(dialogService);

        _rule = rule;
        _boundPort = boundPort;
        _localization = localization;
        _dialogService = dialogService;
        _wildcardFallbackHost = ResolveWildcardFallback(rule.BindHost);

        InitializeComponent();

        AdvertisedHostBox.Visibility = _wildcardFallbackHost is not null
            ? Visibility.Visible
            : Visibility.Collapsed;

        ApplyLocalizedText();
        RefreshCommands();

        Opened += OnDialogOpened;
        Closed += OnDialogClosed;
    }

    private void ApplyLocalizedText()
    {
        Title = _localization.GetString("Forward_InteropTitle");
        CloseButtonText = _localization.GetString("Dialog_Close");

        HintText.Text = _localization.GetString("Forward_InteropHint");
        if (_wildcardFallbackHost is not null)
        {
            WildcardFallbackNoteText.Text = _localization.Format(
                "Forward_InteropWildcardFallbackNote",
                _rule.BindHost.Trim(),
                _wildcardFallbackHost);
        }

        SshTargetBox.Header = _localization.GetString("Forward_InteropSshTargetLabel");
        SshTargetBox.PlaceholderText = _localization.GetString("Forward_InteropSshTargetPlaceholder");
        AdvertisedHostBox.Header = _localization.GetString("Forward_InteropAdvertisedHostLabel");
        AdvertisedHostBox.PlaceholderText = _localization.GetString("Forward_InteropAdvertisedHostPlaceholder");
        SocatLabel.Text = _localization.GetString("Forward_InteropSocatLabel");
        SshLabel.Text = _localization.GetString("Forward_InteropSshLabel");
        PySerialLabel.Text = _localization.GetString("Forward_InteropPySerialLabel");
        ErrorText.Text = _localization.GetString("Forward_InteropInvalidInput");
    }

    private void RefreshCommands()
    {
        var advertisedHost = _wildcardFallbackHost is not null ? AdvertisedHostBox.Text : null;
        WildcardFallbackNoteText.Visibility =
            _wildcardFallbackHost is not null && string.IsNullOrWhiteSpace(advertisedHost)
                ? Visibility.Visible
                : Visibility.Collapsed;

        try
        {
            var commands = LinuxInteropCommandBuilder.Build(
                _rule,
                _boundPort,
                SshTargetBox.Text,
                advertisedHost);

            SocatBox.Text = commands.Socat;
            SshBox.Text = commands.SshReverse;
            PySerialBox.Text = commands.PySerial;
            ErrorText.Visibility = Visibility.Collapsed;
            SetCopyEnabled(true);
        }
        catch (ArgumentException)
        {
            SocatBox.Text = string.Empty;
            SshBox.Text = string.Empty;
            PySerialBox.Text = string.Empty;
            ErrorText.Visibility = Visibility.Visible;
            SetCopyEnabled(false);
        }
    }

    private void SetCopyEnabled(bool enabled)
    {
        CopySocatButton.IsEnabled = enabled;
        CopySshButton.IsEnabled = enabled;
        CopyPySerialButton.IsEnabled = enabled;
    }

    private void OnDialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        _localization.LanguageChanged -= OnLanguageChanged;
        _localization.LanguageChanged += OnLanguageChanged;
        ApplyLocalizedText();
        RefreshCommands();
    }

    private void OnDialogClosed(ContentDialog sender, ContentDialogClosedEventArgs args) =>
        _localization.LanguageChanged -= OnLanguageChanged;

    private void OnLanguageChanged(object? sender, string language)
    {
        ApplyLocalizedText();
        RefreshCommands();
    }

    private void OnInputTextChanged(object sender, TextChangedEventArgs e) => RefreshCommands();

    private void OnCopySocatClicked(object sender, RoutedEventArgs e) => CopyBoxText(SocatBox);

    private void OnCopySshClicked(object sender, RoutedEventArgs e) => CopyBoxText(SshBox);

    private void OnCopyPySerialClicked(object sender, RoutedEventArgs e) => CopyBoxText(PySerialBox);

    private void CopyBoxText(TextBox box)
    {
        if (!string.IsNullOrEmpty(box.Text))
        {
            _dialogService.CopyTextToClipboard(box.Text);
        }
    }

    private static string? ResolveWildcardFallback(string? bindHost)
    {
        if (!IPAddress.TryParse(bindHost?.Trim(), out var ip))
        {
            return null;
        }

        if (ip.Equals(IPAddress.Any))
        {
            return "127.0.0.1";
        }

        if (ip.Equals(IPAddress.IPv6Any))
        {
            return "::1";
        }

        return null;
    }
}
