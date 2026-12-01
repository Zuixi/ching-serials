using ChingSerials.Core.Waveform;
using ScottPlot;
using ScottPlot.AxisPanels;
using ScottPlot.Plottables;

namespace ChingSerials.App.Blocks.Waveform;

public sealed partial class WaveformViewportViewModel
{
    private readonly SignalXY?[] _signals = new SignalXY?[MaxChannels];
    private readonly double[]?[] _xs = new double[MaxChannels][];
    private readonly double[]?[] _ys = new double[MaxChannels][];
    private readonly IYAxis?[] _axes = new IYAxis?[MaxChannels];
    private readonly AxisBase?[] _axisBases = new AxisBase?[MaxChannels];
    private readonly long[] _lastRenderedSeq = new long[MaxChannels];
    private readonly int[] _renderedCounts = new int[MaxChannels];

    private WaveformXAxisMode _xAxisMode = WaveformXAxisMode.TimeSeconds;
    private WaveformYScaleMode _yScaleMode = WaveformYScaleMode.IndependentPerChannel;
    private bool _autoFollowSuspended;
    private bool _isSharedAxisLayout;
    private int _focusedChannelIndex;
    private double _earliestX = double.NaN;
    private double _latestX = double.NaN;

    private void ConfigurePlotBase()
    {
        if (_plot is null)
        {
            return;
        }

        _plot.Axes.Bottom.Label.Text = string.Empty;
        _plot.Axes.Left.Label.Text = string.Empty;
        _crosshair = _plot.Add.VerticalLine(0);
        _crosshair.IsVisible = false;
        _crosshair.LineWidth = 1;
        _crosshair.LinePattern = LinePattern.Dashed;
        _crosshair.ExcludeFromLegend = true;
        ApplyThemeColors();
    }

    public void ApplyTheme(bool isDark)
    {
        _isDarkTheme = isDark;
        if (_plot is null)
        {
            return;
        }

        ApplyThemeColors();
        _plotControl?.Refresh();
    }

    private void ApplyThemeColors()
    {
        if (_plot is null)
        {
            return;
        }

        var foreground = _isDarkTheme ? new Color(230, 230, 230) : new Color(32, 32, 32);
        var gridColor = _isDarkTheme ? new Color(255, 255, 255, 30) : new Color(0, 0, 0, 28);
        _plot.FigureBackground.Color = _isDarkTheme ? new Color(30, 30, 30) : new Color(255, 255, 255);
        _plot.DataBackground.Color = _isDarkTheme ? new Color(20, 20, 20) : new Color(250, 250, 250);
        _plot.Grid.LineColor = gridColor;
        _plot.Grid.MajorLineColor = gridColor;
        _plot.Grid.MinorLineColor = _isDarkTheme ? new Color(255, 255, 255, 14) : new Color(0, 0, 0, 12);

        if (_plot.Axes.Bottom is AxisBase bottom)
        {
            bottom.TickLabelStyle.ForeColor = foreground;
            bottom.LabelStyle.ForeColor = foreground;
        }

        if (_plot.Axes.Left is AxisBase left)
        {
            left.TickLabelStyle.ForeColor = foreground;
            left.LabelStyle.ForeColor = foreground;
        }

        if (_crosshair is not null)
        {
            _crosshair.LineColor = _isDarkTheme ? new Color(200, 200, 200) : new Color(90, 90, 90);
        }

        for (var i = 1; i < MaxChannels; i++)
        {
            if (_axisBases[i] is { } axis && i != _focusedChannelIndex)
            {
                axis.TickLabelStyle.ForeColor = foreground;
            }
        }
    }

    private void OnTick(object? sender, object e)
    {
        if (_isDisposed || _plot is null || _plotControl is null || _channelInfos.Count == 0)
        {
            return;
        }

        if (IsPaused)
        {
            return;
        }

        var changed = CopyLatestWindows();
        if (!changed)
        {
            return;
        }

        UpdateAxisLimits();
        _plotControl.Refresh();
    }

