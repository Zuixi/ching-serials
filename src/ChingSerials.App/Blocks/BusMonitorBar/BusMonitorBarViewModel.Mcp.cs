using ChingSerials.App.Mcp;
using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Protocol;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChingSerials.App.Blocks.BusMonitorBar;

/// <summary>
/// M11.5 Bus Monitor MCP badge. Bus tabs are strictly passive, so the badge is always read-only
/// (<c>MCP (RO)</c> / <c>MCP (All · RO)</c>) and every MCP visual is hidden while the master switch is off.
/// </summary>
public sealed partial class BusMonitorBarViewModel
{
    [ObservableProperty]
    public partial bool IsMcpPerTabBadgeVisible { get; set; }

    [ObservableProperty]
    public partial bool IsMcpAllBadgeVisible { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMcpPerTabLedActive))]
    [NotifyPropertyChangedFor(nameof(IsMcpPerTabLedPaused))]
    [NotifyPropertyChangedFor(nameof(IsMcpPerTabLedInactive))]
    public partial bool IsMcpAuthorized { get; set; }

    [ObservableProperty]
    public partial bool IsMcpBadgeInteractionEnabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(McpAllBadgeOpacity))]
    [NotifyPropertyChangedFor(nameof(IsMcpAllLedActive))]
    [NotifyPropertyChangedFor(nameof(IsMcpAllLedPaused))]
    [NotifyPropertyChangedFor(nameof(IsMcpAllLedInactive))]
    public partial bool IsMcpBadgeSecondary { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMcpPerTabLedActive))]
    [NotifyPropertyChangedFor(nameof(IsMcpPerTabLedPaused))]
    [NotifyPropertyChangedFor(nameof(IsMcpAllLedActive))]
    [NotifyPropertyChangedFor(nameof(IsMcpAllLedPaused))]
    public partial bool IsMcpPaused { get; set; }

    [ObservableProperty]
    public partial string McpBadgeTooltip { get; set; }

    public double McpAllBadgeOpacity => IsMcpBadgeSecondary ? 0.55 : 1.0;

    public bool IsMcpPerTabLedActive => IsMcpAuthorized && !IsMcpPaused;

    public bool IsMcpPerTabLedPaused => IsMcpAuthorized && IsMcpPaused;

    public bool IsMcpPerTabLedInactive => !IsMcpAuthorized;

    public bool IsMcpAllLedActive => !IsMcpBadgeSecondary && !IsMcpPaused;

    public bool IsMcpAllLedPaused => !IsMcpBadgeSecondary && IsMcpPaused;

    public bool IsMcpAllLedInactive => IsMcpBadgeSecondary;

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
                // A bus-monitor grant is bound to the A+B pair; require both ports before enabling.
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

    private string? ResolveSelectedFingerprint()
    {
        if (HasPortConflict)
        {
            return null;
        }

        var portA = _workspace.SelectedPortA;
        var portB = _workspace.SelectedPortB;
        return portA is not null && portB is not null
            ? $"{portA.Identity.Fingerprint}|{portB.Identity.Fingerprint}"
            : null;
    }

    private void RefreshMcpBadge()
    {
        var settings = _mcpSettingsStore.Current;
        var status = _mcpHostManager.Status;
        var enabled = settings.IsEnabled;
        var allPorts = settings.Scope == McpAccessScope.AllPorts;
        var secondary = status.PipeRole == McpPipeHostRole.Secondary;
        var paused = status.IsEmergencyPaused;
        var authorized = _workspace.IsMcpAuthorized;
        var hasTargetPair = !string.IsNullOrWhiteSpace(ResolveSelectedFingerprint());

        IsMcpPerTabBadgeVisible = enabled && !allPorts;
        IsMcpAllBadgeVisible = enabled && allPorts;
        IsMcpAuthorized = authorized;
        IsMcpBadgeInteractionEnabled = enabled && !allPorts && !secondary && (authorized || hasTargetPair);
        IsMcpBadgeSecondary = secondary;
        IsMcpPaused = paused;

        McpBadgeTooltip = _localization.GetString(
            secondary ? "McpBadge_SecondaryTooltip"
            : allPorts ? (paused ? "McpBadge_AllPortsPausedTooltip" : "McpBadge_AllPortsTooltip")
            : authorized ? (paused ? "McpBadge_BusPerTabPausedTooltip" : "McpBadge_BusPerTabAuthorizedTooltip")
            : hasTargetPair ? "McpBadge_BusPerTabTooltip"
            : "McpBadge_BusNoPortsTooltip");

        OnPropertyChanged(nameof(IsMcpBadgeInteractionEnabled));
        OnPropertyChanged(nameof(IsMcpAuthorized));
    }

    private void OnMcpStateChanged(object? sender, EventArgs e) =>
        _dispatcher.Enqueue(RefreshMcpBadge);

    private void OnMcpSettingsChanged(object? sender, McpSettings settings) =>
        _dispatcher.Enqueue(RefreshMcpBadge);

    private void OnMcpHostStatusChanged(object? sender, McpRuntimeStatus status) =>
        _dispatcher.Enqueue(RefreshMcpBadge);
}
