using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace ChingSerials.App.Blocks.Waveform;

/// <summary>
/// One legend row in the waveform viewport. Holds display-only state; sample values are
/// pushed in by <see cref="WaveformViewportViewModel"/> on the UI thread.
/// </summary>
public sealed partial class WaveformChannelItem : ObservableObject
{
    public WaveformChannelItem(int index, string key, string displayName, string colorHex)
    {
        Index = index;
        Key = key;
        DisplayName = displayName;
        ColorHex = colorHex;
        PlotColor = new ScottPlot.Color(colorHex);
        SwatchBrush = new SolidColorBrush(ParseUiColor(colorHex));
    }

    public int Index { get; }

    public string Key { get; }

    public string ColorHex { get; }

    public ScottPlot.Color PlotColor { get; }

    public Brush SwatchBrush { get; }

    [ObservableProperty]
    public partial string DisplayName { get; set; }

    [ObservableProperty]
    public partial string LatestValueText { get; set; } = "—";

    [ObservableProperty]
    public partial string CrosshairValueText { get; set; } = "—";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChipOpacity))]
    public partial bool IsVisible { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FocusIndicatorOpacity))]
    public partial bool IsFocused { get; set; }

    /// <summary>Hidden channels fade out while remaining selectable in the legend.</summary>
    public double ChipOpacity => IsVisible ? 1.0 : 0.4;

    /// <summary>Accent underline shown only on the channel whose Y axis owns the plot.</summary>
    public double FocusIndicatorOpacity => IsFocused ? 1.0 : 0.0;

    private static Color ParseUiColor(string hex)
    {
        if (hex.Length == 7 && hex[0] == '#')
        {
            var r = byte.Parse(hex.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var g = byte.Parse(hex.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var b = byte.Parse(hex.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return Color.FromArgb(255, r, g, b);
        }

        return Color.FromArgb(255, 76, 120, 168);
    }
}
