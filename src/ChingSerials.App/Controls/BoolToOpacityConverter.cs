using Microsoft.UI.Xaml.Data;

namespace ChingSerials.App.Controls;

/// <summary>
/// Maps a hover/focus reveal flag onto <c>Opacity</c> instead of <c>Visibility</c>.
/// </summary>
/// <remarks>
/// Row actions that appear on hover must keep their layout slot and stay in the tab order, so
/// they fade via <c>Opacity</c>; collapsing them would reflow the row and make them unreachable
/// by keyboard (DESIGN.md: every action needs a keyboard path).
/// </remarks>
public sealed class BoolToOpacityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is true ? 1.0 : 0.0;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        value is double opacity && opacity > 0.5;
}