    private bool CopyLatestWindows()
    {
        if (_plot is null)
        {
            return false;
        }

        var anyVisible = false;
        var changed = false;
        var minX = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;

        var channelCount = Math.Min(_channelInfos.Count, MaxChannels);
        for (var i = 0; i < channelCount; i++)
        {
            var sig = _signals[i];
            var xs = _xs[i];
            var ys = _ys[i];
            if (sig is null || xs is null || ys is null)
            {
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
                continue;
            }

            if (latestSeq != _lastRenderedSeq[i])
            {
                changed = true;
                _lastRenderedSeq[i] = latestSeq;
            }

            if (i >= Channels.Count)
            {
                continue;
            }

            var item = Channels[i];
            sig.MinRenderIndex = 0;
            sig.MaxRenderIndex = count - 1;
            sig.IsVisible = item.IsVisible;
            anyVisible |= item.IsVisible;

            item.LatestValueText = FormatValue(ys[count - 1]);
            minX = Math.Min(minX, xs[0]);
            maxX = Math.Max(maxX, xs[count - 1]);
        }

        if (!anyVisible || !changed)
        {
            return changed;
        }

        _earliestX = minX;
        _latestX = maxX;
        if (!_autoFollowSuspended && _yScaleMode != WaveformYScaleMode.LockedManual)
        {
            UpdateYScale();
        }

        return true;
    }

    private void UpdateAxisLimits()
    {
        if (_plot is null || !double.IsFinite(_latestX) || !double.IsFinite(_earliestX))
        {
            return;
        }

        if (_autoFollowSuspended || _yScaleMode == WaveformYScaleMode.LockedManual)
        {
            return;
        }

        var span = _timeWindowChoices[Math.Clamp(WindowIndex, 0, _timeWindowChoices.Length - 1)];
        if (double.IsPositiveInfinity(span))
        {
            var padding = Math.Max((_latestX - _earliestX) * 0.02, 0.001);
            _plot.Axes.SetLimitsX(_earliestX - padding, _latestX + padding);
            return;
        }

        var scaledSpan = _xAxisMode == WaveformXAxisMode.SampleIndex ? span * 200.0 : span;
        _plot.Axes.SetLimitsX(_latestX - scaledSpan, _latestX);
    }

    private void UpdateYScale()
    {
        if (_plot is null)
        {
            return;
        }

        if (_isSharedAxisLayout)
        {
            _plot.Axes.AutoScaleY(_plot.Axes.Left);
            return;
        }

        var channelCount = Math.Min(_channelInfos.Count, MaxChannels);
        for (var i = 0; i < channelCount; i++)
        {
            if (_signals[i] is { IsVisible: true } && _axes[i] is { } axis)
            {
                _plot.Axes.AutoScaleY(axis);
            }
        }
    }

    private void RebuildAxes()
    {
        if (_plot is null)
        {
            return;
        }

        for (var i = 1; i < MaxChannels; i++)
        {
            if (_axes[i] is { } existing)
            {
                _plot.Axes.Remove(existing);
            }

            _axes[i] = null;
            _axisBases[i] = null;
        }

        var channelCount = Math.Min(_channelInfos.Count, MaxChannels);
        _axes[0] = _plot.Axes.Left;
        _axisBases[0] = _plot.Axes.Left as AxisBase;

        if (!_isSharedAxisLayout)
        {
            for (var i = 1; i < channelCount; i++)
            {
                var axis = _plot.Axes.AddLeftAxis();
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
                    ? _plot.Axes.Left
                    : _axes[i] ?? _plot.Axes.Left;
            }

            if (Channels.Count > i)
            {
                Channels[i].IsFocused = i == _focusedChannelIndex;
            }
        }

        UpdateAxisAppearance();
        ApplyThemeColors();
    }

    private void UpdateAxisAppearance()
    {
        if (_plot is null)
        {
            return;
        }

        var channelCount = Math.Min(_channelInfos.Count, MaxChannels);
        var foreground = _isDarkTheme ? new Color(230, 230, 230) : new Color(32, 32, 32);

        for (var i = 0; i < channelCount; i++)
        {
            if (i >= Channels.Count)
            {
                continue;
            }

            var item = Channels[i];
            var focused = !_isSharedAxisLayout && i == _focusedChannelIndex;
            item.IsFocused = focused;
            if (_axisBases[i] is { } axis)
            {
                axis.IsVisible = focused;
                axis.LabelText = focused ? item.DisplayName : string.Empty;
                axis.LabelStyle.ForeColor = item.PlotColor;
            }

            if (_signals[i] is { } sig)
            {
                sig.LegendText = item.DisplayName;
                sig.IsVisible = sig.MaxRenderIndex >= 0 && item.IsVisible && _renderedCounts[i] > 0;
            }
        }

        if (_isSharedAxisLayout && _plot.Axes.Left is AxisBase shared)
        {
            shared.IsVisible = true;
            shared.LabelText = string.Empty;
            shared.TickLabelStyle.ForeColor = foreground;
        }

        _plot.Grid.YAxis = FocusedAxis();
    }

