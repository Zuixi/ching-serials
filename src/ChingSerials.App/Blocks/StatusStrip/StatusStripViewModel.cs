using System.Globalization;
using ChingSerials.App.Mcp;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Forwarding;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using ChingSerials.Mcp.Protocol;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Blocks.StatusStrip;

public sealed partial class StatusStripViewModel : ObservableObject, IDisposable
{
    private readonly ITabWorkspaceBase _workspace;
    private readonly IFrameExporter _exporter;
    private readonly IStoragePaths _storagePaths;
    private readonly ILocalizationService _localization;
    private readonly IDialogService _dialogService;
    private readonly IUiDispatcher _dispatcher;
    private readonly IMessenger _messenger;
    private readonly IMcpSettingsStore _mcpSettingsStore;
    private readonly McpHostManager _mcpHostManager;
    private readonly IMcpSettingsNavigator _mcpSettingsNavigator;

    private DispatcherQueueTimer? _statsTimer;
    private long _lastRxBytes;
    private long _lastTxBytes;
    private int _rxLedDecayTicks;
    private int _txLedDecayTicks;

    [ObservableProperty]
    public partial SessionState SessionState { get; set; }

    [ObservableProperty]
    public partial int ReconnectAttempt { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; }

    [ObservableProperty]
    public partial bool IsConnected { get; set; }

    [ObservableProperty]
    public partial bool IsReconnecting { get; set; }

    [ObservableProperty]
    public partial bool IsDisconnected { get; set; }

    [ObservableProperty]
    public partial bool IsRxLedActive { get; set; }

    [ObservableProperty]
    public partial bool IsTxLedActive { get; set; }

    [ObservableProperty]
    public partial string TrafficText { get; set; }

    /// <summary>
    /// Session totals ride in the traffic tooltip: the strip itself stays short enough to fit the
    /// 720 DIP minimum window (DESIGN.md anatomy shows rates + frame count only).
    /// </summary>
    [ObservableProperty]
    public partial string TrafficTotalsText { get; set; }

    [ObservableProperty]
    public partial bool IsRecording { get; set; }

    [ObservableProperty]
    public partial string RecordButtonText { get; set; }

    /// <summary>True while the tab's forwarding engine has at least one running rule.</summary>
    [ObservableProperty]
    public partial bool IsForwardingActive { get; set; }

    [ObservableProperty]
    public partial string ForwardingBadgeText { get; set; }

    [ObservableProperty]
    public partial string ForwardingTooltip { get; set; }

    [ObservableProperty]
    public partial bool IsMcpVisible { get; set; }

    [ObservableProperty]
    public partial string McpStatusText { get; set; }

    [ObservableProperty]
    public partial string McpStatusTooltip { get; set; }

    [ObservableProperty]
    public partial bool IsMcpPaused { get; set; }

    [ObservableProperty]
    public partial string McpPauseButtonText { get; set; }

    [ObservableProperty]
    public partial string McpPauseTooltip { get; set; }

    public StatusStripViewModel(
        ITabWorkspaceBase workspace,
        IFrameExporter exporter,
        IStoragePaths storagePaths,
        ILocalizationService localization,
        IDialogService dialogService,
        IUiDispatcher dispatcher,
        IMessenger messenger,
        IMcpSettingsStore mcpSettingsStore,
        McpHostManager mcpHostManager,
        IMcpSettingsNavigator mcpSettingsNavigator)
    {
        _workspace = workspace;
        _exporter = exporter;
        _storagePaths = storagePaths;
        _localization = localization;
        _dialogService = dialogService;
        _dispatcher = dispatcher;
        _messenger = messenger;
        _mcpSettingsStore = mcpSettingsStore;
        _mcpHostManager = mcpHostManager;
        _mcpSettingsNavigator = mcpSettingsNavigator;

        SessionState = SessionState.Disconnected;
        StatusText = string.Empty;
        IsDisconnected = true;
        TrafficText = FormatTraffic(0, 0, 0);
        TrafficTotalsText = FormatTrafficTotals(0, 0);
        RecordButtonText = string.Empty;
        ForwardingBadgeText = string.Empty;
        ForwardingTooltip = string.Empty;
        McpStatusText = string.Empty;
        McpStatusTooltip = string.Empty;
        McpPauseButtonText = string.Empty;
        McpPauseTooltip = string.Empty;

        if (_workspace is ISessionWorkspace serial)
        {
            serial.Session.StateChanged += OnSessionStateChanged;
            serial.Forwarder.StatusChanged += OnForwarderStatusChanged;
            UpdateForwardingBadge(serial.Forwarder.IsRunning, serial.Forwarder.Snapshots);
        }
        else if (_workspace is IBusMonitorWorkspace bus)
        {
            bus.MonitorSession.StateChanged += OnBusMonitorStateChanged;
        }

        _workspace.Recorder.StateChanged += OnRecorderStateChanged;
        _localization.LanguageChanged += OnLanguageChanged;
        _mcpSettingsStore.Changed += OnMcpSettingsChanged;
        _mcpHostManager.StatusChanged += OnMcpHostStatusChanged;

        SessionState = _workspace.GetConnectionState();
        UpdateStateLabels();
        UpdateRecordLabel();
        RefreshMcpStatus();
    }

