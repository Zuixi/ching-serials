using ChingSerials.Core.Waveform;
using ScottPlot;
using ScottPlot.AxisPanels;
using ScottPlot.Plottables;

namespace ChingSerials.App.Blocks.Waveform;

internal readonly record struct ChannelRenderDescriptor(
    string Key,
    string DisplayName,
    Color PlotColor,
    bool IsVisible);

/// <summary>
/// Worker-owned plot plottables, axes, and contiguous sample arrays. Every method runs strictly
/// on <see cref="WaveformRenderWorker"/> so neither rendering nor crosshair binary-search ever
/// contends with the UI thread.
/// </summary>
internal sealed class WaveformPlotSurfaceState
{
    private const int MaxChannels = IWaveformEngine.MaxChannels;
    private static readonly double[] _timeWindowChoices = [5.0, 10.0, 30.0, 60.0, double.PositiveInfinity];

    private readonly IWaveformEngine _engine;

    private readonly SignalXY?[] _signals = new SignalXY?[MaxChannels];
    private readonly double[]?[] _xs = new double[MaxChannels][];
    private readonly double[]?[] _ys = new double[MaxChannels][];
    private readonly IYAxis?[] _axes = new IYAxis?[MaxChannels];
    private readonly AxisBase?[] _axisBases = new AxisBase?[MaxChannels];
    private readonly long[] _lastRenderedSeq = new long[MaxChannels];
    private readonly int[] _renderedCounts = new int[MaxChannels];
    private readonly double[] _latestValuesScratch = new double[MaxChannels];
    private readonly bool[] _hasLatestValueScratch = new bool[MaxChannels];

    private ChannelRenderDescriptor[] _channels = [];
    private WaveformXAxisMode _xAxisMode = WaveformXAxisMode.TimeSeconds;
    private WaveformYScaleMode _yScaleMode = WaveformYScaleMode.IndependentPerChannel;
    private int _windowIndex = 1;
    private int _focusedChannelIndex;
    private bool _isSharedAxisLayout;
    private bool _autoFollowSuspended;
    private bool _isPaused;
    private bool _isDarkTheme;
    private bool _isBaseConfigured;
    private double _earliestX = double.NaN;
    private double _latestX = double.NaN;

    public WaveformPlotSurfaceState(IWaveformEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
        ResetRenderState();
    }

    public void ConfigureBase(Plot plot, bool isDark)
    {
        _isDarkTheme = isDark;
        if (!_isBaseConfigured)
        {
            plot.Axes.Bottom.Label.Text = string.Empty;
            plot.Axes.Left.Label.Text = string.Empty;
            _isBaseConfigured = true;
        }

        ApplyThemeColors(plot);
    }

    public void ApplyTheme(Plot plot, bool isDark)
    {
        _isDarkTheme = isDark;
        ApplyThemeColors(plot);
    }

    public void SetPaused(Plot plot, bool paused, bool restoreAutoFollow)
    {
        _isPaused = paused;
        if (paused)
        {
            return;
        }

        if (restoreAutoFollow)
        {
            _autoFollowSuspended = false;
            if (_yScaleMode == WaveformYScaleMode.LockedManual)
            {
                _yScaleMode = _isSharedAxisLayout
                    ? WaveformYScaleMode.SharedAxis
                    : WaveformYScaleMode.IndependentPerChannel;
            }
        }

        CopyLatestWindows(plot, forceAxisUpdate: true);
        UpdateAxisLimits(plot);
    }

    public void SetXAxisMode(Plot plot, WaveformXAxisMode mode)
    {
        _xAxisMode = mode;
        ResetRenderState();
        CopyLatestWindows(plot, forceAxisUpdate: true);
        UpdateAxisLimits(plot);
    }

