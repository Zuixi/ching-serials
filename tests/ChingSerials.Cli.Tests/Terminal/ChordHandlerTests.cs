using ChingSerials.Cli.Cli.Terminal;
using ChingSerials.Cli.Tests.Terminal.Fakes;
using ChingSerials.Core;
using Xunit;

namespace ChingSerials.Cli.Tests.Terminal;

public sealed class ChordHandlerTests
{
    [Fact]
    public async Task Break_WhenDisconnected_ReportsNotConnected()
    {
        var session = CreateSession(SessionState.Disconnected);
        var notices = new List<string>();
        var handler = CreateHandler(session, new ExplicitPinState(), notices);

        var result = await handler.HandleAsync('b');

        Assert.False(result.ShouldExit);
        Assert.Equal(0, session.BreakCallCount);
        Assert.Equal(ChordHandler.NotConnectedNotice, Assert.Single(notices));
    }

    [Fact]
    public async Task Break_WhenConnected_SendsBreak()
    {
        var session = CreateSession();
        var notices = new List<string>();
        var handler = CreateHandler(session, new ExplicitPinState(), notices);

        await handler.HandleAsync('b');

        Assert.Equal(1, session.BreakCallCount);
        Assert.Equal(250, session.BreakDurationMs);
        Assert.Empty(notices);
    }

    [Fact]
    public async Task Break_WhenPortVanishesDuringSend_ReportsNotConnectedInsteadOfThrowing()
    {
        var session = CreateSession();
        session.ThrowPortNotFoundOnBreak = true;
        var notices = new List<string>();
        var handler = CreateHandler(session, new ExplicitPinState(), notices);

        var result = await handler.HandleAsync('b');

        Assert.False(result.ShouldExit);
        Assert.Equal(ChordHandler.NotConnectedNotice, Assert.Single(notices));
    }

    [Fact]
    public async Task Break_WhenDeviceRemovedDuringSend_ReportsNotConnectedInsteadOfThrowing()
    {
        var session = CreateSession();
        session.BreakErrorKind = SerialErrorKind.DeviceRemoved;
        var notices = new List<string>();
        var handler = CreateHandler(session, new ExplicitPinState(), notices);

        var result = await handler.HandleAsync('b');

        Assert.False(result.ShouldExit);
        Assert.Equal(ChordHandler.NotConnectedNotice, Assert.Single(notices));
    }

    [Fact]
    public async Task Dtr_WhenDisconnected_ReportsNotConnected()
    {
        var session = CreateSession(SessionState.Disconnected);
        var pins = new ExplicitPinState();
        var notices = new List<string>();
        var handler = CreateHandler(session, pins, notices);

        await handler.HandleAsync('d');

        Assert.False(pins.ActiveDtr);
        Assert.Empty(session.DtrCalls);
        Assert.Equal(ChordHandler.NotConnectedNotice, Assert.Single(notices));
    }

