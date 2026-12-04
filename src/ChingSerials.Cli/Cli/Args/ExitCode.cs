namespace ChingSerials.Cli.Cli.Args;

internal enum ExitCode
{
    Success = 0,
    Error = 1,
    Usage = 2,
    PortNotFound = 3,
    PortBusy = 4,
    Disconnected = 5,
    InvalidConfig = 6,
    Interrupted = 130,
}
