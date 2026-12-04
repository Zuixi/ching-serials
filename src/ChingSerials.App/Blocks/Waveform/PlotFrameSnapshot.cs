using ScottPlot;

namespace ChingSerials.App.Blocks.Waveform;

/// <summary>
/// Immutable metadata captured on the background render worker immediately after a frame is
/// rasterized. Published to the UI thread so crosshair positioning and legend readouts run
/// lock-free without touching <see cref="Plot"/>.
/// </summary>
internal sealed record PlotFrameSnapshot(
    PixelRect DataRect,
    double XMin,
    double XMax,
    float DisplayScale,
    int ChannelCount,
    double[] LatestValues,
    bool[] HasLatestValue)
{
    public static readonly PlotFrameSnapshot Empty = new(
        DataRect: default,
        XMin: double.NaN,
        XMax: double.NaN,
        DisplayScale: 1.0f,
        ChannelCount: 0,
        LatestValues: [],
        HasLatestValue: []);

    public bool TryMapDipToDataX(
        double xDip,
        double yDip,
        out double dataX,
        out double topDip,
        out double bottomDip)
    {
        dataX = double.NaN;
        topDip = 0;
        bottomDip = 0;

        var scale = DisplayScale > 0 ? DisplayScale : 1.0f;
        var rect = DataRect;
        if (rect.Width <= 0 || rect.Height <= 0 || !double.IsFinite(XMin) || !double.IsFinite(XMax))
        {
            return false;
        }

        var xPx = (float)(xDip * scale);
        var yPx = (float)(yDip * scale);
        if (!rect.Contains(xPx, yPx))
        {
            return false;
        }

        var fraction = (xPx - rect.Left) / (double)rect.Width;
        var mapped = XMin + (fraction * (XMax - XMin));
        if (!double.IsFinite(mapped))
        {
            return false;
        }

        dataX = mapped;
        topDip = rect.Top / scale;
        bottomDip = rect.Bottom / scale;
        return true;
    }
}

/// <summary>
/// Immutable per-channel crosshair values computed on the background render worker so the UI
/// thread never acquires a lock held across <see cref="Core.Waveform.IWaveformEngine"/> window copies.
/// </summary>
internal sealed record CrosshairReadoutSnapshot(
    double DataX,
    double[] Values,
    bool[] HasValues);
