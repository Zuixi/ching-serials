using System.Collections.ObjectModel;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Waveform;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace ChingSerials.App.Blocks.Waveform;

/// <summary>
/// Drives one <see cref="AsyncWaveformPlotControl"/> from a tab-scoped <see cref="IWaveformEngine"/>.
/// Injected <see cref="ITabWorkspaceBase"/> keeps this view reusable by <see cref="BusMonitorHost"/>.
/// </summary>
public sealed partial class WaveformViewportViewModel : ObservableObject, IDisposable
{
    private const int TickIntervalMs = 33;
    private const int MaxChannels = IWaveformEngine.MaxChannels;

    private static readonly string[] _channelPalette =
    [
        "#4C78A8", "#F58518", "#54A24B", "#E45756", "#72B7B2", "#EECA3B", "#B279A2", "#FF9DA6",
        "#9D755D", "#BAB0AC", "#1F77B4", "#FF7F0E", "#2CA02C", "#D62728", "#9467BD", "#8C564B",
    ];

    private readonly ITabWorkspaceBase _workspace;
    private readonly IWaveformEngine _engine;
    private readonly ILocalizationService _localization;
    private readonly IDialogService _dialogService;
    private readonly IUiDispatcher _dispatcher;
    private WaveformPlotSurfaceState _surfaceState;

    private AsyncWaveformPlotControl? _plotControl;
    private DispatcherQueueTimer? _timer;
    private string? _renderFaultMessage;
    private bool _isDarkTheme;
    private bool _isAttached;
    private bool _isWorkerInitialized;
    private bool _isDisposed;

    [ObservableProperty]
    public partial bool IsPaused { get; set; }

    [ObservableProperty]
    public partial string PauseButtonLabel { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PauseGlyph { get; set; } = "\uE769";

    [ObservableProperty]
    public partial string ExportCsvLabel { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ExportPngLabel { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCsvPrefixVisible))]
    [NotifyPropertyChangedFor(nameof(IsRegexVisible))]
    public partial int ProtocolIndex { get; set; } = 1;

    [ObservableProperty]
    public partial int XAxisIndex { get; set; }

    [ObservableProperty]
    public partial int YScaleIndex { get; set; }

    [ObservableProperty]
    public partial int WindowIndex { get; set; } = 1;

    [ObservableProperty]
    public partial int SourceChannelIndex { get; set; }

    public bool IsBusMonitor => _workspace.Kind == TabKind.BusMonitor;

