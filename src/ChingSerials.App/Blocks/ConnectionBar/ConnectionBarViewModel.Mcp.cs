using ChingSerials.App.Mcp;
using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Protocol;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChingSerials.App.Blocks.ConnectionBar;

/// <summary>
/// M11.5 ConnectionBar surface: tab MCP badge, secondary-window lockout, and the ReleasedForFlash
/// banner. Every MCP visual here is hidden while <see cref="McpSettings.IsEnabled"/> is false.
/// </summary>
public sealed partial class ConnectionBarViewModel
{
    [ObservableProperty]
    public partial bool IsMcpPerTabBadgeVisible { get; set; }

    [ObservableProperty]
    public partial bool IsMcpAllBadgeVisible { get; set; }

    [ObservableProperty]
    public partial bool IsMcpAuthorized { get; set; }

    [ObservableProperty]
    public partial bool IsMcpBadgeInteractionEnabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(McpAllBadgeOpacity))]
    public partial bool IsMcpBadgeSecondary { get; set; }

    public double McpAllBadgeOpacity => IsMcpBadgeSecondary ? 0.55 : 1.0;

    [ObservableProperty]
    public partial string McpBadgeTooltip { get; set; }

    [ObservableProperty]
    public partial bool IsFlashBannerVisible { get; set; }

    [ObservableProperty]
    public partial string FlashBannerText { get; set; }

    [ObservableProperty]
    public partial string FlashBannerErrorText { get; set; }

    [ObservableProperty]
    public partial bool HasFlashBannerError { get; set; }

    [ObservableProperty]
    public partial bool IsFlashReconnecting { get; set; }

    [RelayCommand]
    public void ToggleMcpBadge()
    {
        var settings = _mcpSettingsStore.Current;
        if (!settings.IsEnabled
            || settings.Scope == McpAccessScope.AllPorts
            || _mcpHostManager.Status.PipeRole == McpPipeHostRole.Secondary)
        {
            // ToggleButton flips IsChecked locally on click; re-notify to snap visual state back.
            OnPropertyChanged(nameof(IsMcpAuthorized));
            return;
        }

        var enable = !_workspace.IsMcpAuthorized;
        if (enable)
        {
            var fingerprint = ResolveSelectedFingerprint();
            if (string.IsNullOrWhiteSpace(fingerprint))
            {
                // Never create an unbound per-tab grant: nothing is selected, so snap back.
                OnPropertyChanged(nameof(IsMcpAuthorized));
                return;
            }

            _workspace.SetMcpAuthorized(true, fingerprint);
        }
        else
        {
            _workspace.SetMcpAuthorized(false);
        }

        RefreshMcpBadge();
    }

    [RelayCommand]
    public async Task ReconnectFromFlashAsync()
    {
        if (IsFlashReconnecting)
        {
            return;
        }

        IsFlashReconnecting = true;
        FlashBannerErrorText = string.Empty;
        HasFlashBannerError = false;
        try
        {
            var result = await _workspace.ReconnectFromFlashBannerAsync();
            if (result.Success)
            {
                RefreshFlashBanner();
            }
            else
            {
                FlashBannerErrorText = _localization.Format(
                    "McpFlash_ReconnectFailedFormat",
                    string.IsNullOrWhiteSpace(result.Message) ? result.ErrorCode : result.Message);
                HasFlashBannerError = true;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            FlashBannerErrorText = _localization.Format("McpFlash_ReconnectFailedFormat", ex.Message);
            HasFlashBannerError = true;
        }
        finally
        {
            IsFlashReconnecting = false;
        }
    }

    private string? ResolveSelectedFingerprint() =>
        SelectedPortItem?.Descriptor.Identity.Fingerprint
        ?? _workspace.SelectedPort?.Identity.Fingerprint
        ?? _workspace.Session.CurrentPort?.Identity.Fingerprint;

    private void RefreshMcpBadge()
    {
        var settings = _mcpSettingsStore.Current;
        var enabled = settings.IsEnabled;
        var allPorts = settings.Scope == McpAccessScope.AllPorts;
        var secondary = _mcpHostManager.Status.PipeRole == McpPipeHostRole.Secondary;

        IsMcpPerTabBadgeVisible = enabled && !allPorts;
        IsMcpAllBadgeVisible = enabled && allPorts;
        IsMcpAuthorized = _workspace.IsMcpAuthorized;
        IsMcpBadgeInteractionEnabled = enabled && !allPorts && !secondary;
        IsMcpBadgeSecondary = secondary;

        McpBadgeTooltip = _localization.GetString(
            secondary ? "McpBadge_SecondaryTooltip"
            : allPorts ? "McpBadge_AllPortsTooltip"
            : "McpBadge_PerTabTooltip");

        OnPropertyChanged(nameof(IsMcpBadgeInteractionEnabled));
        OnPropertyChanged(nameof(IsMcpAuthorized));
    }

    private void RefreshFlashBanner()
    {
        IsFlashBannerVisible = _workspace.IsReleasedForFlash;
        if (!IsFlashBannerVisible)
        {
            FlashBannerText = string.Empty;
            FlashBannerErrorText = string.Empty;
            HasFlashBannerError = false;
            return;
        }

        FlashBannerText = _localization.Format(
            "McpFlash_BannerFormat",
            _workspace.ReleasedForFlashPortName ?? string.Empty);
    }

    private void OnMcpStateChanged(object? sender, EventArgs e) =>
        _dispatcher.Enqueue(RefreshMcpBadge);

    private void OnTabMetadataChanged(object? sender, EventArgs e) =>
        _dispatcher.Enqueue(RefreshFlashBanner);

    private void OnMcpSettingsChanged(object? sender, McpSettings settings) =>
        _dispatcher.Enqueue(RefreshMcpBadge);

    private void OnMcpHostStatusChanged(object? sender, McpRuntimeStatus status) =>
        _dispatcher.Enqueue(RefreshMcpBadge);
}
