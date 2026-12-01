using System.Collections.ObjectModel;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Waveform;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using ScottPlot.WinUI;

namespace ChingSerials.App.Blocks.Waveform;

/// <summary>
/// Drives one <c>ScottPlot.WinUI.WinUIPlot</c> from a tab-scoped <see cref="IWaveformEngine"/>.
/// Injected <see cref="ITabWorkspaceBase"/> keeps this view reusable by a future BusMonitorHost.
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

    private static readonly double[] _timeWindowChoices = [5.0, 10.0, 30.0, 60.0, double.PositiveInfinity];

    private readonly ITabWorkspaceBase _workspace;
    private readonly IWaveformEngine _engine;
    private readonly ILocalizationService _localization;
    private readonly IDialogService _dialogService;
    private readonly IUiDispatcher _dispatcher;

    private WinUIPlot? _plotControl;
    private ScottPlot.Plot? _plot;
    private DispatcherQueueTimer? _timer;
    private ScottPlot.Plottables.VerticalLine? _crosshair;
    private bool _isDarkTheme;
    private bool _isAttached;
    private bool _isDisposed;

    [ObservableProperty]
    public partial bool IsPaused { get; set; }

    [ObservableProperty]
    public partial string PauseButtonLabel { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PauseGlyph { get; set; } = "\uE769";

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

        Channels = new ObservableCollection<WaveformChannelItem>();
        ChannelCapacity = _engine.CapacityPerChannel;
        UpdatePauseLabels();
        UpdateStatus(_engine.Status);

        _localization.LanguageChanged += OnLanguageChanged;
        _engine.ChannelsChanged += OnEngineChannelsChanged;
        _engine.StatusChanged += OnEngineStatusChanged;
        _workspace.CenterLayoutChanged += OnCenterLayoutChanged;
    }

    public ObservableCollection<WaveformChannelItem> Channels { get; }

    public bool IsCsvPrefixVisible => ProtocolIndex == (int)WaveformProtocolKind.CsvFireWater;

    public bool IsRegexVisible => ProtocolIndex == (int)WaveformProtocolKind.KeyValueRegex;

    public void AttachPlot(WinUIPlot plotControl)
    {
        ArgumentNullException.ThrowIfNull(plotControl);
        if (_isDisposed)
        {
            return;
        }

        if (_isAttached)
        {
            DetachPlot();
        }

        _plotControl = plotControl;
        _plot = plotControl.Plot;
        _isAttached = true;

        ConfigurePlotBase();
        RebuildAxes();
        RefreshSignalsFromChannels(force: true);
        ApplyTheme(plotControl.ActualTheme == ElementTheme.Dark);

        var queue = plotControl.DispatcherQueue;
        if (queue is not null)
        {
            _timer = queue.CreateTimer();
            _timer.Interval = TimeSpan.FromMilliseconds(TickIntervalMs);
            _timer.IsRepeating = true;
            _timer.Tick += OnTick;
        }

        UpdateTimerState();
    }

    public void DetachPlot()
    {
        if (!_isAttached)
        {
            return;
        }

        _isAttached = false;
        if (_timer is not null)
        {
            _timer.Stop();
            _timer.Tick -= OnTick;
            _timer = null;
        }

        // WinUI TabView unloads/reloads the view on every tab switch. Remove every plottable we
        // own so the next AttachPlot starts from a clean plot instead of stacking duplicates.
        DetachPlottables();
        _plot = null;
        _plotControl = null;
        _crosshair = null;
    }

    public void UpdateTimerState()
    {
        if (_timer is null)
        {
            return;
        }

        var shouldRun = _isAttached
            && !_isDisposed
            && _workspace.CenterLayout != CenterLayoutMode.LogOnly;
        if (shouldRun && !_timer.IsRunning)
        {
            _timer.Start();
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
            return;
        }

        // Resume restores live follow immediately, including after a paused manual pan/zoom.
        _autoFollowSuspended = false;
        if (_yScaleMode == WaveformYScaleMode.LockedManual)
        {
            // Do not rebuild axes: keep the current shared/independent layout and its spines.
            YScaleIndex = _isSharedAxisLayout
                ? (int)WaveformYScaleMode.SharedAxis
                : (int)WaveformYScaleMode.IndependentPerChannel;
        }

        CopyLatestWindows();
        UpdateAxisLimits();
        _plotControl?.Refresh();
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
        _xAxisMode = (WaveformXAxisMode)Math.Clamp(value, 0, 1);
        ResetRenderState();
        CopyLatestWindows();
        UpdateAxisLimits();
        _plotControl?.Refresh();
    }

    partial void OnYScaleIndexChanged(int value)
    {
        var mode = (WaveformYScaleMode)Math.Clamp(value, 0, 2);
        _yScaleMode = mode;
        _autoFollowSuspended = mode == WaveformYScaleMode.LockedManual;

        if (mode == WaveformYScaleMode.LockedManual)
        {
            // Manual pan/zoom must preserve the axes and their current limits; only stop following.
            UpdateAxisAppearance();
            _plotControl?.Refresh();
            return;
        }

        var useSharedLayout = mode == WaveformYScaleMode.SharedAxis;
        if (useSharedLayout != _isSharedAxisLayout)
        {
            _isSharedAxisLayout = useSharedLayout;
            RebuildAxes();
            UpdateYScale();
        }
        else
        {
            UpdateAxisAppearance();
            UpdateYScale();
        }

        _plotControl?.Refresh();
    }

    partial void OnWindowIndexChanged(int value)
    {
        UpdateAxisLimits();
        _plotControl?.Refresh();
    }

    [RelayCommand]
    public void AutoScaleY()
    {
        YScaleIndex = (int)WaveformYScaleMode.IndependentPerChannel;
        _autoFollowSuspended = false;
        RefreshSignalsFromChannels(force: true);
    }

    [RelayCommand]
    public void Clear()
    {
        _engine.Clear();
        ResetRenderState();
        Channels.Clear();
        HasChannels = false;
        CrosshairText = string.Empty;
        IsCrosshairActive = false;
        RefreshSignalsFromChannels(force: true);
        _plotControl?.Refresh();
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
        ChannelCapacity = _engine.CapacityPerChannel;
        _engine.Configure(options);
        ReallocateForCapacity();
        ResetRenderState();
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
        ResetRenderState();
        UpdateStatus(_engine.Status);
    }

    private void OnEngineChannelsChanged(object? sender, EventArgs e) =>
        _dispatcher.Enqueue(() => RefreshSignalsFromChannels(force: false));

    private void OnEngineStatusChanged(object? sender, WaveformEngineStatus status) =>
        _dispatcher.Enqueue(() => UpdateStatus(status));

    private void OnCenterLayoutChanged(object? sender, CenterLayoutMode mode) =>
        _dispatcher.Enqueue(() =>
        {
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
            UpdatePauseLabels();
            UpdateStatus(_engine.Status);
        });

    private void UpdateStatus(WaveformEngineStatus status)
    {
        StatusText = _localization.Format(
            "Waveform_StatusFormat",
            status.TotalRowsParsed,
            status.ChannelCount,
            status.ResyncCount,
            status.DroppedFramesCount);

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
        DetachPlot();
    }
}