    public void SetYScaleMode(Plot plot, WaveformYScaleMode mode)
    {
        _yScaleMode = mode;
        _autoFollowSuspended = mode == WaveformYScaleMode.LockedManual;

        if (mode == WaveformYScaleMode.LockedManual)
        {
            UpdateAxisAppearance(plot);
            return;
        }

        var useSharedLayout = mode == WaveformYScaleMode.SharedAxis;
        if (useSharedLayout != _isSharedAxisLayout)
        {
            _isSharedAxisLayout = useSharedLayout;
            RebuildAxes(plot);
            UpdateYScale(plot);
        }
        else
        {
            UpdateAxisAppearance(plot);
            UpdateYScale(plot);
        }

        UpdateAxisLimits(plot);
    }

    public void SetWindowIndex(Plot plot, int windowIndex)
    {
        _windowIndex = Math.Clamp(windowIndex, 0, _timeWindowChoices.Length - 1);
        UpdateAxisLimits(plot);
    }

    public void SetFocusedChannel(Plot plot, int index)
    {
        if (index < 0 || index >= _channels.Length)
        {
            return;
        }

        _focusedChannelIndex = index;
        UpdateAxisAppearance(plot);
    }

    public void SetChannelVisibility(Plot plot, int index, bool isVisible)
    {
        if (index < 0 || index >= _channels.Length)
        {
            return;
        }

        _channels[index] = _channels[index] with { IsVisible = isVisible };
        if (_signals[index] is { } sig)
        {
            sig.IsVisible = isVisible && _renderedCounts[index] > 0;
        }

        if (!_autoFollowSuspended && _yScaleMode != WaveformYScaleMode.LockedManual)
        {
            UpdateYScale(plot);
        }
    }

    public void SetChannelDisplayName(Plot plot, int index, string displayName)
    {
        if (index < 0 || index >= _channels.Length)
        {
            return;
        }

        _channels[index] = _channels[index] with { DisplayName = displayName };
        UpdateAxisAppearance(plot);
    }

    public void SyncChannels(Plot plot, ChannelRenderDescriptor[] channels, bool structureChanged)
    {
        _channels = channels;
        if (channels.Length == 0)
        {
            RemoveAllSignals(plot);
            RebuildAxes(plot);
            return;
        }

        if (structureChanged)
        {
            RemoveStaleSignals(plot, channels.Length);
            EnsureSignals(plot, channels);
            RebuildAxes(plot);
        }
        else
        {
            EnsureSignals(plot, channels);
            UpdateAxisAppearance(plot);
        }

        if (!_isPaused)
        {
            CopyLatestWindows(plot, forceAxisUpdate: true);
            UpdateAxisLimits(plot);
        }
    }

    public void ReallocateForCapacity(Plot plot, int capacity)
    {
        for (var i = 0; i < MaxChannels; i++)
        {
            if (_signals[i] is not { } sig || _xs[i]?.Length == capacity)
            {
                continue;
            }

            _xs[i] = new double[capacity];
            _ys[i] = new double[capacity];
            sig.Data = new ScottPlot.DataSources.SignalXYSourceDoubleArray(_xs[i]!, _ys[i]!);
            sig.MinRenderIndex = 0;
            sig.MaxRenderIndex = 0;
        }

        ResetRenderState();
    }

    public void ResetForClear(Plot plot)
    {
        _channels = [];
        RemoveAllSignals(plot);
        RebuildAxes(plot);
        _earliestX = double.NaN;
        _latestX = double.NaN;
    }

    /// <summary>
    /// Drops references to all plottables, axes, and sample buffers owned by a disposed
    /// <see cref="Plot"/> so re-attaching a fresh plot control recreates every signal cleanly.
    /// </summary>
    public void ResetForNewPlot()
    {
        _channels = [];
        Array.Clear(_signals);
        Array.Clear(_axes);
        Array.Clear(_axisBases);
        Array.Clear(_xs);
        Array.Clear(_ys);
        Array.Clear(_hasLatestValueScratch);
        Array.Clear(_latestValuesScratch);
        ResetRenderState();
        _isBaseConfigured = false;
        _earliestX = double.NaN;
        _latestX = double.NaN;
    }

