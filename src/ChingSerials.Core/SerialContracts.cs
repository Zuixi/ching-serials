namespace ChingSerials.Core;

public enum SerialParity : byte
{
    None,
    Odd,
    Even,
    Mark,
    Space,
}

public enum SerialStopBits : byte
{
    One,
    OnePointFive,
    Two,
}

public enum SerialFlowControl : byte
{
    None,
    RtsCts,
    XonXoff,
    RtsCtsXonXoff,
}

public sealed record SerialConfig(
    int BaudRate = 115200,
    int DataBits = 8,
    SerialParity Parity = SerialParity.None,
    SerialStopBits StopBits = SerialStopBits.One,
    SerialFlowControl FlowControl = SerialFlowControl.None,
    bool InitialDtr = false,
    bool InitialRts = false);

public readonly record struct PinSignals(
    bool Dtr,
    bool Rts,
    bool Cts,
    bool Dsr,
    bool Cd,
    bool Ri);

public enum SerialErrorKind : byte
{
    None = 0,
    PortNotFound,
    PortBusy,
    AccessDenied,
    InvalidConfig,
    DeviceRemoved,
    ReadFailed,
    WriteFailed,
    Timeout,
    Unknown,
}

public enum SessionState : byte
{
    Disconnected = 0,
    Connecting,
    Connected,
    Reconnecting,
}