    public bool IsPortableMode => _storagePaths.IsPortableMode;

    public bool IsBusMonitor => _workspace is IBusMonitorWorkspace;

    public bool ShowsTxLed => _workspace is ISessionWorkspace;

    public void StartPolling(DispatcherQueue dispatcherQueue)
    {
        var resuming = _statsTimer is not null;
        if (_statsTimer is null)
        {
            _statsTimer = dispatcherQueue.CreateTimer();
            _statsTimer.Interval = TimeSpan.FromMilliseconds(500);
            _statsTimer.Tick += OnStatsTick;
        }

        if (!_statsTimer.IsRunning)
        {
            _statsTimer.Start();
            if (resuming)
            {
                UpdateTrafficDisplay();
                if (_workspace.Recorder.IsRecording)
                {
                    UpdateRecordLabel();
                }
            }
        }
    }

    public void PausePolling() => _statsTimer?.Stop();

    [RelayCommand]
    public void ResetCounters()
    {
        _workspace.ResetCounters();
        _lastRxBytes = 0;
        _lastTxBytes = 0;
        UpdateTrafficDisplay();
    }

    /// <summary>Opens the forwarding panel in this tab (the badge is the only cross-block cue).</summary>
    [RelayCommand]
    public void OpenNetworkForward() => _messenger.Send(new OpenToolPanelMessage("network-forward"));