    public void ResetRenderState()
    {
        for (var i = 0; i < MaxChannels; i++)
        {
            _lastRenderedSeq[i] = -1;
            _renderedCounts[i] = 0;
        }
    }

    public bool OnDataTick(Plot plot)
    {
        if (_isPaused || _channels.Length == 0)
        {
            return false;
        }

        var changed = CopyLatestWindows(plot, forceAxisUpdate: false);
        if (!changed)
        {
            return false;
        }

        UpdateAxisLimits(plot);
        return true;
    }

    public PlotFrameSnapshot BuildSnapshot(Plot plot, float scale)
    {
        var count = _channels.Length;
        var latestValues = count > 0 ? new double[count] : [];
        var hasLatest = count > 0 ? new bool[count] : [];
        for (var i = 0; i < count; i++)
        {
            latestValues[i] = _latestValuesScratch[i];
            hasLatest[i] = _hasLatestValueScratch[i];
        }

        var dataRect = plot.RenderManager.LastRender.DataRect;
        var xMin = plot.Axes.Bottom.Min;
        var xMax = plot.Axes.Bottom.Max;

        return new PlotFrameSnapshot(
            DataRect: dataRect,
            XMin: xMin,
            XMax: xMax,
            DisplayScale: scale,
            ChannelCount: count,
            LatestValues: latestValues,
            HasLatestValue: hasLatest);
    }

    /// <summary>
    /// Binary-searches each channel's latest contiguous sample window for the sample nearest to
    /// <paramref name="x"/>. Runs exclusively on the worker thread (lock-free from the UI thread).
    /// </summary>
    public CrosshairReadoutSnapshot BuildCrosshairReadout(double x)
    {
        var count = Math.Min(_channels.Length, MaxChannels);
        if (count == 0)
        {
            return new CrosshairReadoutSnapshot(x, [], []);
        }

        var values = new double[count];
        var hasValues = new bool[count];
        for (var i = 0; i < count; i++)
        {
            var xs = _xs[i];
            var ys = _ys[i];
            var sampleCount = _renderedCounts[i];
            if (xs is null || ys is null || sampleCount <= 0 || !_channels[i].IsVisible)
            {
                values[i] = double.NaN;
                hasValues[i] = false;
                continue;
            }

            var nearestIndex = FindNearestIndex(xs.AsSpan(0, sampleCount), x);
            values[i] = ys[nearestIndex];
            hasValues[i] = true;
        }

        return new CrosshairReadoutSnapshot(x, values, hasValues);
    }

