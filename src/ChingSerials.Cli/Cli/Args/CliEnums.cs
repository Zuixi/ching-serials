namespace ChingSerials.Cli.Cli.Args;

internal enum VtPolicy : byte
{
    Safe = 0,
    Raw = 1,
    Strip = 2,
}

internal enum EnterKeyMode : byte
{
    Cr = 0,
    Lf = 1,
    CrLf = 2,
}

internal enum BackspaceMode : byte
{
    Del = 0,
    Bs = 1,
}

internal enum CliLogFormat : byte
{
    Text = 0,
    Hex = 1,
    Raw = 2,
}
