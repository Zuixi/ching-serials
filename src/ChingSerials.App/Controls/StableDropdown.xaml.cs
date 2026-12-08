using System.Windows.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace ChingSerials.App.Controls;

/// <summary>
/// Stable desktop dropdown backed by <see cref="DropDownButton"/> and an in-root-bounds <see cref="Flyout"/>.
/// Avoids WinUI 3 <see cref="ComboBox"/> Windowed-Popup DWM/Mica redraws, CarouselPanel upward overlap,
/// and ContentPresenter height-collapse jitter.
/// </summary>
public sealed partial class StableDropdown : UserControl
{
    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(
        nameof(Header),
        typeof(string),
        typeof(StableDropdown),
        new PropertyMetadata(string.Empty, OnHeaderChanged));

    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource),
        typeof(object),
        typeof(StableDropdown),
        new PropertyMetadata(null));

    public static readonly DependencyProperty SelectedItemProperty = DependencyProperty.Register(
        nameof(SelectedItem),
        typeof(object),
        typeof(StableDropdown),
        new PropertyMetadata(null, OnSelectedItemChanged));

    public static readonly DependencyProperty PlaceholderTextProperty = DependencyProperty.Register(
        nameof(PlaceholderText),
        typeof(string),
        typeof(StableDropdown),
        new PropertyMetadata(string.Empty, OnPlaceholderChanged));

    public static readonly DependencyProperty PlacementProperty = DependencyProperty.Register(
        nameof(Placement),
        typeof(FlyoutPlacementMode),
        typeof(StableDropdown),
        new PropertyMetadata(FlyoutPlacementMode.BottomEdgeAlignedLeft));

    public static readonly DependencyProperty MaxDropDownHeightProperty = DependencyProperty.Register(
        nameof(MaxDropDownHeight),
        typeof(double),
        typeof(StableDropdown),
        new PropertyMetadata(320.0));

    public static readonly DependencyProperty ItemSelectedCommandProperty = DependencyProperty.Register(
        nameof(ItemSelectedCommand),
        typeof(ICommand),
        typeof(StableDropdown),
        new PropertyMetadata(null));

    public StableDropdown()
    {
        InitializeComponent();
        UpdateDisplayText();
    }

    public string Header
    {
        get => (string)GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }

    public object? ItemsSource
    {
        get => GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public object? SelectedItem
    {
        get => GetValue(SelectedItemProperty);
        set => SetValue(SelectedItemProperty, value);
    }

    public string PlaceholderText
    {
        get => (string)GetValue(PlaceholderTextProperty);
        set => SetValue(PlaceholderTextProperty, value);
    }

    public FlyoutPlacementMode Placement
    {
        get => (FlyoutPlacementMode)GetValue(PlacementProperty);
        set => SetValue(PlacementProperty, value);
    }

    public double MaxDropDownHeight
    {
        get => (double)GetValue(MaxDropDownHeightProperty);
        set => SetValue(MaxDropDownHeightProperty, value);
    }

    /// <summary>
    /// Optional command executed with the clicked option instead of mutating <see cref="SelectedItem"/>
    /// via a TwoWay binding, enabling pure unidirectional data flow (<c>Mode=OneWay</c> + command).
    /// </summary>
    public ICommand? ItemSelectedCommand
    {
        get => (ICommand?)GetValue(ItemSelectedCommandProperty);
        set => SetValue(ItemSelectedCommandProperty, value);
    }

    private static void OnHeaderChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is StableDropdown control)
        {
            var text = e.NewValue as string ?? string.Empty;
            control.HeaderTextBlock.Text = text;
            control.HeaderTextBlock.Visibility = string.IsNullOrEmpty(text)
                ? Visibility.Collapsed
                : Visibility.Visible;
            control.UpdateDisplayText();
        }
    }

    private static void OnSelectedItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is StableDropdown control)
        {
            control.UpdateDisplayText();
            if (!Equals(control.OptionListView.SelectedItem, e.NewValue))
            {
                control.OptionListView.SelectedItem = e.NewValue;
            }
        }
    }

    private static void OnPlaceholderChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is StableDropdown control)
        {
            control.PlaceholderTextBlock.Text = e.NewValue as string ?? string.Empty;
            control.UpdateDisplayText();
        }
    }

    private void UpdateDisplayText()
    {
        var selected = SelectedItem;
        if (selected is null)
        {
            SelectedTextBlock.Text = string.Empty;
            SelectedTextBlock.Visibility = Visibility.Collapsed;
            PlaceholderTextBlock.Visibility = string.IsNullOrEmpty(PlaceholderText)
                ? Visibility.Collapsed
                : Visibility.Visible;
            UpdateAccessibleName(PlaceholderText);
            return;
        }

        SelectedTextBlock.Text = selected.ToString() ?? string.Empty;
        SelectedTextBlock.Visibility = Visibility.Visible;
        PlaceholderTextBlock.Visibility = Visibility.Collapsed;
        UpdateAccessibleName(SelectedTextBlock.Text);
    }

    private void UpdateAccessibleName(string selectedText)
    {
        var name = string.IsNullOrWhiteSpace(Header)
            ? selectedText
            : string.IsNullOrWhiteSpace(selectedText)
                ? Header
                : $"{Header}: {selectedText}";

        AutomationProperties.SetName(TriggerButton, name);
    }

    private void OnFlyoutOpening(object? sender, object e)
    {
        ListContainer.MinWidth = Math.Max(72, TriggerButton.ActualWidth - 10);
        OptionListView.FontSize = FontSize;
        if (!Equals(OptionListView.SelectedItem, SelectedItem))
        {
            OptionListView.SelectedItem = SelectedItem;
        }
    }

    private void OnFlyoutOpened(object? sender, object e)
    {
        if (SelectedItem is { } selected)
        {
            OptionListView.ScrollIntoView(selected);
            if (OptionListView.ContainerFromItem(selected) is Control container)
            {
                container.Focus(FocusState.Programmatic);
                return;
            }
        }

        OptionListView.Focus(FocusState.Programmatic);
    }

    private void OnOptionClicked(object sender, ItemClickEventArgs e)
    {
        if (IsEnabled && e.ClickedItem is { } clicked)
        {
            if (ItemSelectedCommand is { } command)
            {
                if (command.CanExecute(clicked))
                {
                    command.Execute(clicked);
                }
            }
            else
            {
                SelectedItem = clicked;
            }
        }

        DropdownFlyout.Hide();
    }
}