    internal static int FindNearestIndex(ReadOnlySpan<double> xs, double x)
    {
        var low = 0;
        var high = xs.Length - 1;
        while (low < high)
        {
            var mid = low + ((high - low) / 2);
            if (xs[mid] < x)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        if (low > 0 && Math.Abs(xs[low - 1] - x) <= Math.Abs(xs[low] - x))
        {
            return low - 1;
        }

        return low;
    }

    private bool CopyLatestWindows(Plot plot, bool forceAxisUpdate)
    {
        var anyVisible = false;
        var changed = false;
        var minX = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var channelCount = Math.Min(_channels.Length, MaxChannels);

        for (var i = 0; i < channelCount; i++)
        {
            var sig = _signals[i];
            var xs = _xs[i];
            var ys = _ys[i];
            if (sig is null || xs is null || ys is null)
            {
                _hasLatestValueScratch[i] = false;
                continue;
            }

            var count = _engine.CopyOrderedWindow(i, xs, ys, _xAxisMode, out var latestSeq);
            _renderedCounts[i] = count;
            if (count == 0)
            {
                // ScottPlot 5.1.59 throws for MaxRenderIndex == -1; hide the empty plottable instead.
                sig.IsVisible = false;
                sig.MinRenderIndex = 0;
                sig.MaxRenderIndex = 0;
                _hasLatestValueScratch[i] = false;
                continue;
            }

            if (latestSeq != _lastRenderedSeq[i])
            {
                changed = true;
                _lastRenderedSeq[i] = latestSeq;
            }

            var visible = _channels[i].IsVisible;
            sig.MinRenderIndex = 0;
            sig.MaxRenderIndex = count - 1;
            sig.IsVisible = visible;
            anyVisible |= visible;

            _latestValuesScratch[i] = ys[count - 1];
            _hasLatestValueScratch[i] = true;
            minX = Math.Min(minX, xs[0]);
            maxX = Math.Max(maxX, xs[count - 1]);
        }

        if (!anyVisible || (!changed && !forceAxisUpdate))
        {
            return changed;
        }

        _earliestX = minX;
        _latestX = maxX;
        if (!_autoFollowSuspended && _yScaleMode != WaveformYScaleMode.LockedManual)
        {
            UpdateYScale(plot);
        }

        return true;
    }

    private void UpdateAxisLimits(Plot plot)
    {
        if (!double.IsFinite(_latestX) || !double.IsFinite(_earliestX))
        {
            return;
        }

        if (_autoFollowSuspended || _yScaleMode == WaveformYScaleMode.LockedManual)
        {
            return;
        }

        var span = _timeWindowChoices[Math.Clamp(_windowIndex, 0, _timeWindowChoices.Length - 1)];
        if (double.IsPositiveInfinity(span))
        {
            var padding = Math.Max((_latestX - _earliestX) * 0.02, 0.001);
            plot.Axes.SetLimitsX(_earliestX - padding, _latestX + padding);
            return;
        }

        var scaledSpan = _xAxisMode == WaveformXAxisMode.SampleIndex ? span * 200.0 : span;
        plot.Axes.SetLimitsX(_latestX - scaledSpan, _latestX);
    }

    private void UpdateYScale(Plot plot)
    {
        if (_isSharedAxisLayout)
        {
            plot.Axes.AutoScaleY(plot.Axes.Left);
            return;
        }

        var channelCount = Math.Min(_channels.Length, MaxChannels);
        for (var i = 0; i < channelCount; i++)
        {
            if (_signals[i] is { IsVisible: true } && _axes[i] is { } axis)
            {
                plot.Axes.AutoScaleY(axis);
            }
        }
    }

    private void RebuildAxes(Plot plot)
    {
        for (var i = 1; i < MaxChannels; i++)
        {
            if (_axes[i] is { } existing)
            {
                plot.Axes.Remove(existing);
            }

            _axes[i] = null;
            _axisBases[i] = null;
        }

        var channelCount = Math.Min(_channels.Length, MaxChannels);
        _axes[0] = plot.Axes.Left;
        _axisBases[0] = plot.Axes.Left as AxisBase;

        if (!_isSharedAxisLayout)
        {
            for (var i = 1; i < channelCount; i++)
            {
                var axis = plot.Axes.AddLeftAxis();
                _axes[i] = axis;
                _axisBases[i] = axis as AxisBase;
            }
        }

        if (_focusedChannelIndex >= channelCount)
        {
            _focusedChannelIndex = 0;
        }

        for (var i = 0; i < channelCount; i++)
        {
            if (_signals[i] is { } sig)
            {
                sig.Axes.YAxis = _isSharedAxisLayout
                    ? plot.Axes.Left
                    : _axes[i] ?? plot.Axes.Left;
            }
        }

        UpdateAxisAppearance(plot);
        ApplyThemeColors(plot);
    }

    private void UpdateAxisAppearance(Plot plot)
    {
        var channelCount = Math.Min(_channels.Length, MaxChannels);
        var foreground = _isDarkTheme ? new Color(230, 230, 230) : new Color(32, 32, 32);

        for (var i = 0; i < channelCount; i++)
        {
            var descriptor = _channels[i];
            var focused = !_isSharedAxisLayout && i == _focusedChannelIndex;
            if (_axisBases[i] is { } axis)
            {
                axis.IsVisible = focused;
                axis.LabelText = focused ? descriptor.DisplayName : string.Empty;
                axis.LabelStyle.ForeColor = descriptor.PlotColor;
            }

            if (_signals[i] is { } sig)
            {
                sig.LegendText = descriptor.DisplayName;
                sig.IsVisible = sig.MaxRenderIndex >= 0 && descriptor.IsVisible && _renderedCounts[i] > 0;
            }
        }

        if (_isSharedAxisLayout && plot.Axes.Left is AxisBase shared)
        {
            shared.IsVisible = true;
            shared.LabelText = string.Empty;
            shared.TickLabelStyle.ForeColor = foreground;
        }

        plot.Grid.YAxis = _axes[_focusedChannelIndex] ?? plot.Axes.Left;
    }

    private void ApplyThemeColors(Plot plot)
    {
        var foreground = _isDarkTheme ? new Color(230, 230, 230) : new Color(32, 32, 32);
        var gridColor = _isDarkTheme ? new Color(255, 255, 255, 30) : new Color(0, 0, 0, 28);
        plot.FigureBackground.Color = _isDarkTheme ? new Color(30, 30, 30) : new Color(255, 255, 255);
        plot.DataBackground.Color = _isDarkTheme ? new Color(20, 20, 20) : new Color(250, 250, 250);
        plot.Grid.LineColor = gridColor;
        plot.Grid.MajorLineColor = gridColor;
        plot.Grid.MinorLineColor = _isDarkTheme ? new Color(255, 255, 255, 14) : new Color(0, 0, 0, 12);

        if (plot.Axes.Bottom is AxisBase bottom)
        {
            bottom.TickLabelStyle.ForeColor = foreground;
            bottom.LabelStyle.ForeColor = foreground;
        }

        if (plot.Axes.Left is AxisBase left)
        {
            left.TickLabelStyle.ForeColor = foreground;
            left.LabelStyle.ForeColor = foreground;
        }

        for (var i = 1; i < MaxChannels; i++)
        {
            if (_axisBases[i] is { } axis && i != _focusedChannelIndex)
            {
                axis.TickLabelStyle.ForeColor = foreground;
            }
        }
    }

    private void EnsureSignals(Plot plot, ChannelRenderDescriptor[] channels)
    {
        var capacity = _engine.CapacityPerChannel;
        var count = Math.Min(channels.Length, MaxChannels);
        for (var i = 0; i < count; i++)
        {
            if (_xs[i] is null || _xs[i]!.Length != capacity)
            {
                _xs[i] = new double[capacity];
                _ys[i] = new double[capacity];
                if (_signals[i] is { } existing)
                {
                    existing.Data = new ScottPlot.DataSources.SignalXYSourceDoubleArray(_xs[i]!, _ys[i]!);
                }
            }

            if (_signals[i] is null)
            {
                var sig = plot.Add.SignalXY(_xs[i]!, _ys[i]!, channels[i].PlotColor);
                sig.LineWidth = 1.4f;
                sig.MarkerSize = 0;
                sig.LegendText = channels[i].DisplayName;
                sig.IsVisible = false;
                sig.MinRenderIndex = 0;
                sig.MaxRenderIndex = 0;
                _signals[i] = sig;
                _renderedCounts[i] = 0;
                _lastRenderedSeq[i] = -1;
            }
        }
    }

    private void RemoveStaleSignals(Plot plot, int keepCount)
    {
        for (var i = keepCount; i < MaxChannels; i++)
        {
            if (_signals[i] is { } sig)
            {
                plot.Remove(sig);
                _signals[i] = null;
                _xs[i] = null;
                _ys[i] = null;
            }

            _renderedCounts[i] = 0;
            _lastRenderedSeq[i] = -1;
            _hasLatestValueScratch[i] = false;
        }
    }

    private void RemoveAllSignals(Plot plot)
    {
        for (var i = 0; i < MaxChannels; i++)
        {
            if (_signals[i] is { } sig)
            {
                plot.Remove(sig);
                _signals[i] = null;
            }

            _xs[i] = null;
            _ys[i] = null;
            _renderedCounts[i] = 0;
            _lastRenderedSeq[i] = -1;
            _hasLatestValueScratch[i] = false;
        }
    }
}
