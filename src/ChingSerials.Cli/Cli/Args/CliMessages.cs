using System.Globalization;
using ChingSerials.Core;

namespace ChingSerials.Cli.Cli.Args;

/// <summary>
/// Every English user-facing string emitted by <c>cserial</c>: usage/help text, the connect banner,
/// error lines, hints, and status notices. Keeping them here leaves a future localized resource swap
/// in one place (ADR-0012 decision 13) and keeps views and parsers free of literals.
/// </summary>
internal static class CliMessages
{
    public const string ProgramName = "cserial";

    public const string ErrorPrefix = "error: ";

    public const string NoticePrefix = "[cserial] ";

    public const string GeneralTopic = "general";

    public const string LsTopic = "ls";

    public const string ConnectTopic = "connect";

    public const string GeneralHelp =
        """
        usage: cserial <command> [options]

        commands:
          connect [<target>]   attach to a serial port
          ls                   list serial ports

        global options:
          -h, --help           show this help
              --version        show version information

        Run 'cserial connect --help' or 'cserial ls --help' for command options.
        """;

    public const string LsHelp =
        """
        usage: cserial ls [--json] [--watch]

        List serial ports without opening them.

        options:
              --json    emit a JSON array instead of the default table
              --watch   print the initial table, then +PORT / -PORT events until Ctrl+C
          -h, --help    show this help
        """;

    public const string ConnectHelp =
        """
        usage: cserial connect [<target>] [options]

        Attach to a serial port. When stdin is a Windows console the session is an interactive
        terminal passthrough; otherwise stdin/stdout stream mode is used.

        target:
          COMn | \\.\COMn | <PortName>   exact port name (case-insensitive)
          vvvv:pppp                      USB VID:PID
          last                           the last device recorded in settings.json
          <text>                         substring of the friendly name or description
          (omitted)                      the only present port

        options:
          -b, --baud <n>                baud rate (110-4000000; default: profile, else 115200)
              --data <5-8>              data bits (default: profile, else 8)
              --parity <mode>           none|odd|even|mark|space or n|o|e|m|s (default: none)
              --stop <bits>             1|1.5|2 (default: 1)
              --flow <mode>             none|rtscts|xonxoff|rtscts-xonxoff (default: none)
              --dtr                     start with DTR asserted (default: low)
              --rts                     start with RTS asserted (default: low)
              --encoding <name>         utf8|gbk|gb18030|ascii (default: profile, else utf8)
              --hex                     hex dump received bytes; conflicts with an explicit --vt
              --vt <policy>             safe|raw|strip (default: safe on console/pipe, raw on file)
              --echo                    echo typed text locally (interactive text mode only)
              --backspace <mode>        del|bs (default: del)
              --enter <mode>            cr|lf|crlf (default: cr)
              --escape <key>            exit key (default: ctrl+])
              --command-key <key>       chord prefix; none disables chords (default: ctrl+^)
              --reconnect               reconnect automatically after device loss (default)
              --no-reconnect            exit 5 when the device is removed
              --reconnect-timeout <ms>  reconnect timeout; 0 means forever
              --wait                    wait for the target to appear, and for a busy port to free
              --wait-timeout <ms>       wait timeout; 0 means forever (implies --wait)
          -l, --log <file>              record the session to a file
              --log-overwrite           overwrite an existing --log file
              --log-format <format>     text|hex|raw (default: text)
              --no-profile              ignore settings.json and device-profiles.json
              --idle-exit <ms>          stream mode: exit after RX idle (default: 1000)
              --duration <ms>           stream mode: exit after this many ms of capture
          -q, --quiet                   suppress status notices
          -h, --help                    show this help

        keys:
          ctrl+<a-z> or ctrl+[ \ ] ^ _   control characters
          0x01-0x1F                      raw control byte

        exit codes: 0 ok, 1 error, 2 usage, 3 no port, 4 port busy, 5 disconnected,
                    6 invalid config, 130 interrupted
        """;

    public const string KeyHelp =
        """
        keys:
          escape key       exit (default Ctrl+])
          command key      chord prefix (default Ctrl+^)
            b   send break          d   toggle DTR
            r   toggle RTS          c   reconnect
            s   show status         x   exit
            ?   show this help      command key again   send the literal command-key byte
        """;

