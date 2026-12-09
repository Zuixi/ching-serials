using ChingSerials.Core;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Modbus;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Waveform;
using CommunityToolkit.Mvvm.Messaging;

namespace ChingSerials.App.Shell;

public enum TabKind : byte
{
    SerialSession = 0,
    BusMonitor = 1,
}

public enum CenterLayoutMode : byte
{
    LogOnly = 0,
    Split = 1,
    PlotOnly = 2,
}

public interface ITabWorkspaceBase : IAsyncDisposable
{
    Guid TabId { get; }

    TabKind Kind { get; }

    string TabTitle { get; }

    IRawFrameStore Frames { get; }

    IFileRecorder Recorder { get; }

    DisplayOptions DisplayOptions { get; }

    bool HasActiveWorkForCloseConfirmation { get; }

    // --- Added in M8.3 (Live Waveform) ---
    IWaveformEngine Waveform { get; }

    /// <summary>Strictly passive Modbus RTU frame decoder tap shared across Serial and Bus Monitor tabs.</summary>
    IModbusDecoderTap ModbusDecoder { get; }

    CenterLayoutMode CenterLayout { get; }

    double WaveformSplitRatio { get; set; }

    event EventHandler<CenterLayoutMode>? CenterLayoutChanged;

    void SetCenterLayout(CenterLayoutMode mode);

    event EventHandler? TabMetadataChanged;

    event EventHandler<DisplayOptions>? DisplayOptionsChanged;

    void UpdateDisplayOptions(Func<DisplayOptions, DisplayOptions> updater);

    // --- Added in M11.4 (per-tab MCP authorization badge state) ---

    /// <summary>
    /// PerTab explicit authorization toggle. Defaults to <see langword="false"/> on every new tab and
    /// is never persisted; <c>AllPorts</c> scope ignores it.
    /// </summary>
    bool IsMcpAuthorized { get; }

    /// <summary>Fingerprint of the physical device snapshotted when the user enabled the badge.</summary>
    string? AuthorizedDeviceFingerprint { get; }

    /// <summary>Raised whenever <see cref="IsMcpAuthorized"/> or <see cref="AuthorizedDeviceFingerprint"/> changes.</summary>
    event EventHandler? McpStateChanged;

    /// <summary>
    /// Updates the per-tab MCP grant. Revoking cancels the tab's in-flight MCP operation and stops the
    /// MCP-owned runner; the user's interactive runner is never touched.
    /// </summary>
    void SetMcpAuthorized(bool enabled, string? deviceFingerprint = null);
}

// Added in M9.2 (Dual-Port Bus Monitor)
public interface IBusMonitorWorkspace : ITabWorkspaceBase
{
    IBusMonitorSession MonitorSession { get; }

    PortDescriptor? SelectedPortA { get; set; }

    PortDescriptor? SelectedPortB { get; set; }

    SerialConfig SharedOrChannelAConfig { get; set; }

    SerialConfig? IndependentChannelBConfig { get; set; }

    bool UseIndependentChannelBConfig { get; set; }

    string AliasA { get; set; }

    string AliasB { get; set; }

    bool IsDemoBusRunning { get; }

    Task StartMonitoringAsync(CancellationToken ct = default);

    Task StopMonitoringAsync(CancellationToken ct = default);

    void SwapChannels();

    Task ToggleDemoBusAsync();

    /// <summary>
    /// Commits an agent note marker (<c>marker:agent_note:&lt;text&gt;</c>) into the merged store with
    /// <see cref="FrameOrigin.Mcp"/>. Never touches either port (M11.4).
    /// </summary>
    Task<AgentResult<long>> AppendMcpNoteAsync(string text, CancellationToken ct = default);
}

public interface ITabShellCoordinator
{
    IReadOnlyList<ITabWorkspaceBase> OpenTabs { get; }

    ITabWorkspaceBase? ActiveTab { get; }

    ISessionWorkspace? ActiveSerialWorkspace { get; }

    IMessenger? ActiveTabMessenger { get; }

    event EventHandler? ActiveTabChanged;

    event EventHandler? TabsChanged;

    Guid CreateSerialTab(bool activate = true);

    Guid CreateBusMonitorTab(bool activate = true);

    bool ActivateTab(Guid tabId);

    Task<bool> RequestCloseTabAsync(Guid tabId);
}

/// <summary>
/// Shared workspace helpers so UI blocks stay decoupled while both serial and bus-monitor tabs
/// expose a single code path for framing, counters, frames, and connection state.
/// </summary>
internal static class TabWorkspaceOps
{
    public static FramingOptions GetFramingOptions(this ITabWorkspaceBase workspace) =>
        workspace switch
        {
            ISessionWorkspace serial => serial.Session.FramingOptions,
            IBusMonitorWorkspace bus => bus.MonitorSession.FramingOptions,
            _ => new FramingOptions(),
        };

    public static void UpdateFraming(
        this ITabWorkspaceBase workspace,
        FramingOptions options,
        ReceiveViewMode viewMode)
    {
        ArgumentNullException.ThrowIfNull(options);

        switch (workspace)
        {
            case ISessionWorkspace serial:
                serial.Session.UpdateFraming(options, viewMode);
                break;
            case IBusMonitorWorkspace bus:
                bus.MonitorSession.UpdateFraming(options, viewMode);
                break;
        }
    }

    public static void ClearFrames(this ITabWorkspaceBase workspace)
    {
        switch (workspace)
        {
            case ISessionWorkspace serial:
                serial.Session.ClearFrames();
                break;
            case IBusMonitorWorkspace bus:
                bus.MonitorSession.ClearFrames();
                break;
        }
    }

    public static void ResetCounters(this ITabWorkspaceBase workspace)
    {
        switch (workspace)
        {
            case ISessionWorkspace serial:
                serial.Session.ResetCounters();
                break;
            case IBusMonitorWorkspace bus:
                bus.MonitorSession.ResetCounters();
                break;
        }
    }

    public static SessionState GetConnectionState(this ITabWorkspaceBase workspace) =>
        workspace switch
        {
            ISessionWorkspace serial => serial.Session.State,
            IBusMonitorWorkspace bus => ToSessionState(bus.MonitorSession.State),
            _ => SessionState.Disconnected,
        };

    public static bool IsTabIdle(this ITabWorkspaceBase workspace) =>
        workspace switch
        {
            ISessionWorkspace serial => serial.Session.State == SessionState.Disconnected
                && !serial.IsLoopbackFloodRunning,
            IBusMonitorWorkspace bus => bus.MonitorSession.State == BusMonitorState.Disconnected,
            _ => true,
        };

    public static SessionState ToSessionState(BusMonitorState state) =>
        state switch
        {
            BusMonitorState.Monitoring => SessionState.Connected,
            BusMonitorState.Connecting => SessionState.Connecting,
            BusMonitorState.DegradedReconnecting => SessionState.Reconnecting,
            _ => SessionState.Disconnected,
        };
}
