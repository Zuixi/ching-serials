using System.Globalization;
using ChingSerials.Cli.Cli.Args;
using ChingSerials.Core;
using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;

namespace ChingSerials.Cli.Cli.Terminal;

/// <summary>
/// Mutable explicit DTR/RTS state that the command-key chords toggle and the reconnect
/// controller restores after a re-enumeration (C2).
/// </summary>
internal sealed class ExplicitPinState
{
    public bool ActiveDtr { get; set; }

    public bool ActiveRts { get; set; }
}

/// <summary>Outcome of a command-key chord.</summary>
internal readonly record struct ChordResult(bool ShouldExit)
{
    public static ChordResult Continue => new(false);
}

/// <summary>
/// Executes the Spec 13 §5.3 command-key chords against a <see cref="IPortSession"/>.
/// Pure orchestration: all notices are routed through the injected callback and no console
/// I/O happens here.
/// </summary>
internal sealed class ChordHandler
{
    internal static string NotConnectedNotice => CliMessages.NotConnected();
    internal static string HardwareRtsNotice => CliMessages.RtsHardwareControlled();

    private const int BreakDurationMs = 250;

    private readonly IPortSession _session;
    private readonly ExplicitPinState _pinState;
    private readonly Func<CancellationToken, Task> _reconnectAsync;
    private readonly Action<string> _notice;
    private readonly Func<IPortSession, string> _statusFormatter;
    private readonly Func<string> _helpFormatter;

    public ChordHandler(
        IPortSession session,
        ExplicitPinState pinState,
        Func<CancellationToken, Task> reconnectAsync,
        Action<string> notice,
        Func<IPortSession, string>? statusFormatter = null,
        Func<string>? helpFormatter = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(pinState);
        ArgumentNullException.ThrowIfNull(reconnectAsync);
        ArgumentNullException.ThrowIfNull(notice);

        _session = session;
        _pinState = pinState;
        _reconnectAsync = reconnectAsync;
        _notice = notice;
        _statusFormatter = statusFormatter ?? FormatStatus;
        _helpFormatter = helpFormatter ?? FormatHelp;
    }

    /// <summary>Handles one chord key; unknown keys are ignored.</summary>
    public async Task<ChordResult> HandleAsync(char key, CancellationToken cancellationToken = default)
    {
        switch (char.ToLowerInvariant(key))
        {
            case 'b':
                await HandleBreakAsync(cancellationToken).ConfigureAwait(false);
                return ChordResult.Continue;

            case 'd':
                HandleDtr();
                return ChordResult.Continue;

            case 'r':
                HandleRts();
                return ChordResult.Continue;

            case 'c':
                await _reconnectAsync(cancellationToken).ConfigureAwait(false);
                return ChordResult.Continue;

            case 's':
                _notice(_statusFormatter(_session));
                return ChordResult.Continue;

            case 'x':
                return new ChordResult(ShouldExit: true);

            case '?':
                _notice(_helpFormatter());
                return ChordResult.Continue;

            default:
                return ChordResult.Continue;
        }
    }

    /// <summary>Formats the <c>s</c> chord status line.</summary>
    internal static string FormatStatus(IPortSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        var config = session.CurrentConfig;
        var traffic = session.Traffic;
        var pins = session.CurrentPins;
        var portName = session.CurrentPort?.PortName ?? "<none>";

        return string.Create(
            CultureInfo.InvariantCulture,
            $"[cserial] {portName} {config.BaudRate} {config.DataBits}{ParityLetter(config.Parity)}{StopBitsText(config.StopBits)} flow={FlowText(config.FlowControl)} state={session.State} rx={traffic.RxBytes} tx={traffic.TxBytes} DTR={Bit(pins.Dtr)} RTS={Bit(pins.Rts)} CTS={Bit(pins.Cts)} DSR={Bit(pins.Dsr)} CD={Bit(pins.Cd)} RI={Bit(pins.Ri)}");
    }

    /// <summary>Formats the <c>?</c> chord help line.</summary>
    internal static string FormatHelp() =>
        "[cserial] chords: b=break d=DTR r=RTS c=reconnect s=status x=exit ?=help";

    private async Task HandleBreakAsync(CancellationToken cancellationToken)
    {
        if (_session.State != SessionState.Connected)
        {
            _notice(NotConnectedNotice);
            return;
        }

        try
        {
            await _session.SendBreakAsync(BreakDurationMs, cancellationToken).ConfigureAwait(false);
        }
        catch (SerialTransportException exception) when (exception.Kind is SerialErrorKind.PortNotFound or SerialErrorKind.DeviceRemoved)
        {
            // A send-break racing a disconnect or unplug is "not connected", never exit code 1 or 3.
            _notice(NotConnectedNotice);
        }
    }

    private void HandleDtr()
    {
        if (_session.State != SessionState.Connected)
        {
            _notice(NotConnectedNotice);
            return;
        }

        _pinState.ActiveDtr = !_pinState.ActiveDtr;
        _session.SetDtr(_pinState.ActiveDtr);

        // SetDtr is void and silently no-ops when the transport closed concurrently, so report
        // the pin state the session actually observed.
        _notice($"[cserial] DTR {(BitWord(_session.CurrentPins.Dtr))}");
    }

    private void HandleRts()
    {
        if (_session.State != SessionState.Connected)
        {
            _notice(NotConnectedNotice);
            return;
        }

        if (_session.CurrentConfig.FlowControl is SerialFlowControl.RtsCts or SerialFlowControl.RtsCtsXonXoff)
        {
            _notice(HardwareRtsNotice);
            return;
        }

        _pinState.ActiveRts = !_pinState.ActiveRts;
        _session.SetRts(_pinState.ActiveRts);
        _notice($"[cserial] RTS {(BitWord(_session.CurrentPins.Rts))}");
    }

    private static string ParityLetter(SerialParity parity) => parity switch
    {
        SerialParity.None => "N",
        SerialParity.Odd => "O",
        SerialParity.Even => "E",
        SerialParity.Mark => "M",
        SerialParity.Space => "S",
        _ => "?",
    };

    private static string StopBitsText(SerialStopBits stopBits) => stopBits switch
    {
        SerialStopBits.One => "1",
        SerialStopBits.OnePointFive => "1.5",
        SerialStopBits.Two => "2",
        _ => "?",
    };

    private static string FlowText(SerialFlowControl flowControl) => flowControl switch
    {
        SerialFlowControl.None => "none",
        SerialFlowControl.RtsCts => "rtscts",
        SerialFlowControl.XonXoff => "xonxoff",
        SerialFlowControl.RtsCtsXonXoff => "rtscts-xonxoff",
        _ => "unknown",
    };

    private static string Bit(bool value) => value ? "1" : "0";

    private static string BitWord(bool value) => value ? "on" : "off";
}
