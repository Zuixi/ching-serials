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
    public partial bool IsMcpAuthorized { get; set; }

    [ObservableProperty]
    public partial bool IsMcpBadgeInteractionEnabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(McpAllBadgeOpacity))]
    public partial bool IsMcpBadgeSecondary { get; set; }

    [ObservableProperty]
    public partial string McpBadgeTooltip { get; set; }

    public double McpAllBadgeOpacity => IsMcpBadgeSecondary ? 0.55 : 1.0;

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
        var portA = _workspace.SelectedPortA;
        var portB = _workspace.SelectedPortB;
        return portA is not null && portB is not null
            ? $"{portA.Identity.Fingerprint}|{portB.Identity.Fingerprint}"
            : null;
    }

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
    }

    private void OnMcpStateChanged(object? sender, EventArgs e) =>
        _dispatcher.Enqueue(RefreshMcpBadge);

    private void OnMcpSettingsChanged(object? sender, McpSettings settings) =>
        _dispatcher.Enqueue(RefreshMcpBadge);

    private void OnMcpHostStatusChanged(object? sender, McpRuntimeStatus status) =>
        _dispatcher.Enqueue(RefreshMcpBadge);
}
