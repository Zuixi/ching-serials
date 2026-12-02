using ChingSerials.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace ChingSerials.App.Panels.AutoReply;

public sealed partial class AutoReplyView : UserControl
{
    private readonly ILocalizationService _localization;

    public AutoReplyView(AutoReplyViewModel viewModel, ILocalizationService localization)
    {
        ViewModel = viewModel;
        _localization = localization;
        InitializeComponent();
    }

    public AutoReplyViewModel ViewModel { get; }

    private void OnToggleItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: AutoReplyRuleListItem item })
        {
            ViewModel.ToggleRuleEnabledCommand.ExecuteAsync(item).Forget();
        }
    }

    private void OnEditItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: AutoReplyRuleListItem item })
        {
            ViewModel.EditRuleCommand.ExecuteAsync(item).Forget();
        }
    }

    private void OnCardDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: AutoReplyRuleListItem item })
        {
            ViewModel.EditRuleCommand.ExecuteAsync(item).Forget();
        }
    }

    private void OnMoreItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: AutoReplyRuleListItem item } anchor)
        {
            return;
        }

        var flyout = new MenuFlyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedRight,
            ShouldConstrainToRootBounds = true,
        };

        var editItem = new MenuFlyoutItem
        {
            Text = _localization.GetString("AutoReply_ActionEdit"),
            Icon = new FontIcon { Glyph = "\uE70F" },
        };
        editItem.Click += (_, _) => ViewModel.EditRuleCommand.ExecuteAsync(item).Forget();
        flyout.Items.Add(editItem);

        var duplicateItem = new MenuFlyoutItem
        {
            Text = _localization.GetString("AutoReply_ActionDuplicate"),
            Icon = new FontIcon { Glyph = "\uE8C8" },
        };
        duplicateItem.Click += (_, _) => ViewModel.DuplicateRuleCommand.ExecuteAsync(item).Forget();
        flyout.Items.Add(duplicateItem);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var moveUpItem = new MenuFlyoutItem
        {
            Text = _localization.GetString("AutoReply_ActionMoveUp"),
            Icon = new FontIcon { Glyph = "\uE74A" },
            IsEnabled = item.CanMoveUp,
        };
        moveUpItem.Click += (_, _) => ViewModel.MoveRuleUpCommand.ExecuteAsync(item).Forget();
        flyout.Items.Add(moveUpItem);

        var moveDownItem = new MenuFlyoutItem
        {
            Text = _localization.GetString("AutoReply_ActionMoveDown"),
            Icon = new FontIcon { Glyph = "\uE74B" },
            IsEnabled = item.CanMoveDown,
        };
        moveDownItem.Click += (_, _) => ViewModel.MoveRuleDownCommand.ExecuteAsync(item).Forget();
        flyout.Items.Add(moveDownItem);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var deleteItem = new MenuFlyoutItem
        {
            Text = _localization.GetString("AutoReply_ActionDelete"),
            Icon = new FontIcon { Glyph = "\uE74D" },
        };
        deleteItem.Click += (_, _) => ViewModel.DeleteRuleCommand.ExecuteAsync(item).Forget();
        flyout.Items.Add(deleteItem);

        flyout.ShowAt(anchor);
    }

    private void OnListDragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        var orderedIds = ViewModel.Rules.Select(static r => r.Id).ToArray();
        ViewModel.ReorderRulesAsync(orderedIds).Forget();
    }

    private void OnPanelMenuClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor)
        {
            return;
        }

        var flyout = new MenuFlyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedRight,
            ShouldConstrainToRootBounds = true,
        };

        var importItem = new MenuFlyoutItem
        {
            Text = _localization.GetString("AutoReply_ActionImport"),
            Icon = new FontIcon { Glyph = "\uE8B5" },
        };
        importItem.Click += (_, _) => ViewModel.ImportRulesCommand.ExecuteAsync(null).Forget();
        flyout.Items.Add(importItem);

        var exportItem = new MenuFlyoutItem
        {
            Text = _localization.GetString("AutoReply_ActionExport"),
            Icon = new FontIcon { Glyph = "\uEDE1" },
            IsEnabled = ViewModel.HasRules,
        };
        exportItem.Click += (_, _) => ViewModel.ExportRulesCommand.ExecuteAsync(null).Forget();
        flyout.Items.Add(exportItem);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var resetItem = new MenuFlyoutItem
        {
            Text = _localization.GetString("AutoReply_ActionReset"),
            Icon = new FontIcon { Glyph = "\uE72C" },
        };
        resetItem.Click += (_, _) => ViewModel.ResetCountersCommand.Execute(null);
        flyout.Items.Add(resetItem);

        flyout.ShowAt(anchor);
    }
}