    private IYAxis FocusedAxis() =>
        _plot is null ? _axes[0] ?? throw new InvalidOperationException("Plot is not attached.") : _axes[_focusedChannelIndex] ?? _plot.Axes.Left;

    public void FocusChannel(int index)
    {
        if (index < 0 || index >= Math.Min(_channelInfos.Count, MaxChannels))
        {
            return;
        }

        _focusedChannelIndex = index;
        UpdateAxisAppearance();
        _plotControl?.Refresh();
    }

    public void NotifyManualYInteraction()
    {
        if (_yScaleMode == WaveformYScaleMode.LockedManual)
        {
            return;
        }

        YScaleIndex = (int)WaveformYScaleMode.LockedManual;
    }

    public void NotifyPointerMoved(double xDip, double yDip, double displayScale)
    {
        if (_plot is null || _plotControl is null)
        {
            return;
        }

        var pixel = new Pixel(xDip * displayScale, yDip * displayScale);
        var coordinates = _plot.GetCoordinates(pixel, _plot.Axes.Bottom, FocusedAxis());
        if (!coordinates.AreReal)
        {
            NotifyPointerExited();
            return;
        }

        if (_crosshair is not null)
        {
            _crosshair.X = coordinates.X;
            _crosshair.IsVisible = true;
        }

        CrosshairText = _localization.Format("Waveform_CrosshairFormat", coordinates.X);
        IsCrosshairActive = true;
        UpdateCrosshairReadouts(coordinates.X);
        _plotControl.Refresh();
    }

    public void NotifyPointerExited()
    {
        if (_crosshair is not null)
        {
            _crosshair.IsVisible = false;
        }

        IsCrosshairActive = false;
        CrosshairText = string.Empty;
        foreach (var item in Channels)
        {
            item.CrosshairValueText = "—";
        }

        _plotControl?.Refresh();
    }

    private void UpdateCrosshairReadouts(double x)
    {
        var channelCount = Math.Min(_channelInfos.Count, MaxChannels);
        for (var i = 0; i < channelCount; i++)
        {
            if (i >= Channels.Count)
            {
                continue;
            }

            var xs = _xs[i];
            var ys = _ys[i];
            var count = _renderedCounts[i];
            if (xs is null || ys is null || count == 0 || !Channels[i].IsVisible)
            {
                Channels[i].CrosshairValueText = "—";
                continue;
            }

            var index = FindNearestIndex(xs.AsSpan(0, count), x);
            Channels[i].CrosshairValueText = FormatValue(ys[index]);
        }
    }

    private static int FindNearestIndex(ReadOnlySpan<double> xs, double x)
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

    private void ResetRenderState()
    {
        for (var i = 0; i < MaxChannels; i++)
        {
            _lastRenderedSeq[i] = -1;
            _renderedCounts[i] = 0;
        }
    }

    /// <summary>
    /// Removes every plottable owned by this view model. Called from DetachPlot so WinUI TabView
    /// unload/reload cycles cannot accumulate duplicate signals, axes, or crosshairs.
    /// </summary>
    private void DetachPlottables()
    {
        if (_plot is null)
        {
            return;
        }

        if (_crosshair is not null)
        {
            _plot.Remove(_crosshair);
            _crosshair = null;
        }

        for (var i = 0; i < MaxChannels; i++)
        {
            if (_signals[i] is { } sig)
            {
                _plot.Remove(sig);
            }

            if (i > 0 && _axes[i] is { } axis)
            {
                _plot.Axes.Remove(axis);
            }
        }

        Array.Clear(_signals);
        Array.Clear(_xs);
        Array.Clear(_ys);
        Array.Clear(_axes);
        Array.Clear(_axisBases);
        Array.Clear(_renderedCounts);
        ResetRenderState();
    }

    private void ReallocateForCapacity()
    {
        var capacity = _engine.CapacityPerChannel;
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
        _plotControl?.Refresh();
    }
}