    [ObservableProperty]
    public partial string CsvPrefix { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CustomRegex { get; set; } = string.Empty;

    [ObservableProperty]
    public partial double ChannelCapacity { get; set; } = IWaveformEngine.DefaultCapacityPerChannel;

    [ObservableProperty]
    public partial string ConfigError { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasConfigError { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasChannels { get; set; }

    [ObservableProperty]
    public partial string CrosshairText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsCrosshairActive { get; set; }

    public WaveformViewportViewModel(
        ITabWorkspaceBase workspace,
        ILocalizationService localization,
        IDialogService dialogService,
        IUiDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(dispatcher);

        _workspace = workspace;
        _engine = workspace.Waveform;
        _localization = localization;
        _dialogService = dialogService;
        _dispatcher = dispatcher;
        _surfaceState = new WaveformPlotSurfaceState(_engine);

        Channels = new ObservableCollection<WaveformChannelItem>();
        ProtocolOptions = new ObservableCollection<string>();
        SourceChannelOptions = new ObservableCollection<string>();
        XAxisOptions = new ObservableCollection<string>();
        YScaleOptions = new ObservableCollection<string>();
        WindowOptions = new ObservableCollection<string>();
        RebuildLocalizedOptions();
        ChannelCapacity = _engine.CapacityPerChannel;
        UpdatePauseLabels();
        UpdateStatus(_engine.Status);

        _localization.LanguageChanged += OnLanguageChanged;
        _engine.ChannelsChanged += OnEngineChannelsChanged;
        _engine.StatusChanged += OnEngineStatusChanged;
        _workspace.CenterLayoutChanged += OnCenterLayoutChanged;
    }

    public ObservableCollection<WaveformChannelItem> Channels { get; }

    public ObservableCollection<string> ProtocolOptions { get; }

    public ObservableCollection<string> SourceChannelOptions { get; }

    public ObservableCollection<string> XAxisOptions { get; }

    public ObservableCollection<string> YScaleOptions { get; }

    public ObservableCollection<string> WindowOptions { get; }

    public bool IsCsvPrefixVisible => ProtocolIndex == (int)WaveformProtocolKind.CsvFireWater;

    public bool IsRegexVisible => ProtocolIndex == (int)WaveformProtocolKind.KeyValueRegex;

    public (string AutoScaleLabel, string ExportPngLabel) GetContextMenuLabels() =>
        (
            _localization.GetString("Waveform_AutoYButton.AutomationProperties.Name"),
            _localization.GetString("Waveform_ExportPngButton.AutomationProperties.Name")
        );

    public void AttachPlot(AsyncWaveformPlotControl plotControl)
    {
        ArgumentNullException.ThrowIfNull(plotControl);
        if (_isDisposed)
        {
            return;
        }

        if (_plotControl is not null && !ReferenceEquals(_plotControl, plotControl))
        {
            ShutdownPlotControl();
        }

        _plotControl = plotControl;
        _isAttached = true;
        _isDarkTheme = plotControl.ActualTheme == ElementTheme.Dark;

        var firstAttach = !_isWorkerInitialized;
        if (firstAttach)
        {
            _isWorkerInitialized = true;
            _renderFaultMessage = null;
            var surface = _surfaceState;
            plotControl.InitializeWorker(
                surface.OnDataTick,
                surface.BuildSnapshot,
                surface.BuildCrosshairReadout);

            var isDark = _isDarkTheme;
            var xAxisMode = _xAxisMode;
            var yScaleMode = _yScaleMode;
            var windowIndex = WindowIndex;
            var isPaused = IsPaused;

            plotControl.EnqueuePlotCommand((plot, _) =>
            {
                surface.ConfigureBase(plot, isDark);
                surface.SetXAxisMode(plot, xAxisMode);
                surface.SetYScaleMode(plot, yScaleMode);
                surface.SetWindowIndex(plot, windowIndex);
                surface.SetPaused(plot, isPaused, restoreAutoFollow: false);
            });
        }
        else
        {
            plotControl.ResumeRendering();
            var isDark = _isDarkTheme;
            EnqueueSurfaceCommand((surface, plot) => surface.ApplyTheme(plot, isDark));
        }

        // Preserve existing legend items (and in-progress rename text) on tab-switch resume.
        RefreshSignalsFromChannels(force: firstAttach);
        EnsureTimers(plotControl.DispatcherQueue);
        UpdateTimerState();
    }

    /// <summary>
    /// Called on WinUI <see cref="FrameworkElement.Unloaded"/> (including tab switches). Suspends
    /// UI timers and background rendering without tearing down the worker or plottables so switching
    /// back to this tab is instant and hidden tabs consume zero CPU.
    /// </summary>
    public void SuspendPlot()
    {
        if (!_isAttached)
        {
            return;
        }

        _isAttached = false;
        StopTimers();
        NotifyCrosshairExited();
        _plotControl?.SuspendRendering();
    }

    public void UpdateTimerState()
    {
        if (_timer is null)
        {
            return;
        }

        var shouldRun = _isAttached
            && !_isDisposed
            && _renderFaultMessage is null
            && _workspace.CenterLayout != CenterLayoutMode.LogOnly;
        if (shouldRun && !_timer.IsRunning)
        {
            _timer.Start();
            _plotControl?.RequestDataTick();
        }
        else if (!shouldRun && _timer.IsRunning)
        {
            _timer.Stop();
        }
    }

    [RelayCommand]
    public void TogglePause()
    {
        IsPaused = !IsPaused;
    }

    partial void OnIsPausedChanged(bool value)
    {
        UpdatePauseLabels();
        if (value)
        {
            EnqueueSurfaceCommand(
                (surface, plot) => surface.SetPaused(plot, paused: true, restoreAutoFollow: false),
                requestRender: false);
            return;
        }

        // Resume restores live follow immediately, including after a paused manual pan/zoom.
        if (_yScaleMode == WaveformYScaleMode.LockedManual)
        {
            // Keep the current shared/independent layout and its spines.
            YScaleIndex = _isSharedAxisLayout
                ? (int)WaveformYScaleMode.SharedAxis
                : (int)WaveformYScaleMode.IndependentPerChannel;
        }

        EnqueueSurfaceCommand(
            (surface, plot) => surface.SetPaused(plot, paused: false, restoreAutoFollow: true));
    }

    private void UpdatePauseLabels()
    {
        PauseButtonLabel = _localization.GetString(IsPaused ? "Waveform_ResumeLabel" : "Waveform_PauseLabel");
        PauseGlyph = IsPaused ? "\uE768" : "\uE769";
    }

    partial void OnProtocolIndexChanged(int value)
    {
        ApplyEngineConfiguration();
    }

    partial void OnSourceChannelIndexChanged(int value) => ApplyEngineConfiguration();

    private byte ResolveSourceChannelFilter() =>
        IsBusMonitor ? (byte)Math.Clamp(SourceChannelIndex, 0, 2) : (byte)0;

    partial void OnXAxisIndexChanged(int value)
    {
        var mode = (WaveformXAxisMode)Math.Clamp(value, 0, 1);
        _xAxisMode = mode;
        EnqueueSurfaceCommand((surface, plot) => surface.SetXAxisMode(plot, mode));
    }

    partial void OnYScaleIndexChanged(int value)
    {
        var mode = (WaveformYScaleMode)Math.Clamp(value, 0, 2);
        _yScaleMode = mode;
        if (mode != WaveformYScaleMode.LockedManual)
        {
            _isSharedAxisLayout = mode == WaveformYScaleMode.SharedAxis;
        }

        UpdateFocusIndicators();
        EnqueueSurfaceCommand((surface, plot) => surface.SetYScaleMode(plot, mode));
    }

    partial void OnWindowIndexChanged(int value)
    {
        var idx = value;
        EnqueueSurfaceCommand((surface, plot) => surface.SetWindowIndex(plot, idx));
    }

    [RelayCommand]
    public void AutoScaleY()
    {
        YScaleIndex = (int)WaveformYScaleMode.IndependentPerChannel;
        EnqueueSurfaceCommand((surface, plot) =>
            surface.SetYScaleMode(plot, WaveformYScaleMode.IndependentPerChannel));
        RefreshSignalsFromChannels(force: true);
    }

    [RelayCommand]
    public void Clear()
    {
        _engine.Clear();
        Channels.Clear();
        _channelInfos = [];
        HasChannels = false;
        NotifyCrosshairExited();
        EnqueueSurfaceCommand((surface, plot) => surface.ResetForClear(plot));
    }

    [RelayCommand]
    public void ApplyConfiguration()
    {
        var protocol = (WaveformProtocolKind)Math.Clamp(ProtocolIndex, 0, 2);
        var options = new WaveformParserOptions(
            protocol,
            TextEncodingKind.Utf8,
            string.IsNullOrWhiteSpace(CsvPrefix) ? null : CsvPrefix.Trim(),
            string.IsNullOrWhiteSpace(CustomRegex) ? null : CustomRegex.Trim(),
            ResolveSourceChannelFilter());

        _engine.SetCapacity((int)Math.Round(ChannelCapacity));
        var capacity = _engine.CapacityPerChannel;
        ChannelCapacity = capacity;
        _engine.Configure(options);
        EnqueueSurfaceCommand((surface, plot) => surface.ReallocateForCapacity(plot, capacity));
        UpdateStatus(_engine.Status);
    }

    private void ApplyEngineConfiguration()
    {
        var protocol = (WaveformProtocolKind)Math.Clamp(ProtocolIndex, 0, 2);
        var options = new WaveformParserOptions(
            protocol,
            TextEncodingKind.Utf8,
            string.IsNullOrWhiteSpace(CsvPrefix) ? null : CsvPrefix.Trim(),
            string.IsNullOrWhiteSpace(CustomRegex) ? null : CustomRegex.Trim(),
            ResolveSourceChannelFilter());
        _engine.Configure(options);
        EnqueueSurfaceCommand((surface, _) => surface.ResetRenderState());
        UpdateStatus(_engine.Status);
    }

    private void EnsureTimers(DispatcherQueue? queue)
    {
        if (queue is null || _timer is not null)
        {
            return;
        }

        _timer = queue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(TickIntervalMs);
        _timer.IsRepeating = true;
        _timer.Tick += OnTick;
    }

    private void StopTimers() => _timer?.Stop();

    private void ShutdownPlotControl()
    {
        _isAttached = false;
        _isWorkerInitialized = false;

        if (_timer is not null)
        {
            _timer.Stop();
            _timer.Tick -= OnTick;
            _timer = null;
        }

        _plotControl?.Shutdown();
        _plotControl = null;

        // Swap to a fresh surface state instead of mutating the previous one from the UI thread
        // while the retiring background worker may still be finishing its final frame.
        _surfaceState = new WaveformPlotSurfaceState(_engine);
    }

    private void EnqueueSurfaceCommand(Action<WaveformPlotSurfaceState, ScottPlot.Plot> action, bool requestRender = true)
    {
        var surface = _surfaceState;
        _plotControl?.EnqueuePlotCommand((plot, _) => action(surface, plot), requestRender);
    }

    private void OnEngineChannelsChanged(object? sender, EventArgs e) =>
        _dispatcher.Enqueue(() =>
        {
            if (!_isDisposed)
            {
                RefreshSignalsFromChannels(force: false);
            }
        });

    private void OnEngineStatusChanged(object? sender, WaveformEngineStatus status) =>
        _dispatcher.Enqueue(() =>
        {
            if (!_isDisposed)
            {
                UpdateStatus(status);
            }
        });

    private void OnCenterLayoutChanged(object? sender, CenterLayoutMode mode) =>
        _dispatcher.Enqueue(() =>
        {
            if (_isDisposed)
            {
                return;
            }

            UpdateTimerState();
            if (mode != CenterLayoutMode.LogOnly)
            {
                // Coming back from LogOnly: the engine was disabled, so resync any existing channels.
                RefreshSignalsFromChannels(force: false);
            }
        });

    private void OnLanguageChanged(object? sender, string language) =>
        _dispatcher.Enqueue(() =>
        {
            if (_isDisposed)
            {
                return;
            }

            RebuildLocalizedOptions();
            UpdatePauseLabels();
            UpdateStatus(_engine.Status);
        });

    private void RebuildLocalizedOptions()
    {
        ReplaceOptions(
            ProtocolOptions,
            _localization.GetString("Waveform_ProtocolCsv.Content"),
            _localization.GetString("Waveform_ProtocolKeyValue.Content"),
            _localization.GetString("Waveform_ProtocolJustFloat.Content"));
        ReplaceOptions(
            SourceChannelOptions,
            _localization.GetString("Waveform_SourceAll.Content"),
            _localization.GetString("Waveform_SourceA.Content"),
            _localization.GetString("Waveform_SourceB.Content"));
        ReplaceOptions(
            XAxisOptions,
            _localization.GetString("Waveform_XAxisTime.Content"),
            _localization.GetString("Waveform_XAxisSampleIndex.Content"));
        ReplaceOptions(
            YScaleOptions,
            _localization.GetString("Waveform_YScaleIndependent.Content"),
            _localization.GetString("Waveform_YScaleShared.Content"),
            _localization.GetString("Waveform_YScaleLocked.Content"));
        ReplaceOptions(
            WindowOptions,
            _localization.GetString("Waveform_Window5s.Content"),
            _localization.GetString("Waveform_Window10s.Content"),
            _localization.GetString("Waveform_Window30s.Content"),
            _localization.GetString("Waveform_Window60s.Content"),
            _localization.GetString("Waveform_WindowAll.Content"));
        ExportCsvLabel = _localization.GetString("Waveform_ExportCsvButton.AutomationProperties.Name");
        ExportPngLabel = _localization.GetString("Waveform_ExportPngButton.AutomationProperties.Name");
    }

    private static void ReplaceOptions(ObservableCollection<string> target, params string[] items)
    {
        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }

    internal void NotifyRenderWorkerFaulted(Exception exception)
    {
        if (_isDisposed)
        {
            return;
        }

        _renderFaultMessage = string.IsNullOrWhiteSpace(exception.Message)
            ? exception.GetType().Name
            : exception.Message;
        StopTimers();
        UpdateStatus(_engine.Status);
    }

    private void UpdateStatus(WaveformEngineStatus status)
    {
        var formatted = _renderFaultMessage is not null
            ? _localization.Format("Waveform_RenderFaultedFormat", _renderFaultMessage)
            : _localization.Format(
                "Waveform_StatusFormat",
                status.TotalRowsParsed,
                status.ChannelCount,
                status.ResyncCount,
                status.DroppedFramesCount);
        if (!string.Equals(StatusText, formatted, StringComparison.Ordinal))
        {
            StatusText = formatted;
        }

        var error = status.LastParserError;
        if (!string.IsNullOrWhiteSpace(error))
        {
            ConfigError = _localization.Format("Waveform_RegexErrorFormat", error);
            HasConfigError = true;
        }
        else if (HasConfigError)
        {
            ConfigError = string.Empty;
            HasConfigError = false;
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _localization.LanguageChanged -= OnLanguageChanged;
        _engine.ChannelsChanged -= OnEngineChannelsChanged;
        _engine.StatusChanged -= OnEngineStatusChanged;
        _workspace.CenterLayoutChanged -= OnCenterLayoutChanged;
        ShutdownPlotControl();
    }
}
