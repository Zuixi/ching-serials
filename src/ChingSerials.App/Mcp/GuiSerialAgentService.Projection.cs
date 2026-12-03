using ChingSerials.App.Shell;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Mcp;

namespace ChingSerials.App.Mcp;

/// <summary>Discovery/tab projection helpers shared by the M11.4 read tools.</summary>
public sealed partial class GuiSerialAgentService
{
    private McpDiscoverResult BuildDiscover() =>
        new(BuildPorts(), BuildTabs(), BuildChecksumIds(), _roleProvider.HostRole);

    private List<McpPortInfo> BuildPorts() =>
        _discovery.GetPorts().Select(port => new McpPortInfo(
            port.PortName,
            port.FriendlyName,
            port.Identity.VendorId,
            port.Identity.ProductId,
            port.Identity.SerialNumber,
            port.Identity.Fingerprint,
            _leaseRegistry.TryGetOwner(port.PortName)?.OwnerTabId)).ToList();

    private List<string> BuildChecksumIds() =>
        _checksums.All.Select(static provider => provider.Id).ToList();

    private IReadOnlyList<McpTabInfo> BuildTabs()
    {
        IReadOnlyList<ITabWorkspaceBase> tabs;
        try
        {
            tabs = _coordinator.OpenTabs;
        }
        catch (ObjectDisposedException)
        {
            return Array.Empty<McpTabInfo>();
        }

        return tabs.Select(BuildTabInfo).ToList();
    }

    private McpTabInfo BuildTabInfo(ITabWorkspaceBase tab) =>
        tab switch
        {
            ISessionWorkspace serial => new McpTabInfo
            {
                TabId = tab.TabId,
                Kind = "serial",
                Title = tab.TabTitle,
                State = serial.Session.State.ToString().ToLowerInvariant(),
                ReleasedForFlash = serial.IsReleasedForFlash,
                PortName = serial.Session.CurrentPort?.PortName ?? serial.SelectedPort?.PortName,
                Config = serial.Session.CurrentConfig,
                Framing = McpFramingInfo.FromOptions(serial.Session.FramingOptions),
                Pins = McpPinsInfo.FromPins(serial.Session.CurrentPins),
                McpAuthorized = IsTabMcpAuthorized(serial.IsMcpAuthorized),
                LatestSeq = serial.Frames.LatestSequenceId,
                Traffic = McpTrafficInfo.FromSnapshot(serial.Session.Traffic),
                ActiveModes = BuildSerialActiveModes(serial),
            },
            IBusMonitorWorkspace bus => new McpTabInfo
            {
                TabId = tab.TabId,
                Kind = "bus_monitor",
                Title = tab.TabTitle,
                State = bus.MonitorSession.State.ToString().ToLowerInvariant(),
                ReleasedForFlash = false,
                PortName = bus.MonitorSession.CurrentPortA?.PortName ?? bus.SelectedPortA?.PortName,
                Config = bus.SharedOrChannelAConfig,
                Framing = McpFramingInfo.FromOptions(bus.MonitorSession.FramingOptions),
                PinsA = McpPinsInfo.FromPins(bus.MonitorSession.CurrentPinsA),
                PinsB = McpPinsInfo.FromPins(bus.MonitorSession.CurrentPinsB),
                McpAuthorized = IsTabMcpAuthorized(bus.IsMcpAuthorized),
                LatestSeq = bus.Frames.LatestSequenceId,
                Traffic = ToBusTraffic(bus.MonitorSession.Traffic),
                ActiveModes = _captures.IsActive(tab.TabId) ? new[] { "mcp_capture" } : Array.Empty<string>(),
            },
            _ => new McpTabInfo { TabId = tab.TabId, Title = tab.TabTitle },
        };

    /// <summary>
    /// <c>AllPorts</c> scope grants every tab implicitly, so <c>serial_discover</c> must not expose a
    /// stale per-tab badge as "not authorized" (Spec 12 §3.2).
    /// </summary>
    private bool IsTabMcpAuthorized(bool perTabAuthorized) =>
        _settingsStore.Current.Scope == McpAccessScope.AllPorts || perTabAuthorized;

    private List<string> BuildSerialActiveModes(ISessionWorkspace serial)
    {
        var modes = new List<string>(6);
        if (serial.PeriodicSender.Status.IsRunning)
        {
            modes.Add("periodic");
        }

        if (serial.SequenceRunner.Status.IsRunning)
        {
            modes.Add("quick_sequence");
        }

        if (serial.AutoReply.Status.IsEnabled)
        {
            modes.Add("auto_reply");
        }

        if (serial.InteractiveSequenceRunner.Status.Mode != SequenceRunMode.Idle)
        {
            modes.Add("user_sequence");
        }

        if (serial.IsMcpOperationActive)
        {
            modes.Add("mcp_operation");
        }

        if (serial.IsReleasedForFlash)
        {
            modes.Add("released_for_flash");
        }

        if (_captures.IsActive(serial.TabId))
        {
            modes.Add("mcp_capture");
        }

        return modes;
    }
}