    public static string ForTopic(string? topic) => topic switch
    {
        LsTopic => LsHelp,
        ConnectTopic => ConnectHelp,
        _ => GeneralHelp,
    };

    // ---- Usage / syntax errors (exit 2) -------------------------------------------------------

    public static string Error(string detail) => ErrorPrefix + detail;

    public static string Notice(string detail) => NoticePrefix + detail;

    public static string MissingCommand() => Error("missing command.");

    public static string UnknownCommand(string command) => Error($"unknown command '{command}'.");

    public static string UnknownOption(string option) => Error($"unknown option '{option}'.");

    public static string MissingOptionValue(string option) => Error($"option '{option}' requires a value.");

    public static string OptionDoesNotTakeValue(string option) => Error($"option '{option}' does not take a value.");

    public static string UnexpectedArgument(string argument) => Error($"unexpected argument '{argument}'.");

    public static string InvalidOptionValue(string option, string value) =>
        Error($"invalid value '{value}' for option '{option}'.");

    public static string InvalidNonNegativeValue(string option) =>
        Error($"option '{option}' must be a non-negative number of milliseconds.");

    public static string InvalidPositiveValue(string option) =>
        Error($"option '{option}' must be a positive number of milliseconds.");

    public static string InvalidKeySpec(string option, string value) =>
        Error($"invalid key '{value}' for '{option}'; use ctrl+<a-z>, ctrl+[ \\ ] ^ _, or 0x01-0x1F.");

    public static string ForbiddenKey(string option, string value) =>
        Error($"key '{value}' is reserved for the device and cannot be used as '{option}'.");

    public static string EscapeCommandKeyConflict() =>
        Error("--escape and --command-key must differ; pass --command-key none or another key such as ctrl+x.");

    public static string HexVtConflict() => Error("--hex cannot be combined with an explicit --vt option.");

    public static string ReconnectConflict() => Error("--reconnect and --no-reconnect cannot be combined.");

    public static string NoReconnectTimeoutConflict() =>
        Error("--no-reconnect cannot be combined with an explicit --reconnect-timeout.");

    public static string RtsFlowConflict(SerialFlowControl flowControl) =>
        Error($"--rts cannot be combined with --flow {FlowName(flowControl)}; RTS is controlled by hardware flow control.");

    public static string LogOverwriteRequiresLog() => Error("--log-overwrite requires --log.");

    public static string LogFormatRequiresLog() => Error("--log-format requires --log.");

    public static string LsWatchJsonConflict() => Error("ls --watch cannot be combined with --json.");

    public static string LastRequiresProfile() => Error("target 'last' cannot be combined with --no-profile.");

    // ---- Serial configuration errors (exit 6) -------------------------------------------------

    public static string InvalidBaudRate(int baudRate) =>
        Error($"baud rate {Invariant(baudRate)} is outside the supported range {Invariant(BaudRateRules.MinBaudRate)}-{Invariant(BaudRateRules.MaxBaudRate)}.");

    public static string InvalidDataBits(int dataBits) =>
        Error($"data bits {Invariant(dataBits)} is outside the supported range 5-8.");

    public static string InvalidSerialConfig(string detail) => Error($"invalid serial configuration: {detail}.");

    // ---- Runtime errors (exit 1/3/4/5) --------------------------------------------------------

    public static string PortNotFound(string portName) => Error($"{portName} not found.");

    public static string PortBusy(string portName) =>
        Error($"{portName} is in use by another program (another terminal, or Ching Serials). " +
              "Close it and retry, or use --wait to wait until it is free.");

    public static string NoLastDevice() => Error("no last device recorded in settings.json.");

    public static string DeviceRemoved(string portName) => Error($"{portName} removed.");

    public static string UnsentBytes(long count) => Error($"{Invariant(count)} bytes could not be sent.");

    public static string Generic(string detail) => Error(detail);

    public static string LogPathIsDirectory(string path) => Error($"log path is a directory: {path}.");

    public static string LogFileExists(string path) =>
        Error($"log file already exists: {path}; pass --log-overwrite to replace it.");

    public static string LogOpenFailed(string path, string detail) =>
        Error($"cannot open log file '{path}': {detail}");

