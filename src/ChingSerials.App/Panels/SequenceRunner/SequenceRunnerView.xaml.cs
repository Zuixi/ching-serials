using ChingSerials.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.ApplicationModel.DataTransfer;

namespace ChingSerials.App.Panels.SequenceRunner;

public sealed partial class SequenceRunnerView : UserControl
{
    private readonly ILocalizationService _localization;

    public SequenceRunnerView(SequenceRunnerViewModel viewModel, ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(localization);

        ViewModel = viewModel;
        _localization = localization;
        InitializeComponent();
    }

    public SequenceRunnerViewModel ViewModel { get; }

    private void OnStepsDragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        // A cancelled drag reports no data package; persisting then would rewrite the store
        // for an unchanged order.
        if (args.DropResult != DataPackageOperation.None)
        {
            ViewModel.CommitReorderAsync().Forget();
        }
    }

    private void OnEditStepClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SequenceStepItem item })
        {
            ViewModel.EditStepCommand.ExecuteAsync(item).Forget();
        }
    }

    private void OnDeleteStepClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SequenceStepItem item })
        {
            ViewModel.DeleteStepCommand.ExecuteAsync(item).Forget();
        }
    }

    private void OnMoreActionsClicked(object sender, RoutedEventArgs e)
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

        var importGroupItem = new MenuFlyoutItem
        {
            Text = _localization.GetString("SequenceRunner_ActionImportQuickGroup"),
            Icon = new FontIcon { Glyph = "\uE8B5" },
            IsEnabled = ViewModel.CanEditSteps,
        };
        importGroupItem.Click += (_, _) => ViewModel.ImportQuickGroupCommand.ExecuteAsync(null).Forget();
        flyout.Items.Add(importGroupItem);

        var duplicateItem = new MenuFlyoutItem
        {
            Text = _localization.GetString("SequenceRunner_ActionDuplicate"),
            Icon = new FontIcon { Glyph = "\uE8C8" },
            IsEnabled = ViewModel.CanEditSteps && ViewModel.HasSelection,
        };
        duplicateItem.Click += (_, _) => ViewModel.DuplicateSequenceCommand.ExecuteAsync(null).Forget();
        flyout.Items.Add(duplicateItem);

        var renameItem = new MenuFlyoutItem
        {
            Text = _localization.GetString("SequenceRunner_ActionRename"),
            Icon = new FontIcon { Glyph = "\uE8AC" },
            IsEnabled = ViewModel.CanEditSteps && ViewModel.HasSelection,
        };
        renameItem.Click += (_, _) => ViewModel.RenameSequenceCommand.ExecuteAsync(null).Forget();
        flyout.Items.Add(renameItem);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var importJsonItem = new MenuFlyoutItem
        {
            Text = _localization.GetString("SequenceRunner_ActionImportJson"),
            Icon = new FontIcon { Glyph = "\uE8B5" },
            IsEnabled = ViewModel.CanEditSteps,
        };
        importJsonItem.Click += (_, _) => ViewModel.ImportJsonCommand.ExecuteAsync(null).Forget();
        flyout.Items.Add(importJsonItem);

        var exportCurrentItem = new MenuFlyoutItem
        {
            Text = _localization.GetString("SequenceRunner_ActionExportCurrent"),
            Icon = new FontIcon { Glyph = "\uEDE1" },
            IsEnabled = ViewModel.HasSelection,
        };
        exportCurrentItem.Click += (_, _) => ViewModel.ExportCurrentCommand.ExecuteAsync(null).Forget();
        flyout.Items.Add(exportCurrentItem);

        var exportAllItem = new MenuFlyoutItem
        {
            Text = _localization.GetString("SequenceRunner_ActionExportAll"),
            Icon = new FontIcon { Glyph = "\uEDE1" },
            IsEnabled = ViewModel.Sequences.Count > 0,
        };
        exportAllItem.Click += (_, _) => ViewModel.ExportAllCommand.ExecuteAsync(null).Forget();
        flyout.Items.Add(exportAllItem);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var deleteItem = new MenuFlyoutItem
        {
            Text = _localization.GetString("SequenceRunner_ActionDelete"),
            Icon = new FontIcon { Glyph = "\uE74D" },
            IsEnabled = ViewModel.CanEditSteps && ViewModel.HasSelection,
        };
        deleteItem.Click += (_, _) => ViewModel.DeleteSequenceCommand.ExecuteAsync(null).Forget();
        flyout.Items.Add(deleteItem);

        flyout.ShowAt(anchor);
    }
}