    [Fact]
    public async Task Dtr_WhenConnected_TogglesAndReportsObservedState()
    {
        var session = CreateSession();
        var pins = new ExplicitPinState();
        var notices = new List<string>();
        var handler = CreateHandler(session, pins, notices);

        await handler.HandleAsync('d');

        Assert.True(pins.ActiveDtr);
        Assert.True(Assert.Single(session.DtrCalls));
        Assert.Contains("DTR on", Assert.Single(notices), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dtr_WhenTransportSilentlyIgnoresToggle_ReportsObservedState()
    {
        var session = CreateSession();
        session.SimulateClosedTransport = true;
        var pins = new ExplicitPinState();
        var notices = new List<string>();
        var handler = CreateHandler(session, pins, notices);

        await handler.HandleAsync('d');

        Assert.True(pins.ActiveDtr);
        Assert.Contains("DTR off", Assert.Single(notices), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SerialFlowControl.RtsCts)]
    [InlineData(SerialFlowControl.RtsCtsXonXoff)]
    public async Task Rts_UnderHardwareFlowControl_DoesNotToggle(SerialFlowControl flowControl)
    {
        var session = CreateSession(flowControl: flowControl);
        var pins = new ExplicitPinState();
        var notices = new List<string>();
        var handler = CreateHandler(session, pins, notices);

        await handler.HandleAsync('r');

        Assert.False(pins.ActiveRts);
        Assert.Empty(session.RtsCalls);
        Assert.Equal(ChordHandler.HardwareRtsNotice, Assert.Single(notices));
    }

    [Fact]
    public async Task Rts_WhenDisconnected_ReportsNotConnected()
    {
        var session = CreateSession(SessionState.Disconnected);
        var notices = new List<string>();
        var handler = CreateHandler(session, new ExplicitPinState(), notices);

        await handler.HandleAsync('r');

        Assert.Empty(session.RtsCalls);
        Assert.Equal(ChordHandler.NotConnectedNotice, Assert.Single(notices));
    }

    [Fact]
    public async Task Rts_WithoutHardwareFlowControl_TogglesAndReportsObservedState()
    {
        var session = CreateSession();
        var pins = new ExplicitPinState();
        var notices = new List<string>();
        var handler = CreateHandler(session, pins, notices);

        await handler.HandleAsync('r');

        Assert.True(pins.ActiveRts);
        Assert.True(Assert.Single(session.RtsCalls));
        Assert.Contains("RTS on", Assert.Single(notices), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rts_WhenTransportSilentlyIgnoresToggle_ReportsObservedState()
    {
        var session = CreateSession();
        session.SimulateClosedTransport = true;
        var pins = new ExplicitPinState();
        var notices = new List<string>();
        var handler = CreateHandler(session, pins, notices);

        await handler.HandleAsync('r');

        Assert.True(pins.ActiveRts);
        Assert.Contains("RTS off", Assert.Single(notices), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Status_ReportsPortConfigStateTrafficAndPins()
    {
        var session = CreateSession();
        session.CurrentConfig = new SerialConfig(
            BaudRate: 921600,
            Parity: SerialParity.Even,
            FlowControl: SerialFlowControl.RtsCts);
        session.Traffic = new TrafficSnapshot(100, 50, 2, 1, 0, 0);
        session.CurrentPins = new PinSignals(Dtr: true, Rts: false, Cts: true, Dsr: false, Cd: true, Ri: false);
        var notices = new List<string>();
        var handler = CreateHandler(session, new ExplicitPinState(), notices);

        await handler.HandleAsync('s');

        var status = Assert.Single(notices);
        Assert.Contains("COM7", status, StringComparison.Ordinal);
        Assert.Contains("921600", status, StringComparison.Ordinal);
        Assert.Contains("8E1", status, StringComparison.Ordinal);
        Assert.Contains("flow=rtscts", status, StringComparison.Ordinal);
        Assert.Contains("state=Connected", status, StringComparison.Ordinal);
        Assert.Contains("rx=100", status, StringComparison.Ordinal);
        Assert.Contains("tx=50", status, StringComparison.Ordinal);
        Assert.Contains("DTR=1", status, StringComparison.Ordinal);
        Assert.Contains("RTS=0", status, StringComparison.Ordinal);
        Assert.Contains("CTS=1", status, StringComparison.Ordinal);
        Assert.Contains("DSR=0", status, StringComparison.Ordinal);
        Assert.Contains("CD=1", status, StringComparison.Ordinal);
        Assert.Contains("RI=0", status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reconnect_InvokesCallback()
    {
        var session = CreateSession();
        var reconnects = 0;
        var handler = new ChordHandler(
            session,
            new ExplicitPinState(),
            _ =>
            {
                reconnects++;
                return Task.CompletedTask;
            },
            static _ => { });

        var result = await handler.HandleAsync('c');

        Assert.Equal(1, reconnects);
        Assert.False(result.ShouldExit);
    }

    [Fact]
    public async Task Exit_ReturnsShouldExit()
    {
        var session = CreateSession();
        var handler = CreateHandler(session, new ExplicitPinState(), []);

        var result = await handler.HandleAsync('x');

        Assert.True(result.ShouldExit);
    }

    [Fact]
    public async Task Exit_IsCaseInsensitive()
    {
        var session = CreateSession();
        var handler = CreateHandler(session, new ExplicitPinState(), []);

        var result = await handler.HandleAsync('X');

        Assert.True(result.ShouldExit);
    }

    [Fact]
    public async Task Help_EmitsKeyHelp()
    {
        var session = CreateSession();
        var notices = new List<string>();
        var handler = CreateHandler(session, new ExplicitPinState(), notices);

        await handler.HandleAsync('?');

        Assert.Contains("chords", Assert.Single(notices), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownKey_IsIgnored()
    {
        var session = CreateSession();
        var notices = new List<string>();
        var handler = CreateHandler(session, new ExplicitPinState(), notices);

        var result = await handler.HandleAsync('q');

        Assert.False(result.ShouldExit);
        Assert.Empty(notices);
    }

    private static FakePortSession CreateSession(
        SessionState state = SessionState.Connected,
        SerialFlowControl flowControl = SerialFlowControl.None) => new()
        {
            State = state,
            CurrentConfig = new SerialConfig(FlowControl: flowControl),
            CurrentPort = FakePortSession.CreateDescriptor("COM7"),
        };

    private static ChordHandler CreateHandler(
        FakePortSession session,
        ExplicitPinState pins,
        List<string> notices) => new(
        session,
        pins,
        static _ => Task.CompletedTask,
        notices.Add);
}
