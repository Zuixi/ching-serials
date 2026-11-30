using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace ChingSerials.App.Controls;

/// <summary>
/// Maps the projector's UI-free wrap flag onto <see cref="TextWrapping"/> so HEX modes keep
/// fixed byte columns while text mode wraps prose.
/// </summary>
public sealed class BoolToTextWrappingConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is true ? TextWrapping.Wrap : TextWrapping.NoWrap;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        value is TextWrapping.Wrap;
}