    public static string UnsupportedConsole() =>
        Error("this console does not support virtual terminal input (Windows 10 1809+ required).");

    // ---- Status notices -----------------------------------------------------------------------

    public static string ConnectBanner(string portName, SerialConfig config, KeySpec escape, KeySpec? commandKey)
    {
        var command = commandKey is { } key ? $"{key.DisplayName} ?" : "none";
        return Notice($"{portName} connected ({FormatSerialConfig(config)}; exit: {escape.DisplayName}, cmd: {command})");
    }

    public static string RemovedWaiting(string portName) => Notice($"{portName} removed, waiting for device...");

    public static string Reconnecting(int attempt) => Notice($"reconnecting (attempt {Invariant(attempt)})");

    public static string Reconnected(string portName, string? previousPortName) =>
        previousPortName is null || string.Equals(previousPortName, portName, StringComparison.OrdinalIgnoreCase)
            ? Notice($"{portName} connected")
            : Notice($"{portName} connected (was {previousPortName})");

    public static string StillWaiting(string target, KeySpec escape) =>
        Notice($"still waiting for {target} (exit: {escape.DisplayName})...");

    public static string PortBusyWaiting(string portName) =>
        Notice($"{portName} is in use by another program; waiting...");

    public static string Disconnected(string portName) => Notice($"{portName} disconnected");

    public static string NotConnected() => Notice("not connected");

    public static string RtsHardwareControlled() => Notice("RTS is controlled by hardware flow control");

    public static string InputDropped() => Notice("input dropped (tx queue full)");

    public static string InputDiscarded() => Notice("input discarded (not connected)");

    public static string OutputDropped(long bytes) => Notice($"{Invariant(bytes)} bytes dropped (output too slow)");

    public static string RxOverrun(long bytes) => Notice($"{Invariant(bytes)} bytes dropped (rx overrun)");

    public static string UnmappableCharacters(int count, string encodingName) =>
        Notice($"{Invariant(count)} characters could not be encoded ({encodingName})");

    public static string Logging(long bytes, string path) =>
        Notice($"logged {Invariant(bytes)} bytes to {path}");

    public static string LoggingStopped(string detail) => Notice($"logging stopped: {detail}");

    public static string DtrHint() =>
        Notice("no data received; USB CDC devices may require --dtr (or Ctrl+^ d)");

    public static string MinttyHint() =>
        Notice("stdin is not a Windows console; running in stream mode. " +
               "Use Windows Terminal or conhost (or winpty) for interactive mode.");

    public static string EchoIgnoredInStream() => Notice("--echo is ignored in stream mode");

    public static string EchoIgnoredWithHex() => Notice("--echo is ignored with --hex");

    public static string IdleExitIgnored() => Notice("--idle-exit is ignored in interactive mode");

    public static string DurationIgnored() => Notice("--duration is ignored in interactive mode");

    // ---- Formatting ---------------------------------------------------------------------------

    public static string FormatSerialConfig(SerialConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var parity = config.Parity switch
        {
            SerialParity.Odd => 'O',
            SerialParity.Even => 'E',
            SerialParity.Mark => 'M',
            SerialParity.Space => 'S',
            _ => 'N',
        };

        var stopBits = config.StopBits switch
        {
            SerialStopBits.OnePointFive => "1.5",
            SerialStopBits.Two => "2",
            _ => "1",
        };

        var text = $"{Invariant(config.BaudRate)} {Invariant(config.DataBits)}{parity}{stopBits}";
        return config.FlowControl switch
        {
            SerialFlowControl.RtsCts => text + " rtscts",
            SerialFlowControl.XonXoff => text + " xonxoff",
            SerialFlowControl.RtsCtsXonXoff => text + " rtscts-xonxoff",
            _ => text,
        };
    }

    public static string FlowName(SerialFlowControl flowControl) => flowControl switch
    {
        SerialFlowControl.RtsCts => "rtscts",
        SerialFlowControl.XonXoff => "xonxoff",
        SerialFlowControl.RtsCtsXonXoff => "rtscts-xonxoff",
        _ => "none",
    };

    private static string Invariant(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Invariant(long value) => value.ToString(CultureInfo.InvariantCulture);
}
