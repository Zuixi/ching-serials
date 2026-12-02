using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace ChingSerials.App.Panels.QuickCommands;

public sealed partial class QuickCommandsView : UserControl
{
    public QuickCommandsView(QuickCommandsViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        Loaded += OnViewLoaded;
        Unloaded += OnViewUnloaded;
    }

    public QuickCommandsViewModel ViewModel { get; }

    private void OnViewLoaded(object sender, RoutedEventArgs e)
    {
        ViewModel.ActiveExecutingItemChanged -= OnActiveExecutingItemChanged;
        ViewModel.ActiveExecutingItemChanged += OnActiveExecutingItemChanged;
    }

    private void OnViewUnloaded(object sender, RoutedEventArgs e) =>
        ViewModel.ActiveExecutingItemChanged -= OnActiveExecutingItemChanged;

    private void OnActiveExecutingItemChanged(object? sender, QuickCommandListItem item) =>
        CommandsListView.ScrollIntoView(item, ScrollIntoViewAlignment.Default);

    private void OnSendItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: QuickCommandListItem item })
        {
            ViewModel.SendCommandItemCommand.ExecuteAsync(item).Forget();
        }
    }

    private void OnItemMoreClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: QuickCommandListItem item } anchor)
        {
            var flyout = BuildItemContextFlyout(item);
            flyout.ShowAt(anchor, new FlyoutShowOptions
            {
                Placement = FlyoutPlacementMode.BottomEdgeAlignedRight,
            });
        }
    }

    private void OnCardDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (sender is FrameworkElement { Tag: QuickCommandListItem item })
        {
            e.Handled = true;
            ViewModel.LoadIntoComposer(item);
        }
    }

    private void OnCardRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: QuickCommandListItem item } anchor)
        {
            e.Handled = true;
            var flyout = BuildItemContextFlyout(item);
            flyout.ShowAt(anchor, new FlyoutShowOptions
            {
                Position = e.GetPosition(anchor),
            });
        }
    }

    private void OnListDragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        if (ViewModel.CanReorderItems)
        {
            ViewModel.CommitVisibleReorderAsync().Forget();
        }
    }

    private MenuFlyout BuildItemContextFlyout(QuickCommandListItem item)
    {
        var loc = ViewModel.Localization;
        var flyout = new MenuFlyout
        {
            ShouldConstrainToRootBounds = true,
        };

        var loadItem = new MenuFlyoutItem
        {
            Text = loc.GetString("QuickCommands_ActionLoadComposer"),
            Icon = new FontIcon { Glyph = "\uE8A7" },
        };
        loadItem.Click += (_, _) => ViewModel.LoadIntoComposer(item);
        flyout.Items.Add(loadItem);

        var editItem = new MenuFlyoutItem
        {
            Text = loc.GetString("QuickCommands_ActionEdit"),
            Icon = new FontIcon { Glyph = "\uE70F" },
        };
        editItem.Click += (_, _) => ViewModel.EditCommandCommand.ExecuteAsync(item).Forget();
        flyout.Items.Add(editItem);

        var duplicateItem = new MenuFlyoutItem
        {
            Text = loc.GetString("QuickCommands_ActionDuplicate"),
            Icon = new FontIcon { Glyph = "\uE8C8" },
        };
        duplicateItem.Click += (_, _) => ViewModel.DuplicateCommandCommand.ExecuteAsync(item).Forget();
        flyout.Items.Add(duplicateItem);

        var groups = ViewModel.AvailableGroups;
        if (groups.Count > 1)
        {
            var moveSub = new MenuFlyoutSubItem
            {
                Text = loc.GetString("QuickCommands_ActionMoveToGroup"),
                Icon = new FontIcon { Glyph = "\uE8DE" },
            };

            foreach (var group in groups)
            {
                if (string.Equals(group.Id, item.Command.GroupId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var targetGroupId = group.Id;
                var groupMenuItem = new MenuFlyoutItem { Text = group.Name };
                groupMenuItem.Click += (_, _) => ViewModel.MoveCommandToGroupAsync(item, targetGroupId).Forget();
                moveSub.Items.Add(groupMenuItem);
            }

            if (moveSub.Items.Count > 0)
            {
                flyout.Items.Add(moveSub);
            }
        }

        flyout.Items.Add(new MenuFlyoutSeparator());

        var deleteItem = new MenuFlyoutItem
        {
            Text = loc.GetString("QuickCommands_ActionDelete"),
            Icon = new FontIcon { Glyph = "\uE74D" },
        };
        deleteItem.Click += (_, _) => ViewModel.DeleteCommandCommand.ExecuteAsync(item).Forget();
        flyout.Items.Add(deleteItem);

        return flyout;
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is ButtonBase)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }
}
