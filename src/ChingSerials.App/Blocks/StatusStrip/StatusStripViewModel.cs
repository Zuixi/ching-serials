using System.Globalization;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Blocks.StatusStrip;

public sealed partial class StatusStripViewModel : ObservableObject, IDisposable
{
    private readonly ISessionWorkspace _workspace;
    private readonly IFrameExporter _exporter;
    private readonly IStoragePaths _storagePaths;
    private readonly ILocalizationService _localization;
    private readonly IDialogService _dialogService;
    private readonly IUiDispatcher _dispatcher;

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

    public StatusStripViewModel(
        ISessionWorkspace workspace,
        IFrameExporter exporter,
        IStoragePaths storagePaths,
        ILocalizationService localization,
        IDialogService dialogService,
        IUiDispatcher dispatcher)
    {
        _workspace = workspace;
        _exporter = exporter;
        _storagePaths = storagePaths;
        _localization = localization;
        _dialogService = dialogService;
        _dispatcher = dispatcher;

        SessionState = SessionState.Disconnected;
        StatusText = string.Empty;
        IsDisconnected = true;
        TrafficText = FormatTraffic(0, 0, 0);
        TrafficTotalsText = FormatTrafficTotals(0, 0);
        RecordButtonText = string.Empty;

        _workspace.Session.StateChanged += OnSessionStateChanged;
        _workspace.Recorder.StateChanged += OnRecorderStateChanged;
        _localization.LanguageChanged += OnLanguageChanged;

        UpdateStateLabels();
        UpdateRecordLabel();
    }

    public bool IsPortableMode => _storagePaths.IsPortableMode;

    public void StartPolling(DispatcherQueue dispatcherQueue)
    {
        if (_statsTimer is not null)
        {
            return;
        }

        _statsTimer = dispatcherQueue.CreateTimer();
        _statsTimer.Interval = TimeSpan.FromMilliseconds(500);
        _statsTimer.Tick += OnStatsTick;
        _statsTimer.Start();
    }

    [RelayCommand]
    public void ResetCounters()
    {
        _workspace.Session.ResetCounters();
        _lastRxBytes = 0;
        _lastTxBytes = 0;
        UpdateTrafficDisplay();
    }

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

        choices[_localization.GetString("FileFilter_RawBinary")] = [".bin"];

        var filePath = await _dialogService.PickSaveFileAsync($"ching-serials-{stamp}", choices);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        var format = ResolveRecordingFormat(filePath);

        try
        {
            await _workspace.Recorder.StartAsync(filePath, format, _workspace.DisplayOptions.Encoding);
            UpdateRecordLabel();
        }
        catch (StorageException ex)
        {
            WeakReferenceMessenger.Default.Send(new ShowBannerMessage(
                _localization.GetString("Banner_RecordingErrorTitle"),
                ErrorMessageMapper.FormatStorageError(_localization, ex.Kind, ex.Message, ex.FilePath),
                InfoBarSeverity.Error));
        }
    }

    [RelayCommand]
    public async Task ExportAsync()
    {
        var snapshot = _workspace.Session.Frames.SnapshotAll();
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var choices = new Dictionary<string, IList<string>>
        {
            [_localization.GetString("FileFilter_ExportLog")] = [".log"],
            [_localization.GetString("FileFilter_ExportPlainText")] = [".txt"],
            [_localization.GetString("FileFilter_ExportCsv")] = [".csv"],
            [_localization.GetString("FileFilter_ExportBinary")] = [".bin"],
        };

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
        var options = new ExportOptions(
            Format: format,
            ViewMode: display.ViewMode,
            Encoding: display.Encoding,
            IncludeTx: display.ShowTxFrames,
            StripAnsi: true);

        try
        {
            await _exporter.ExportAsync(snapshot, filePath, options);
        }
        catch (StorageException ex)
        {
            WeakReferenceMessenger.Default.Send(new ShowBannerMessage(
                _localization.GetString("Banner_ErrorTitle"),
                ErrorMessageMapper.FormatStorageError(_localization, ex.Kind, ex.Message, ex.FilePath),
                InfoBarSeverity.Error));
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
        var snapshot = _workspace.Session.Traffic;
        if (snapshot.RxBytes > _lastRxBytes)
        {
            _rxLedDecayTicks = 1;
        }
        else if (_rxLedDecayTicks > 0)
        {
            _rxLedDecayTicks--;
        }

        if (snapshot.TxBytes > _lastTxBytes)
        {
            _txLedDecayTicks = 1;
        }
        else if (_txLedDecayTicks > 0)
        {
            _txLedDecayTicks--;
        }

        _lastRxBytes = snapshot.RxBytes;
        _lastTxBytes = snapshot.TxBytes;

        IsRxLedActive = _rxLedDecayTicks > 0;
        IsTxLedActive = _txLedDecayTicks > 0;

        TrafficText = FormatTraffic(
            snapshot.RxBytesPerSecond,
            snapshot.TxBytesPerSecond,
            _workspace.Session.Frames.Count);
        TrafficTotalsText = FormatTrafficTotals(snapshot.RxBytes, snapshot.TxBytes);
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

        StatusText = SessionState switch
        {
            SessionState.Connected => _localization.Format("Status_ConnectedFormat", _workspace.Session.CurrentPort?.PortName ?? string.Empty),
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

    private void OnRecorderStateChanged(object? sender, EventArgs e) =>
        _dispatcher.Enqueue(UpdateRecordLabel);

    private void OnLanguageChanged(object? sender, string e) =>
        _dispatcher.Enqueue(() =>
        {
            UpdateStateLabels();
            UpdateRecordLabel();
        });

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
        if (_statsTimer is not null)
        {
            _statsTimer.Stop();
            _statsTimer.Tick -= OnStatsTick;
            _statsTimer = null;
        }

        _workspace.Session.StateChanged -= OnSessionStateChanged;
        _workspace.Recorder.StateChanged -= OnRecorderStateChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
    }
}
