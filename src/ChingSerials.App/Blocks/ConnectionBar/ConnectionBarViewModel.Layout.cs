using ChingSerials.App.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChingSerials.App.Blocks.ConnectionBar;

public sealed partial class ConnectionBarViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLogLayout))]
    [NotifyPropertyChangedFor(nameof(IsSplitLayout))]
    [NotifyPropertyChangedFor(nameof(IsPlotLayout))]
    [NotifyPropertyChangedFor(nameof(LayoutTooltip))]
    public partial CenterLayoutMode CenterLayout { get; set; }

    public bool IsLogLayout => CenterLayout == CenterLayoutMode.LogOnly;

    public bool IsSplitLayout => CenterLayout == CenterLayoutMode.Split;

    public bool IsPlotLayout => CenterLayout == CenterLayoutMode.PlotOnly;

    public string LayoutTooltip =>
        _localization.Format("ConnectionBar_LayoutPillTooltip", LocalizedLayoutName(CenterLayout));

    [RelayCommand]
    public void SetLogLayout() => ApplyLayout(CenterLayoutMode.LogOnly);

    [RelayCommand]
    public void SetSplitLayout() => ApplyLayout(CenterLayoutMode.Split);

    [RelayCommand]
    public void SetPlotLayout() => ApplyLayout(CenterLayoutMode.PlotOnly);

    private void ApplyLayout(CenterLayoutMode mode)
    {
        _workspace.SetCenterLayout(mode);
        CenterLayout = mode;
    }

    private void OnWorkspaceCenterLayoutChanged(object? sender, CenterLayoutMode mode) =>
        _dispatcher.Enqueue(() => CenterLayout = mode);

    private string LocalizedLayoutName(CenterLayoutMode mode) =>
        _localization.GetString(mode switch
        {
            CenterLayoutMode.Split => "ConnectionBar_LayoutSplit",
            CenterLayoutMode.PlotOnly => "ConnectionBar_LayoutPlot",
            _ => "ConnectionBar_LayoutLog",
        });
}
