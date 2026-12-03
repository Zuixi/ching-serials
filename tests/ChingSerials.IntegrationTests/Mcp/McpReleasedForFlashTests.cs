using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;
using Xunit;

namespace ChingSerials.IntegrationTests.Mcp;

/// <summary>
/// Acceptance group 2: <c>release_for_flash</c> &amp; reconnect. The arbiter covers the state machine;
/// the optional com0com round-trip proves the port is actually free for an external flasher and can be
/// reopened afterwards.
/// </summary>
public sealed class McpReleasedForFlashTests
{
    [Fact]
    public void ConnectionRequest_DefaultsAreSafe_AndReleasedStateBlocksWrites()
    {
        var request = new McpConnectionRequest(McpConnectionAction.ReleaseForFlash);
        Assert.False(request.RestorePins);
        Assert.False(request.ForceStopAutomation);
        Assert.Equal(10_000, request.WaitForPortMs);

        var released = State(SessionState.Connected, released: true);

        var send = McpTabArbiter.Evaluate(released, McpTabOperationKind.PlainSend);
        Assert.False(send.Allowed);
        Assert.Equal(McpErrorCodes.ReleasedForFlash, send.ErrorCode);

        var open = McpTabArbiter.Evaluate(released, McpTabOperationKind.ConnectionOpen);
        Assert.False(open.Allowed);
        Assert.Equal(McpErrorCodes.ReleasedForFlash, open.ErrorCode);

        var expect = McpTabArbiter.Evaluate(released, McpTabOperationKind.SendAndExpect);
        Assert.False(expect.Allowed);
        Assert.Equal(McpErrorCodes.ReleasedForFlash, expect.ErrorCode);

        var pins = McpTabArbiter.Evaluate(released, McpTabOperationKind.LineControl);
        Assert.False(pins.Allowed);
        Assert.Equal(McpErrorCodes.ReleasedForFlash, pins.ErrorCode);

        // Reconnect is the documented way out of the released state.
        var reconnect = McpTabArbiter.Evaluate(released, McpTabOperationKind.ConnectionReconnect);
        Assert.True(reconnect.Allowed);

        // Releasing an already-released tab is idempotent.
        var releaseAgain = McpTabArbiter.Evaluate(released, McpTabOperationKind.ConnectionReleaseForFlash);
        Assert.True(releaseAgain.Allowed);
    }

    [Fact]
    public void ConnectionReconnect_WhileConnectedAndNotReleased_IsRejected()
    {
        var decision = McpTabArbiter.Evaluate(State(SessionState.Connected), McpTabOperationKind.ConnectionReconnect);
        Assert.False(decision.Allowed);
        Assert.Equal(McpErrorCodes.AlreadyConnected, decision.ErrorCode);
    }

    [Com0ComFact]
    public async Task Com0ComReleaseForFlash_FreesThePortForAFlasher_AndReconnectReopensIt()
    {
        var portA = Environment.GetEnvironmentVariable(Com0ComFactAttribute.PortAEnvVar)!;
        using var discovery = new Win32PortDiscoveryService();
        var transportFactory = new SerialPortStreamTransportFactory();
        var checksumRegistry = new ChecksumRegistry();

        await using var session = new PortSession(transportFactory, discovery, checksumRegistry);
        await session.ConnectAsync(CreateDescriptor(portA), new SerialConfig(BaudRate: 115200));
        Assert.Equal(SessionState.Connected, session.State);

        // release_for_flash: close the session so an external tool can own the COM port.
        await session.DisconnectAsync();

        // The "flasher" owns the port exclusively for a moment.
        await using (var flasher = new SerialPortStreamTransport())
        {
            await flasher.OpenAsync(portA, new SerialConfig(BaudRate: 115200, InitialDtr: false, InitialRts: false));
            await flasher.WriteAsync(new byte[] { 0x7F });
            await flasher.CloseAsync();
        }

        // reconnect with wait_for_port_ms: retry until the port is free again.
        var deadline = DateTime.UtcNow.AddMilliseconds(10_000);
        while (true)
        {
            try
            {
                await session.ConnectAsync(CreateDescriptor(portA), new SerialConfig(BaudRate: 115200));
                break;
            }
            catch (SerialTransportException ex) when (
                ex.Kind is SerialErrorKind.PortBusy or SerialErrorKind.PortNotFound
                && DateTime.UtcNow < deadline)
            {
                await Task.Delay(100);
            }
        }

        Assert.Equal(SessionState.Connected, session.State);
    }

    private static McpTabArbitrationState State(SessionState connection, bool released = false) =>
        new(
            connection,
            released,
            SequenceRunMode.Idle,
            SequenceRunMode.Idle,
            IsPeriodicActive: false,
            IsQuickSequenceActive: false,
            IsAutoReplyArmed: false,
            IsMcpWriteActive: false);

    private static PortDescriptor CreateDescriptor(string portName) =>
        new(
            portName,
            $"Virtual ({portName})",
            "Virtual",
            "Virtual",
            "Test",
            "Test",
            null,
            false,
            new DeviceIdentity($"port:{portName}", DeviceIdentityConfidence.PortNameOnly, null, null, null, null, null));
}
