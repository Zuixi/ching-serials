using System.Text.Json.Nodes;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Mcp;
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

        // Exercise the real MCP ReleasedForFlash state machine end-to-end through ChingSerials.Mcp --headless.
        await using var process = McpProcess.Start(
            McpExecutableLocator.Require(),
            "--headless",
            "--port",
            portA,
            "--baud",
            "115200",
            "--allow-write",
            "--allow-hardware-control");

        var initialize = await process.InitializeAsync("2025-11-25");
        Assert.NotNull(initialize["result"]);

        var discover = await process.CallToolAsync(2, "serial_discover");
        var tabs = discover["result"]!["structuredContent"]!["tabs"]!.AsArray();
        var tab = Assert.Single(tabs)!;
        var tabId = tab["tab_id"]!.GetValue<string>();
        Assert.Equal("connected", tab["state"]!.GetValue<string>());

        // 1. release_for_flash detaches the OS handle while keeping the tab in ReleasedForFlash.
        var release = await process.CallToolAsync(
            3,
            "serial_connection",
            new JsonObject
            {
                ["action"] = "release_for_flash",
                ["tab_id"] = tabId,
            });
        Assert.False(release["result"]!["isError"]?.GetValue<bool>() ?? false);
        Assert.True(release["result"]!["structuredContent"]!["is_released_for_flash"]!.GetValue<bool>());

        // 2. Writes must be rejected with RELEASED_FOR_FLASH while released.
        var blockedSend = await process.CallToolAsync(
            4,
            "serial_send",
            new JsonObject
            {
                ["tab_id"] = tabId,
                ["payload"] = "ping",
                ["format"] = "text",
            });
        Assert.True(blockedSend["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(
            McpErrorCodes.ReleasedForFlash,
            blockedSend["result"]!["structuredContent"]!["error_code"]!.GetValue<string>());

        // 3. An external flasher can now own the COM port exclusively.
        await using (var flasher = new SerialPortStreamTransport())
        {
            await flasher.OpenAsync(portA, new SerialConfig(BaudRate: 115200, InitialDtr: false, InitialRts: false));
            await flasher.WriteAsync(new byte[] { 0x7F });
            await flasher.CloseAsync();
        }

        // 4. reconnect reopens the port and leaves the tab ready for normal MCP sends.
        var reconnect = await process.CallToolAsync(
            5,
            "serial_connection",
            new JsonObject
            {
                ["action"] = "reconnect",
                ["tab_id"] = tabId,
                ["wait_for_port_ms"] = 10_000,
            });
        Assert.False(reconnect["result"]!["isError"]?.GetValue<bool>() ?? false);
        Assert.True(reconnect["result"]!["structuredContent"]!["is_connected"]!.GetValue<bool>());
        Assert.False(reconnect["result"]!["structuredContent"]!["is_released_for_flash"]!.GetValue<bool>());

        var sendAfter = await process.CallToolAsync(
            6,
            "serial_send",
            new JsonObject
            {
                ["tab_id"] = tabId,
                ["payload"] = "ok",
                ["format"] = "text",
            });
        Assert.False(sendAfter["result"]!["isError"]?.GetValue<bool>() ?? false);

        var (exitCode, _) = await process.CloseStdinAndWaitAsync(timeoutMs: 15_000);
        Assert.Equal(0, exitCode);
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
}
