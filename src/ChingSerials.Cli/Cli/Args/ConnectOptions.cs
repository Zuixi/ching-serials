using ChingSerials.Core;

namespace ChingSerials.Cli.Cli.Args;

/// <summary>
/// Parsed <c>connect</c> options. Nullable members distinguish "not supplied on the command line"
/// (so the saved profile or the built-in default applies) from an explicit value.
/// </summary>
internal sealed record ConnectOptions
{
    /// <summary>Positional target; <c>null</c> when omitted (resolve the only present port).</summary>
    public string? Target { get; init; }

    public int? Baud { get; init; }

    public int? DataBits { get; init; }

    public SerialParity? Parity { get; init; }

    public SerialStopBits? StopBits { get; init; }

    public SerialFlowControl? FlowControl { get; init; }

    /// <summary>Starts with DTR asserted; default <c>false</c> (C2: lines are never raised implicitly).</summary>
    public bool Dtr { get; init; }

    /// <summary>Starts with RTS asserted; default <c>false</c> (C2: lines are never raised implicitly).</summary>
    public bool Rts { get; init; }

    public TextEncodingKind? Encoding { get; init; }

    public bool Hex { get; init; }

    /// <summary>Explicit <c>--vt</c> policy; <c>null</c> means "choose from the stdout file type".</summary>
    public VtPolicy? Vt { get; init; }

    /// <summary>True when the user supplied <c>--vt</c> (an implicit default never conflicts with <c>--hex</c>).</summary>
    public bool VtExplicit => Vt is not null;

    public bool Echo { get; init; }

    public BackspaceMode Backspace { get; init; } = BackspaceMode.Del;

    public EnterKeyMode Enter { get; init; } = EnterKeyMode.Cr;

    public KeySpec Escape { get; init; } = KeySpec.DefaultEscape;

    /// <summary>Chord prefix; <c>null</c> after <c>--command-key none</c>.</summary>
    public KeySpec? CommandKey { get; init; } = KeySpec.DefaultCommandKey;

    /// <summary>True when the user supplied <c>--escape</c>.</summary>
    public bool EscapeExplicit { get; init; }

    /// <summary>True when the user supplied <c>--command-key</c> (including <c>none</c>).</summary>
    public bool CommandKeyExplicit { get; init; }

    /// <summary>True when the user supplied <c>--reconnect</c>.</summary>
    public bool ReconnectExplicit { get; init; }

    /// <summary>Automatic reconnect is on unless <c>--no-reconnect</c> was given.</summary>
    public bool NoReconnect { get; init; }

    public int? ReconnectTimeoutMs { get; init; }

    public bool Wait { get; init; }

    public int? WaitTimeoutMs { get; init; }

    public string? LogPath { get; init; }

    public bool LogOverwrite { get; init; }

    public CliLogFormat? LogFormat { get; init; }

    public bool NoProfile { get; init; }

    public int? IdleExitMs { get; init; }

    public int? DurationMs { get; init; }

    public bool Quiet { get; init; }

    /// <summary>Reconnect is enabled unless the user passed <c>--no-reconnect</c>.</summary>
    public bool ReconnectEnabled => !NoReconnect;
}

/// <summary>
/// Parsers for the option value vocabularies accepted on the <c>connect</c> command line. They are
/// pure token-to-enum mappers; <see cref="ArgParser"/> owns the control flow and diagnostics.
/// </summary>
internal static class ConnectOptionValues
{
    public static bool TryParseParity(string text, out SerialParity parity)
    {
        switch (text.Trim().ToUpperInvariant())
        {
            case "NONE":
            case "N":
                parity = SerialParity.None;
                return true;
            case "ODD":
            case "O":
                parity = SerialParity.Odd;
                return true;
            case "EVEN":
            case "E":
                parity = SerialParity.Even;
                return true;
            case "MARK":
            case "M":
                parity = SerialParity.Mark;
                return true;
            case "SPACE":
            case "S":
                parity = SerialParity.Space;
                return true;
            default:
                parity = SerialParity.None;
                return false;
        }
    }

    public static bool TryParseStopBits(string text, out SerialStopBits stopBits)
    {
        switch (text.Trim())
        {
            case "1":
                stopBits = SerialStopBits.One;
                return true;
            case "1.5":
                stopBits = SerialStopBits.OnePointFive;
                return true;
            case "2":
                stopBits = SerialStopBits.Two;
                return true;
            default:
                stopBits = SerialStopBits.One;
                return false;
        }
    }

    public static bool TryParseFlowControl(string text, out SerialFlowControl flowControl)
    {
        switch (text.Trim().ToUpperInvariant())
        {
            case "NONE":
                flowControl = SerialFlowControl.None;
                return true;
            case "RTSCTS":
                flowControl = SerialFlowControl.RtsCts;
                return true;
            case "XONXOFF":
                flowControl = SerialFlowControl.XonXoff;
                return true;
            case "RTSCTS-XONXOFF":
                flowControl = SerialFlowControl.RtsCtsXonXoff;
                return true;
            default:
                flowControl = SerialFlowControl.None;
                return false;
        }
    }

    public static bool TryParseEncoding(string text, out TextEncodingKind encoding)
    {
        switch (text.Trim().ToUpperInvariant())
        {
            case "UTF8":
                encoding = TextEncodingKind.Utf8;
                return true;
            case "GBK":
                encoding = TextEncodingKind.Gbk;
                return true;
            case "GB18030":
                encoding = TextEncodingKind.Gb18030;
                return true;
            case "ASCII":
                encoding = TextEncodingKind.Ascii;
                return true;
            default:
                encoding = TextEncodingKind.Utf8;
                return false;
        }
    }

    public static bool TryParseVtPolicy(string text, out VtPolicy vtPolicy)
    {
        switch (text.Trim().ToUpperInvariant())
        {
            case "SAFE":
                vtPolicy = VtPolicy.Safe;
                return true;
            case "RAW":
                vtPolicy = VtPolicy.Raw;
                return true;
            case "STRIP":
                vtPolicy = VtPolicy.Strip;
                return true;
            default:
                vtPolicy = VtPolicy.Safe;
                return false;
        }
    }

    public static bool TryParseBackspace(string text, out BackspaceMode backspace)
    {
        switch (text.Trim().ToUpperInvariant())
        {
            case "DEL":
                backspace = BackspaceMode.Del;
                return true;
            case "BS":
                backspace = BackspaceMode.Bs;
                return true;
            default:
                backspace = BackspaceMode.Del;
                return false;
        }
    }

    public static bool TryParseEnterKey(string text, out EnterKeyMode enter)
    {
        switch (text.Trim().ToUpperInvariant())
        {
            case "CR":
                enter = EnterKeyMode.Cr;
                return true;
            case "LF":
                enter = EnterKeyMode.Lf;
                return true;
            case "CRLF":
                enter = EnterKeyMode.CrLf;
                return true;
            default:
                enter = EnterKeyMode.Cr;
                return false;
        }
    }

    public static bool TryParseLogFormat(string text, out CliLogFormat logFormat)
    {
        switch (text.Trim().ToUpperInvariant())
        {
            case "TEXT":
                logFormat = CliLogFormat.Text;
                return true;
            case "HEX":
                logFormat = CliLogFormat.Hex;
                return true;
            case "RAW":
                logFormat = CliLogFormat.Raw;
                return true;
            default:
                logFormat = CliLogFormat.Text;
                return false;
        }
    }
}
