using ChingSerials.App.Shell;
using ChingSerials.Core;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;

namespace ChingSerials.App.Blocks.ReceiveViewport;

public sealed partial class ReceiveViewportViewModel : IRecipient<BusChannelAliasesChangedMessage>
{
    public bool IsBusMonitor => _workspace.Kind == TabKind.BusMonitor;

    public bool IsBusFilterAll =>
        _workspace.Kind == TabKind.BusMonitor
        && _workspace.DisplayOptions.BusChannelFilter == BusChannelIds.Default;

    public bool IsBusFilterA =>
        _workspace.Kind == TabKind.BusMonitor
        && _workspace.DisplayOptions.BusChannelFilter == BusChannelIds.ChannelA;

    public bool IsBusFilterB =>
        _workspace.Kind == TabKind.BusMonitor
        && _workspace.DisplayOptions.BusChannelFilter == BusChannelIds.ChannelB;

    [RelayCommand]
    public void SetBusFilterAll() => SetBusChannelFilter(BusChannelIds.Default);

    [RelayCommand]
    public void SetBusFilterA() => SetBusChannelFilter(BusChannelIds.ChannelA);

    [RelayCommand]
    public void SetBusFilterB() => SetBusChannelFilter(BusChannelIds.ChannelB);

    public void Receive(BusChannelAliasesChangedMessage message) =>
        _dispatcher.Enqueue(() =>
        {
            if (!_disposed)
            {
                _ = ReprojectAllInBackgroundAsync();
            }
        });

    private void SetBusChannelFilter(byte filter)
    {
        if (_workspace.Kind != TabKind.BusMonitor || _workspace.DisplayOptions.BusChannelFilter == filter)
        {
            return;
        }

        _workspace.UpdateDisplayOptions(d => d with { BusChannelFilter = filter });
    }
}
