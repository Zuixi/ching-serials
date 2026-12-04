using ChingSerials.App.Services;
using ChingSerials.Core.Forwarding;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace ChingSerials.App.Panels.NetworkForward;

public sealed partial class NetworkForwardView : UserControl
{
    private readonly ILocalizationService _localization;
    private readonly IDialogService _dialogService;

    public NetworkForwardView(
        NetworkForwardViewModel viewModel,
        ILocalizationService localization,
        IDialogService dialogService)
    {
        ViewModel = viewModel;
        _localization = localization;
        _dialogService = dialogService;
        InitializeComponent();
    }

    public NetworkForwardViewModel ViewModel { get; }

    private void OnToggleItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ForwardRuleListItem item })
        {
            ViewModel.ToggleRuleCommand.ExecuteAsync(item).Forget();
        }
    }

    private void OnEditItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ForwardRuleListItem item })
        {
            ViewModel.EditRuleCommand.ExecuteAsync(item).Forget();
        }
    }

    private void OnCardDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (sender is FrameworkElement { Tag: ForwardRuleListItem item })
        {
            e.Handled = true;
            ViewModel.EditRuleCommand.ExecuteAsync(item).Forget();
        }
    }

    private void OnMoreItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ForwardRuleListItem item } anchor)
        {
            return;
        }

        var flyout = new MenuFlyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedRight,
            ShouldConstrainToRootBounds = true,
        };

        var duplicateItem = new MenuFlyoutItem
        {
            Text = _localization.GetString("Forward_ActionDuplicate"),
            Icon = new FontIcon { Glyph = "\uE8C8" },
            IsEnabled = ViewModel.CanAddRule,
        };
        duplicateItem.Click += (_, _) => ViewModel.DuplicateRuleCommand.ExecuteAsync(item).Forget();
        flyout.Items.Add(duplicateItem);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var moveUpItem = new MenuFlyoutItem
        {
            Text = _localization.GetString("Forward_ActionMoveUp"),
            Icon = new FontIcon { Glyph = "\uE74A" },
            IsEnabled = item.CanMoveUp,
        };
        moveUpItem.Click += (_, _) => ViewModel.MoveRuleUpCommand.ExecuteAsync(item).Forget();
        flyout.Items.Add(moveUpItem);

        var moveDownItem = new MenuFlyoutItem
        {
            Text = _localization.GetString("Forward_ActionMoveDown"),
            Icon = new FontIcon { Glyph = "\uE74B" },
            IsEnabled = item.CanMoveDown,
        };
        moveDownItem.Click += (_, _) => ViewModel.MoveRuleDownCommand.ExecuteAsync(item).Forget();
        flyout.Items.Add(moveDownItem);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var deleteItem = new MenuFlyoutItem
        {
            Text = _localization.GetString("Forward_ActionDelete"),
            Icon = new FontIcon { Glyph = "\uE74D" },
            IsEnabled = !ViewModel.IsTransitioning,
        };
        deleteItem.Click += (_, _) => ViewModel.DeleteRuleCommand.ExecuteAsync(item).Forget();
        flyout.Items.Add(deleteItem);

        flyout.ShowAt(anchor);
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
            Text = _localization.GetString("Forward_ActionImport"),
            Icon = new FontIcon { Glyph = "\uE8B5" },
            IsEnabled = ViewModel.CanAddRule,
        };
        importItem.Click += (_, _) => ViewModel.ImportRulesCommand.ExecuteAsync(null).Forget();
        flyout.Items.Add(importItem);

        var exportItem = new MenuFlyoutItem
        {
            Text = _localization.GetString("Forward_ActionExport"),
            Icon = new FontIcon { Glyph = "\uEDE1" },
            IsEnabled = ViewModel.HasRules,
        };
        exportItem.Click += (_, _) => ViewModel.ExportRulesCommand.ExecuteAsync(null).Forget();
        flyout.Items.Add(exportItem);

        flyout.ShowAt(anchor);
    }

    private void OnListDragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        var orderedIds = ViewModel.Rules.Select(static item => item.Id).ToArray();
        ViewModel.ReorderRulesAsync(orderedIds).Forget();
    }

    private void OnCopyInteropClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ForwardRuleListItem item }
            && item.Rule.Mode == ForwardMode.TcpServer
            && item.BoundPort is > 0)
        {
            ShowInteropDialogAsync(item).Forget();
        }
    }

    private async Task ShowInteropDialogAsync(ForwardRuleListItem item)
    {
        var dialog = new LinuxInteropDialog(
            item.Rule,
            item.BoundPort.GetValueOrDefault(),
            _localization,
            _dialogService);
        await _dialogService.ShowContentDialogAsync(dialog);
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
