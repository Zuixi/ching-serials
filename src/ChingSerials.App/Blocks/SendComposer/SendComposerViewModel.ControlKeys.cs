using ChingSerials.App.Shell;
using ChingSerials.Core.Transport;
using CommunityToolkit.Mvvm.Input;

namespace ChingSerials.App.Blocks.SendComposer;

public sealed partial class SendComposerViewModel
{
    private const byte CtrlCByte = 0x03;
    private const byte CtrlDByte = 0x04;
    private const byte CtrlZByte = 0x1A;
    private const byte EscapeByte = 0x1B;

    [RelayCommand]
    public Task SendCtrlCAsync() => SendControlByteAsync(CtrlCByte);

    [RelayCommand]
    public Task SendCtrlDAsync() => SendControlByteAsync(CtrlDByte);

    [RelayCommand]
    public Task SendCtrlZAsync() => SendControlByteAsync(CtrlZByte);

    [RelayCommand]
    public Task SendEscAsync() => SendControlByteAsync(EscapeByte);

    public void Receive(SendControlKeyMessage message) =>
        _dispatcher.Enqueue(() => SendControlByteAsync(message.ControlByte).Forget());

    public async Task SendControlByteAsync(byte controlByte)
    {
        if (!CanSendControlKey)
        {
            return;
        }

        try
        {
            await _workspace.Session.SendRawAsync(new[] { controlByte });
        }
        catch (SerialTransportException ex)
        {
            ShowSerialSendError(ex);
        }
        catch (InvalidOperationException)
        {
            ShowNotConnectedWarning();
        }
    }
}
