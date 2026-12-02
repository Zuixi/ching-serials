using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Panels.SequenceRunner;

/// <summary>
/// Declarative status pill backed by <see cref="VisualStateManager"/> and <c>ThemeResource</c>
/// brushes so Light, Dark, and HighContrast themes plus <see cref="ListView"/> item recycling
/// reset cleanly without manual resource-dictionary traversal.
/// </summary>
public sealed partial class SequenceStatusBadge : UserControl
{
    public static readonly DependencyProperty StatusKindProperty = DependencyProperty.Register(
        nameof(StatusKind),
        typeof(SequenceStatusKind),
        typeof(SequenceStatusBadge),
        new PropertyMetadata(SequenceStatusKind.None, OnStatusKindChanged));

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text),
        typeof(string),
        typeof(SequenceStatusBadge),
        new PropertyMetadata(string.Empty));

    public SequenceStatusBadge()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    public SequenceStatusKind StatusKind
    {
        get => (SequenceStatusKind)GetValue(StatusKindProperty);
        set => SetValue(StatusKindProperty, value);
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    private static void OnStatusKindChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SequenceStatusBadge badge)
        {
            badge.ApplyVisualState();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => ApplyVisualState();

    private void ApplyVisualState()
    {
        var stateName = StatusKind switch
        {
            SequenceStatusKind.Passed => "Passed",
            SequenceStatusKind.Failed => "Failed",
            SequenceStatusKind.Waiting => "Waiting",
            SequenceStatusKind.Inactive => "Inactive",
            _ => "None",
        };

        VisualStateManager.GoToState(this, stateName, useTransitions: false);
    }
}
