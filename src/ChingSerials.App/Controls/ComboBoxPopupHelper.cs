using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace ChingSerials.App.Controls;

/// <summary>
/// Constrains a nested <see cref="ComboBox"/>'s internal <see cref="Popup"/> to root window bounds
/// so it renders inside the main window's PopupRoot instead of spawning a separate Win32 top-level HWND.
/// </summary>
public static class ComboBoxPopupHelper
{
    public static readonly DependencyProperty ConstrainToRootBoundsProperty = DependencyProperty.RegisterAttached(
        "ConstrainToRootBounds",
        typeof(bool),
        typeof(ComboBoxPopupHelper),
        new PropertyMetadata(false, OnConstrainToRootBoundsChanged));

    public static bool GetConstrainToRootBounds(DependencyObject obj) =>
        (bool)obj.GetValue(ConstrainToRootBoundsProperty);

    public static void SetConstrainToRootBounds(DependencyObject obj, bool value) =>
        obj.SetValue(ConstrainToRootBoundsProperty, value);

    private static void OnConstrainToRootBoundsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ComboBox comboBox)
        {
            return;
        }

        comboBox.Loaded -= OnComboBoxLoaded;
        comboBox.DropDownOpened -= OnComboBoxDropDownOpened;

        if (e.NewValue is true)
        {
            comboBox.Loaded += OnComboBoxLoaded;
            comboBox.DropDownOpened += OnComboBoxDropDownOpened;
            TryApplyConstraint(comboBox);
        }
    }

    private static void OnComboBoxLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is ComboBox comboBox)
        {
            TryApplyConstraint(comboBox);
        }
    }

    private static void OnComboBoxDropDownOpened(object? sender, object e)
    {
        if (sender is ComboBox comboBox)
        {
            TryApplyConstraint(comboBox);
        }
    }

    private static void TryApplyConstraint(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Popup popup)
            {
                popup.ShouldConstrainToRootBounds = true;
                return;
            }

            TryApplyConstraint(child);
        }
    }
}
