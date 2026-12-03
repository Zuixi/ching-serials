using System.Text;
using ChingSerials.App.Tests.Support;
using ChingSerials.Core;
using ChingSerials.Core.Mcp;
using Xunit;

namespace ChingSerials.App.Tests;

/// <summary>
/// M11.4 Bus Monitor surface: strictly passive, auth defaults off, and agent notes commit a
/// <c>[MCP]</c>-origin marker into the merged frame store without touching either port.
/// </summary>
public sealed class BusMonitorMcpTests
{
    [Fact]
    public async Task NewBusTab_HasNoMcpGrant()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateBusMonitorWorkspace();

        Assert.False(workspace.IsMcpAuthorized);
        Assert.Null(workspace.AuthorizedDeviceFingerprint);
    }

    [Fact]
    public async Task SetMcpAuthorized_RaisesStateAndMetadataChanges()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateBusMonitorWorkspace();
        var stateChanges = 0;
        var metadataChanges = 0;
        workspace.McpStateChanged += (_, _) => stateChanges++;
        workspace.TabMetadataChanged += (_, _) => metadataChanges++;

        workspace.SetMcpAuthorized(true, "usb:bus-device");

        Assert.True(workspace.IsMcpAuthorized);
        Assert.Equal("usb:bus-device", workspace.AuthorizedDeviceFingerprint);
        Assert.Equal(1, stateChanges);
        Assert.Equal(1, metadataChanges);
    }

    [Fact]
    public async Task AppendMcpNote_CommitsAMcpOriginMarker()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateBusMonitorWorkspace();

        var result = await workspace.AppendMcpNoteAsync("flash started");

        Assert.True(result.Success, result.Message);
        Assert.Equal(workspace.Frames.LatestSequenceId, result.Value);

        var frames = workspace.Frames.SnapshotAll();
        var marker = Assert.Single(frames);
        Assert.Equal(result.Value, marker.SequenceId);
        Assert.Equal(FrameDirection.Marker, marker.Direction);
        Assert.Equal(FrameOrigin.Mcp, marker.Origin);
        Assert.Equal(
            "marker:agent_note:flash started",
            Encoding.UTF8.GetString(marker.Payload.Span));
    }

    [Fact]
    public async Task AppendMcpNote_RejectsEmptyText()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateBusMonitorWorkspace();

        var result = await workspace.AppendMcpNoteAsync("   ");

        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.InvalidArgument, result.ErrorCode);
        Assert.Empty(workspace.Frames.SnapshotAll());
    }

    [Fact]
    public async Task AppendMcpNote_DoesNotStartEitherMonitorChannel()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateBusMonitorWorkspace();

        await workspace.AppendMcpNoteAsync("note");

        Assert.Equal(ChingSerials.Core.Session.BusMonitorState.Disconnected, workspace.MonitorSession.State);
        Assert.Equal(ChingSerials.Core.SessionState.Disconnected, workspace.MonitorSession.StateA);
        Assert.Equal(ChingSerials.Core.SessionState.Disconnected, workspace.MonitorSession.StateB);
    }

    [Fact]
    public async Task BusGrant_IsBoundToThePairAndSurvivesRestartOfTheSamePair()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateBusMonitorWorkspace();
        workspace.SelectedPortA = CreateDescriptor(env, "DEMO-BUS-A", "bus:a:v1");
        workspace.SelectedPortB = CreateDescriptor(env, "DEMO-BUS-B", "bus:b:v1");

        const string pair = "bus:a:v1|bus:b:v1";
        workspace.SetMcpAuthorized(true, pair);

        await workspace.StartMonitoringAsync();
        try
        {
            Assert.True(workspace.IsMcpAuthorized);
            Assert.Equal(pair, workspace.AuthorizedDeviceFingerprint);
        }
        finally
        {
            await workspace.StopMonitoringAsync();
        }

        // Restarting the same A+B pair must not revoke the user's grant.
        await workspace.StartMonitoringAsync();
        try
        {
            Assert.True(workspace.IsMcpAuthorized);
            Assert.Equal(pair, workspace.AuthorizedDeviceFingerprint);
        }
        finally
        {
            await workspace.StopMonitoringAsync();
        }
    }

    [Fact]
    public async Task BusGrant_IsRevokedWhenEitherMonitoredPortChanges()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateBusMonitorWorkspace();
        workspace.SelectedPortA = CreateDescriptor(env, "DEMO-BUS-A", "bus:a:v1");
        workspace.SelectedPortB = CreateDescriptor(env, "DEMO-BUS-B", "bus:b:v1");
        workspace.SetMcpAuthorized(true, "bus:a:v1|bus:b:v1");

        await workspace.StartMonitoringAsync();
        await workspace.StopMonitoringAsync();
        Assert.True(workspace.IsMcpAuthorized);

        workspace.SelectedPortB = CreateDescriptor(env, "DEMO-BUS-C", "bus:c:v1");
        await workspace.StartMonitoringAsync();
        try
        {
            Assert.False(workspace.IsMcpAuthorized);
            Assert.Null(workspace.AuthorizedDeviceFingerprint);
        }
        finally
        {
            await workspace.StopMonitoringAsync();
        }
    }

    [Fact]
    public async Task SetMcpAuthorized_RefusesAnUnboundGrant()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateBusMonitorWorkspace();

        workspace.SetMcpAuthorized(true);

        Assert.False(workspace.IsMcpAuthorized);
        Assert.Null(workspace.AuthorizedDeviceFingerprint);
    }

    private static ChingSerials.Core.Discovery.PortDescriptor CreateDescriptor(
        TestEnvironment env,
        string portName,
        string fingerprint) =>
        env.DemoPort with
        {
            PortName = portName,
            DisplayName = portName,
            DeviceInstanceId = $@"DEMO\BUS\{portName}",
            Identity = env.DemoPort.Identity with
            {
                Fingerprint = fingerprint,
                SerialNumber = portName,
            },
        };
}