    [RelayCommand]
    public async Task ToggleRecordingAsync()
    {
        if (_workspace.Recorder.IsRecording)
        {
            await _workspace.Recorder.StopAsync();
            UpdateRecordLabel();
            return;
        }

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var choices = new Dictionary<string, IList<string>>();
        if (_workspace.DisplayOptions.ViewMode == ReceiveViewMode.Text)
        {
            choices[_localization.GetString("FileFilter_TextLog")] = [".log"];
            choices[_localization.GetString("FileFilter_HexLog")] = [".hex"];
        }
        else
        {
            choices[_localization.GetString("FileFilter_HexLog")] = [".hex"];
            choices[_localization.GetString("FileFilter_TextLog")] = [".log"];
        }

        // Raw binary cannot carry channel boundaries, so Bus Monitor recordings never offer it.
        if (!IsBusMonitor)
        {
            choices[_localization.GetString("FileFilter_RawBinary")] = [".bin"];
        }

        var filePath = await _dialogService.PickSaveFileAsync($"ching-serials-{stamp}", choices);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        var format = ResolveRecordingFormat(filePath);
        var (channelAAlias, channelBAlias) = GetChannelAliases();

        try
        {
            if (IsBusMonitor)
            {
                await _workspace.Recorder.StartAsync(
                    filePath,
                    format,
                    _workspace.DisplayOptions.Encoding,
                    channelAAlias,
                    channelBAlias);
            }
            else
            {
                await _workspace.Recorder.StartAsync(filePath, format, _workspace.DisplayOptions.Encoding);
            }

            UpdateRecordLabel();
        }
        catch (StorageException ex)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_RecordingErrorTitle"),
                ErrorMessageMapper.FormatStorageError(_localization, ex.Kind, ex.Message, ex.FilePath),
                InfoBarSeverity.Error));
        }
        catch (ArgumentException)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_RecordingErrorTitle"),
                _localization.GetString("StatusStrip_RawBinaryUnsupported"),
                InfoBarSeverity.Error));
        }
    }

    [RelayCommand]
    public async Task ExportAsync()
    {
        var snapshot = _workspace.Frames.SnapshotAll();
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var choices = new Dictionary<string, IList<string>>
        {
            [_localization.GetString("FileFilter_ExportLog")] = [".log"],
            [_localization.GetString("FileFilter_ExportPlainText")] = [".txt"],
            [_localization.GetString("FileFilter_ExportCsv")] = [".csv"],
        };

        // Bus Monitor exports keep channel identity; raw binary would silently merge A and B.
        if (!IsBusMonitor)
        {
            choices[_localization.GetString("FileFilter_ExportBinary")] = [".bin"];
        }

        var filePath = await _dialogService.PickSaveFileAsync($"capture-{stamp}", choices);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        var format = ext switch
        {
            ".txt" => ExportFormat.PlainText,
            ".csv" => ExportFormat.Csv,
            ".bin" => ExportFormat.RawBinary,
            _ => ExportFormat.TimestampedLog,
        };

        var display = _workspace.DisplayOptions;
        var (channelAAlias, channelBAlias) = GetChannelAliases();
        var options = new ExportOptions(
            Format: format,
            ViewMode: display.ViewMode,
            Encoding: display.Encoding,
            IncludeTx: display.ShowTxFrames,
            StripAnsi: true,
            ChannelAAlias: channelAAlias,
            ChannelBAlias: channelBAlias);

        try
        {
            await _exporter.ExportAsync(snapshot, filePath, options);
        }
        catch (StorageException ex)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_ErrorTitle"),
                ErrorMessageMapper.FormatStorageError(_localization, ex.Kind, ex.Message, ex.FilePath),
                InfoBarSeverity.Error));
        }
        catch (ArgumentException)
        {
            // A manually typed .bin name in a Bus Monitor tab is rejected by the exporter.
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_ErrorTitle"),
                _localization.GetString("StatusStrip_RawBinaryUnsupported"),
                InfoBarSeverity.Error));
        }
    }

    [RelayCommand]
    public void OpenMcpSettings() => _mcpSettingsNavigator.OpenAiMcpSection();

    [RelayCommand]
    public async Task ToggleEmergencyPauseAsync()
    {
        try
        {
            if (_mcpHostManager.Status.IsEmergencyPaused)
            {
                await _mcpHostManager.ResumeAsync();
            }
            else
            {
                await _mcpHostManager.TriggerEmergencyPauseAsync();
            }
        }
        catch (StorageException ex)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_ErrorTitle"),
                ErrorMessageMapper.FormatStorageError(_localization, ex.Kind, ex.Message, ex.FilePath),
                InfoBarSeverity.Error));
        }
        finally
        {
            RefreshMcpStatus();
        }
    }

    internal static RecordingFormat ResolveRecordingFormat(string filePath)
    {
        if (filePath.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
        {
            return RecordingFormat.RawBinary;
        }

        if (filePath.EndsWith(".hex", StringComparison.OrdinalIgnoreCase)
            || filePath.EndsWith(".hex.log", StringComparison.OrdinalIgnoreCase))
        {
            return RecordingFormat.TimestampedHexLog;
        }

        return RecordingFormat.TimestampedTextLog;
    }

    private void OnStatsTick(DispatcherQueueTimer sender, object args)
    {
        UpdateTrafficDisplay();
        if (_workspace.Recorder.IsRecording)
        {
            UpdateRecordLabel();
        }
    }

    private void UpdateTrafficDisplay()
    {
        long rxBytes;
        long txBytes;
        double rxBytesPerSecond;
        double txBytesPerSecond;

        if (_workspace is IBusMonitorWorkspace bus)
        {
            var snapshot = bus.MonitorSession.Traffic;
            rxBytes = snapshot.CombinedRxBytes;
            txBytes = snapshot.ChannelA.TxBytes + snapshot.ChannelB.TxBytes;
            rxBytesPerSecond = snapshot.CombinedBytesPerSecond;
            txBytesPerSecond = 0;
        }
        else if (_workspace is ISessionWorkspace serial)
        {
            var snapshot = serial.Session.Traffic;
            rxBytes = snapshot.RxBytes;
            txBytes = snapshot.TxBytes;
            rxBytesPerSecond = snapshot.RxBytesPerSecond;
            txBytesPerSecond = snapshot.TxBytesPerSecond;
        }
        else
        {
            return;
        }

        if (rxBytes > _lastRxBytes)
        {
            _rxLedDecayTicks = 1;
        }
        else if (_rxLedDecayTicks > 0)
        {
            _rxLedDecayTicks--;
        }

        if (txBytes > _lastTxBytes)
        {
            _txLedDecayTicks = 1;
        }
        else if (_txLedDecayTicks > 0)
        {
            _txLedDecayTicks--;
        }

        _lastRxBytes = rxBytes;
        _lastTxBytes = txBytes;

        IsRxLedActive = _rxLedDecayTicks > 0;
        IsTxLedActive = _txLedDecayTicks > 0;

        TrafficText = FormatTraffic(rxBytesPerSecond, txBytesPerSecond, _workspace.Frames.Count);
        TrafficTotalsText = FormatTrafficTotals(rxBytes, txBytes);
    }

    private string FormatTraffic(double rxRate, double txRate, int frameCount) =>
        _localization.Format(
            "StatusStrip_TrafficFormat",
            FormatBytes((long)rxRate),
            FormatBytes((long)txRate),
            frameCount.ToString("N0", CultureInfo.CurrentCulture));

    private string FormatTrafficTotals(long rxBytes, long txBytes) =>
        _localization.Format("StatusStrip_TrafficTotalsFormat", FormatBytes(rxBytes), FormatBytes(txBytes));

    private void UpdateStateLabels()
    {
        IsConnected = SessionState == SessionState.Connected;
        IsReconnecting = SessionState == SessionState.Reconnecting;
        IsDisconnected = SessionState is SessionState.Disconnected or SessionState.Connecting;

        if (_workspace is IBusMonitorWorkspace bus)
        {
            StatusText = bus.MonitorSession.State switch
            {
                BusMonitorState.Monitoring => _localization.Format(
                    "Status_BusMonitoringFormat",
                    bus.MonitorSession.AliasA,
                    bus.MonitorSession.CurrentPortA?.PortName ?? string.Empty,
                    bus.MonitorSession.AliasB,
                    bus.MonitorSession.CurrentPortB?.PortName ?? string.Empty),
                BusMonitorState.Connecting => _localization.GetString("Status_BusConnecting"),
                BusMonitorState.DegradedReconnecting => _localization.GetString("Status_BusDegradedReconnecting"),
                _ => _localization.GetString("Status_Disconnected"),
            };

            return;
        }

        StatusText = SessionState switch
        {
            SessionState.Connected => _localization.Format(
                "Status_ConnectedFormat",
                (_workspace as ISessionWorkspace)?.Session.CurrentPort?.PortName ?? string.Empty),
            SessionState.Connecting => _localization.GetString("Status_Connecting"),
            SessionState.Reconnecting => _localization.Format("Status_ReconnectingFormat", Math.Max(1, ReconnectAttempt)),
            _ => _localization.GetString("Status_Disconnected"),
        };
    }

    private void UpdateRecordLabel()
    {
        IsRecording = _workspace.Recorder.IsRecording;
        RecordButtonText = IsRecording
            ? _localization.Format("StatusStrip_RecordActiveFormat", FormatBytes(_workspace.Recorder.WrittenBytes))
            : _localization.GetString("StatusStrip_RecordStart");
    }

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e) =>
        _dispatcher.Enqueue(() =>
        {
            SessionState = e.NewState;
            ReconnectAttempt = e.ReconnectAttempt;
            UpdateStateLabels();
        });

    private void OnForwarderStatusChanged(object? sender, ForwardEngineStatus status) =>
        _dispatcher.Enqueue(() => UpdateForwardingBadge(status.IsRunning, status.Rules));

    private void UpdateForwardingBadge(bool isRunning, IReadOnlyList<ForwardRuleSnapshot> rules)
    {
        var runningCount = 0;
        foreach (var rule in rules)
        {
            if (rule.State is ForwardRuleState.Listening or ForwardRuleState.Connecting or ForwardRuleState.Connected)
            {
                runningCount++;
            }
        }

        IsForwardingActive = isRunning && runningCount > 0;
        ForwardingBadgeText = _localization.Format("StatusStrip_ForwardingFormat", runningCount);
        ForwardingTooltip = _localization.GetString("StatusStrip_ForwardingTooltip");
    }

    private void RefreshForwardingBadge()
    {
        if (_workspace is ISessionWorkspace serial)
        {
            UpdateForwardingBadge(serial.Forwarder.IsRunning, serial.Forwarder.Snapshots);
        }
    }

    private void OnBusMonitorStateChanged(object? sender, BusMonitorStateChangedEventArgs e) =>
        _dispatcher.Enqueue(() =>
        {
            SessionState = TabWorkspaceOps.ToSessionState(e.NewState);
            ReconnectAttempt = e.NewState == BusMonitorState.DegradedReconnecting ? 1 : 0;
            UpdateStateLabels();
        });

    private void OnRecorderStateChanged(object? sender, EventArgs e) =>
        _dispatcher.Enqueue(UpdateRecordLabel);

    private void OnLanguageChanged(object? sender, string e) =>
        _dispatcher.Enqueue(() =>
        {
            UpdateStateLabels();
            UpdateRecordLabel();
            RefreshForwardingBadge();
            RefreshMcpStatus();
        });

    private void RefreshMcpStatus()
    {
        var settings = _mcpSettingsStore.Current;
        var status = _mcpHostManager.Status;

        IsMcpVisible = settings.IsEnabled;
        IsMcpPaused = status.IsEmergencyPaused;
        McpPauseButtonText = _localization.GetString(
            IsMcpPaused ? "McpStatus_Resume" : "McpStatus_Pause");
        McpPauseTooltip = _localization.GetString(
            IsMcpPaused ? "McpStatus_ResumeTooltip" : "McpStatus_PauseTooltip");

        if (!IsMcpVisible)
        {
            McpStatusText = string.Empty;
            McpStatusTooltip = string.Empty;
            return;
        }

        string detailTooltip;
        if (status.IsEmergencyPaused)
        {
            McpStatusText = _localization.GetString("McpStatus_Paused");
            detailTooltip = _localization.GetString("McpSettings_PausedWarning.Message");
        }
        else if (status.PipeRole == McpPipeHostRole.PipeConflictSquatted)
        {
            McpStatusText = _localization.GetString("McpStatus_PipeConflict");
            detailTooltip = _localization.GetString("McpSettings_SquatWarning.Message");
        }
        else if (status.PipeRole == McpPipeHostRole.Secondary)
        {
            McpStatusText = _localization.GetString("McpStatus_OtherWindow");
            detailTooltip = _localization.GetString("McpBadge_SecondaryTooltip");
        }
        else if (settings.EnableHttpTransport && !status.HttpRunning && !string.IsNullOrEmpty(status.LastError))
        {
            McpStatusText = _localization.GetString("McpStatus_HttpError");
            detailTooltip = McpStatusText;
        }
        else if (status.HttpRunning && status.HttpPort is int port)
        {
            var isLan = status.HttpBindMode == McpHttpBindMode.Lan;
            McpStatusText = _localization.Format(
                isLan ? "McpStatus_LanPortFormat" : "McpStatus_PortFormat",
                port);
            detailTooltip = _localization.Format(
                isLan ? "McpSettings_HttpRunningLanFormat" : "McpSettings_HttpRunningFormat",
                port);
        }
        else
        {
            McpStatusText = _localization.GetString("McpStatus_Label");
            detailTooltip = _localization.GetString("McpSettings_HostRolePrimary");
        }

        McpStatusTooltip = string.IsNullOrWhiteSpace(status.LastError)
            ? detailTooltip
            : $"{detailTooltip} — {status.LastError}";
    }

    private void OnMcpSettingsChanged(object? sender, McpSettings settings) =>
        _dispatcher.Enqueue(RefreshMcpStatus);

    private void OnMcpHostStatusChanged(object? sender, McpRuntimeStatus status) =>
        _dispatcher.Enqueue(RefreshMcpStatus);

    private (string? A, string? B) GetChannelAliases() =>
        _workspace is IBusMonitorWorkspace bus
            ? (bus.MonitorSession.AliasA, bus.MonitorSession.AliasB)
            : (null, null);

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        if (bytes < 1024L * 1024L)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:F1} KB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):F2} MB");
    }

    public void Dispose()
    {
        var timer = _statsTimer;
        _statsTimer = null;
        if (timer is not null)
        {
            _dispatcher.Enqueue(() =>
            {
                timer.Stop();
                timer.Tick -= OnStatsTick;
            });
        }

        if (_workspace is ISessionWorkspace serial)
        {
            serial.Session.StateChanged -= OnSessionStateChanged;
            serial.Forwarder.StatusChanged -= OnForwarderStatusChanged;
        }
        else if (_workspace is IBusMonitorWorkspace bus)
        {
            bus.MonitorSession.StateChanged -= OnBusMonitorStateChanged;
        }

        _workspace.Recorder.StateChanged -= OnRecorderStateChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
        _mcpSettingsStore.Changed -= OnMcpSettingsChanged;
        _mcpHostManager.StatusChanged -= OnMcpHostStatusChanged;
    }
}
