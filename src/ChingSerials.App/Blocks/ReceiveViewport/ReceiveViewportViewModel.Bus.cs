using ChingSerials.App.Shell;
using ChingSerials.Core;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;

namespace ChingSerials.App.Blocks.ReceiveViewport;

public sealed partial class ReceiveViewportViewModel : IRecipient<BusChannelAliasesChangedMessage>
{
    public bool IsBusMonitor => _workspace.Kind == TabKind.BusMonitor;

    public bool IsSerialTab => _workspace.Kind != TabKind.BusMonitor;

    /// <summary>One-click path for first-time users without hardware: opens the built-in loopback port.</summary>
    [RelayCommand]
    public async Task TryDemoAsync()
    {
        if (_workspace is not ISessionWorkspace serial)
        {
            return;
        }

        try
        {
            serial.IsDemoMode = true;
            serial.SelectedPort = SwitchableSerialTransportFactory.CreateDemoPortDescriptor();
            await serial.ConnectSelectedAsync();
        }
        catch (ChingSerials.Core.Transport.SerialTransportException ex)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_ErrorTitle"),
                ErrorMessageMapper.FormatSerialError(_localization, ex.Kind, serial.Session.CurrentPort?.PortName, ex.Message),
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error));
        }
    }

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
                StartBackgroundReproject(clearSelection: false, isWrapCatchUp: false);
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
