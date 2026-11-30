using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Controls;

/// <summary>
/// Slot-based scaffold shared by every <c>IToolPanel</c> drawer (Quick Commands, Periodic Send,
/// Line Signals, Auto Reply). Panels supply content for the header, filter, body, empty-state, and
/// footer slots; spacing and alignment come from the design tokens so drawers cannot drift apart.
/// </summary>
public sealed partial class ToolPanelChrome : UserControl
{
    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(
        nameof(Header),
        typeof(UIElement),
        typeof(ToolPanelChrome),
        new PropertyMetadata(null, OnSlotChanged));

    public static readonly DependencyProperty FilterProperty = DependencyProperty.Register(
        nameof(Filter),
        typeof(UIElement),
        typeof(ToolPanelChrome),
        new PropertyMetadata(null, OnSlotChanged));

    public static readonly DependencyProperty BodyProperty = DependencyProperty.Register(
        nameof(Body),
        typeof(UIElement),
        typeof(ToolPanelChrome),
        new PropertyMetadata(null, OnSlotChanged));

    public static readonly DependencyProperty EmptyStateProperty = DependencyProperty.Register(
        nameof(EmptyState),
        typeof(UIElement),
        typeof(ToolPanelChrome),
        new PropertyMetadata(null, OnSlotChanged));

    public static readonly DependencyProperty FooterProperty = DependencyProperty.Register(
        nameof(Footer),
        typeof(UIElement),
        typeof(ToolPanelChrome),
        new PropertyMetadata(null, OnSlotChanged));

    public static readonly DependencyProperty IsEmptyProperty = DependencyProperty.Register(
        nameof(IsEmpty),
        typeof(bool),
        typeof(ToolPanelChrome),
        new PropertyMetadata(false, OnSlotChanged));

    public static readonly DependencyProperty IsFooterVisibleProperty = DependencyProperty.Register(
        nameof(IsFooterVisible),
        typeof(bool),
        typeof(ToolPanelChrome),
        new PropertyMetadata(false, OnSlotChanged));

    public ToolPanelChrome()
    {
        InitializeComponent();
        SyncSlots();
    }

    /// <summary>Top row: primary context selector plus add / overflow actions.</summary>
    public UIElement? Header
    {
        get => (UIElement?)GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }

    /// <summary>Search box and filter chips.</summary>
    public UIElement? Filter
    {
        get => (UIElement?)GetValue(FilterProperty);
        set => SetValue(FilterProperty, value);
    }

    /// <summary>Star-sized main region, normally a virtualized list.</summary>
    public UIElement? Body
    {
        get => (UIElement?)GetValue(BodyProperty);
        set => SetValue(BodyProperty, value);
    }

    /// <summary>Overlay shown centered above <see cref="Body"/> while <see cref="IsEmpty"/> is true.</summary>
    public UIElement? EmptyState
    {
        get => (UIElement?)GetValue(EmptyStateProperty);
        set => SetValue(EmptyStateProperty, value);
    }

    /// <summary>Bottom action bar, separated by a top divider.</summary>
    public UIElement? Footer
    {
        get => (UIElement?)GetValue(FooterProperty);
        set => SetValue(FooterProperty, value);
    }

    public bool IsEmpty
    {
        get => (bool)GetValue(IsEmptyProperty);
        set => SetValue(IsEmptyProperty, value);
    }

    public bool IsFooterVisible
    {
        get => (bool)GetValue(IsFooterVisibleProperty);
        set => SetValue(IsFooterVisibleProperty, value);
    }

    private static void OnSlotChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((ToolPanelChrome)d).SyncSlots();

    private void SyncSlots()
    {
        // Property metadata callbacks can fire before InitializeComponent has created the parts.
        if (HeaderPresenter is null)
        {
            return;
        }

        HeaderPresenter.Content = Header;
        HeaderPresenter.Visibility = ToVisibility(Header is not null);

        FilterPresenter.Content = Filter;
        FilterPresenter.Visibility = ToVisibility(Filter is not null);

        BodyPresenter.Content = Body;

        EmptyStatePresenter.Content = EmptyState;
        EmptyStatePresenter.Visibility = ToVisibility(IsEmpty && EmptyState is not null);

        FooterPresenter.Content = Footer;
        FooterBorder.Visibility = ToVisibility(IsFooterVisible && Footer is not null);
    }

    private static Visibility ToVisibility(bool isVisible) =>
        isVisible ? Visibility.Visible : Visibility.Collapsed;
}
