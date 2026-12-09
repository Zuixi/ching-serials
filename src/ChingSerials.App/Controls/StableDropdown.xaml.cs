using System.Collections;
using System.Collections.Specialized;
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
        new PropertyMetadata(null, OnItemsSourceChanged));

    public static readonly DependencyProperty SelectedItemProperty = DependencyProperty.Register(
        nameof(SelectedItem),
        typeof(object),
        typeof(StableDropdown),
        new PropertyMetadata(null, OnSelectedItemChanged));

    public static readonly DependencyProperty SelectedIndexProperty = DependencyProperty.Register(
        nameof(SelectedIndex),
        typeof(int),
        typeof(StableDropdown),
        new PropertyMetadata(-1, OnSelectedIndexChanged));

    public static readonly DependencyProperty DisplayMemberPathProperty = DependencyProperty.Register(
        nameof(DisplayMemberPath),
        typeof(string),
        typeof(StableDropdown),
        new PropertyMetadata(string.Empty, OnDisplayMemberPathChanged));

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

    private bool _isSyncingSelection;
    private INotifyCollectionChanged? _subscribedCollection;

    public StableDropdown()
    {
        InitializeComponent();
        UpdateDisplayText();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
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

    public int SelectedIndex
    {
        get => (int)GetValue(SelectedIndexProperty);
        set => SetValue(SelectedIndexProperty, value);
    }

    public string DisplayMemberPath
    {
        get => (string)GetValue(DisplayMemberPathProperty);
        set => SetValue(DisplayMemberPathProperty, value);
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

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_subscribedCollection is null && ItemsSource is INotifyCollectionChanged notify)
        {
            notify.CollectionChanged += OnItemsCollectionChanged;
            _subscribedCollection = notify;
        }

        SyncSelectionFromIndexOrItem();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_subscribedCollection is not null)
        {
            _subscribedCollection.CollectionChanged -= OnItemsCollectionChanged;
            _subscribedCollection = null;
        }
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

    private static void OnItemsSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is StableDropdown control)
        {
            if (control._subscribedCollection is not null)
            {
                control._subscribedCollection.CollectionChanged -= control.OnItemsCollectionChanged;
                control._subscribedCollection = null;
            }

            if (e.NewValue is INotifyCollectionChanged notify)
            {
                notify.CollectionChanged += control.OnItemsCollectionChanged;
                control._subscribedCollection = notify;
            }

            control.SyncSelectionFromIndexOrItem();
        }
    }

    private static void OnSelectedItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is StableDropdown control)
        {
            if (!control._isSyncingSelection)
            {
                control._isSyncingSelection = true;
                try
                {
                    var index = control.IndexOfItem(e.NewValue);
                    if (control.SelectedIndex != index)
                    {
                        control.SelectedIndex = index;
                    }
                }
                finally
                {
                    control._isSyncingSelection = false;
                }
            }

            control.UpdateDisplayText();
            if (!Equals(control.OptionListView.SelectedItem, e.NewValue))
            {
                control.OptionListView.SelectedItem = e.NewValue;
            }
        }
    }

    private static void OnSelectedIndexChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is StableDropdown control && !control._isSyncingSelection)
        {
            control._isSyncingSelection = true;
            try
            {
                var item = control.GetItemAt((int)e.NewValue);
                if (!Equals(control.SelectedItem, item))
                {
                    control.SelectedItem = item;
                }
            }
            finally
            {
                control._isSyncingSelection = false;
            }

            control.UpdateDisplayText();
        }
    }

    private static void OnDisplayMemberPathChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is StableDropdown control)
        {
            control.UpdateDisplayText();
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

    private void OnItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        SyncSelectionFromIndexOrItem();

    private void SyncSelectionFromIndexOrItem()
    {
        if (_isSyncingSelection)
        {
            return;
        }

        _isSyncingSelection = true;
        try
        {
            if (SelectedIndex >= 0)
            {
                var item = GetItemAt(SelectedIndex);
                if (item is not null && !Equals(SelectedItem, item))
                {
                    SelectedItem = item;
                }
            }
            else if (SelectedItem is not null)
            {
                var index = IndexOfItem(SelectedItem);
                if (index >= 0 && SelectedIndex != index)
                {
                    SelectedIndex = index;
                }
            }
        }
        finally
        {
            _isSyncingSelection = false;
        }

        UpdateDisplayText();
    }

    private object? GetItemAt(int index)
    {
        if (index < 0 || ItemsSource is not IEnumerable enumerable)
        {
            return null;
        }

        if (enumerable is IList list)
        {
            return index < list.Count ? list[index] : null;
        }

        var current = 0;
        foreach (var item in enumerable)
        {
            if (current == index)
            {
                return item;
            }

            current++;
        }

        return null;
    }

    private int IndexOfItem(object? target)
    {
        if (target is null || ItemsSource is not IEnumerable enumerable)
        {
            return -1;
        }

        var current = 0;
        foreach (var item in enumerable)
        {
            if (Equals(item, target))
            {
                return current;
            }

            current++;
        }

        return -1;
    }

    private string FormatDisplayText(object item)
    {
        if (!string.IsNullOrWhiteSpace(DisplayMemberPath))
        {
            var prop = item.GetType().GetProperty(DisplayMemberPath);
            if (prop is not null)
            {
                return prop.GetValue(item)?.ToString() ?? string.Empty;
            }
        }

        return item.ToString() ?? string.Empty;
    }

    private void UpdateDisplayText()
    {
        var selected = SelectedItem ?? GetItemAt(SelectedIndex);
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

        SelectedTextBlock.Text = FormatDisplayText(selected);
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
