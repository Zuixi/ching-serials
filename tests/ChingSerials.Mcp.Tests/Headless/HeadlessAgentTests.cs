using ChingSerials.Core;
using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Headless;
using ChingSerials.Mcp.Tests.Support;
using Xunit;

namespace ChingSerials.Mcp.Tests.Headless;

/// <summary>
/// Headless authorization profile, pinned-port isolation and 8N1/DTR-RTS-low defaults
/// (Spec 12 §7.5, ADR-0011 §2.2).
/// </summary>
public sealed class HeadlessAgentTests
{
    private static readonly McpRequestContext _context =
        new(McpTransportKind.HeadlessStdio, "headless-tests");

    [Fact]
    public void Synthetic_tab_id_is_deterministic_and_case_insensitive()
    {
        var upper = HeadlessSerialAgentService.ComputeSyntheticTabId("COM7");
        var lower = HeadlessSerialAgentService.ComputeSyntheticTabId("com7");

        Assert.Equal(upper, lower);
        Assert.NotEqual(upper, HeadlessSerialAgentService.ComputeSyntheticTabId("COM8"));
        Assert.NotEqual(Guid.Empty, upper);
    }

    [Fact]
    public async Task Pinned_port_opens_8N1_with_dtr_and_rts_low()
    {
        var discovery = new FakePortDiscovery(TestPorts.Create("COM7"), TestPorts.Create("COM8"));
        var transports = new LoopbackTransportFactory();
        using var paths = new TestStoragePaths();
        await using var service = CreateService(
            new HeadlessOptions("COM7", 115_200, AllowWrite: false, AllowHardwareControl: true, AllowCapture: false, AllPorts: false),
            discovery,
            transports,
            paths);

        await service.InitializeAsync();

        var transport = Assert.Single(transports.Created);
        Assert.True(transport.IsOpen);
        Assert.Equal(115_200, transport.ActiveConfig.BaudRate);
        Assert.Equal(8, transport.ActiveConfig.DataBits);
        Assert.Equal(SerialParity.None, transport.ActiveConfig.Parity);
        Assert.Equal(SerialStopBits.One, transport.ActiveConfig.StopBits);
        Assert.False(transport.ActiveConfig.InitialDtr);
        Assert.False(transport.ActiveConfig.InitialRts);
        Assert.False(transport.CurrentPins.Dtr);
        Assert.False(transport.CurrentPins.Rts);
    }

    [Fact]
    public async Task Pinned_port_is_hidden_and_other_ports_are_denied()
    {
        var discovery = new FakePortDiscovery(TestPorts.Create("COM7"), TestPorts.Create("COM8"));
        var transports = new LoopbackTransportFactory();
        using var paths = new TestStoragePaths();
        await using var service = CreateService(
            new HeadlessOptions("COM7", 115_200, AllowWrite: false, AllowHardwareControl: true, AllowCapture: false, AllPorts: false),
            discovery,
            transports,
            paths);

        await service.InitializeAsync();

        var discover = await service.DiscoverAsync(_context);
        Assert.True(discover.Success);
        var result = Assert.IsType<McpDiscoverResult>(discover.Value);
        var port = Assert.Single(result.Ports);
        Assert.Equal("COM7", port.PortName);
        Assert.Equal("headless", result.HostRole);

        var tab = Assert.Single(result.Tabs);
        Assert.Equal(HeadlessSerialAgentService.ComputeSyntheticTabId("COM7"), tab.TabId);
        Assert.True(tab.McpAuthorized);
        Assert.Equal("connected", tab.State);
        Assert.False(tab.Pins!.Dtr);
        Assert.False(tab.Pins.Rts);

        var createTab = await service.ExecuteConnectionAsync(
            _context,
            new McpConnectionRequest(
                McpConnectionAction.Open,
                PortName: "COM8",
                CreateTab: true));
        Assert.False(createTab.Success);
        Assert.Equal(McpErrorCodes.TabMcpNotAuthorized, createTab.ErrorCode);

        var otherPort = await service.ExecuteConnectionAsync(
            _context,
            new McpConnectionRequest(
                McpConnectionAction.Open,
                TabId: tab.TabId,
                PortName: "COM8"));
        Assert.False(otherPort.Success);
        Assert.Equal(McpErrorCodes.TabMcpNotAuthorized, otherPort.ErrorCode);

        var portsResource = await service.ReadPortsResourceAsync(_context);
        Assert.True(portsResource.Success);
        Assert.Equal("COM7", Assert.Single(portsResource.Value!).PortName);
    }

    [Fact]
    public async Task Unpinned_headless_policy_allows_all_ports_and_denies_write_by_default()
    {
        var discovery = new FakePortDiscovery(TestPorts.Create("COM7"), TestPorts.Create("COM8"));
        var transports = new LoopbackTransportFactory();
        using var paths = new TestStoragePaths();
        await using var service = CreateService(
            new HeadlessOptions(PortSpec: null, 115_200, AllowWrite: false, AllowHardwareControl: true, AllowCapture: false, AllPorts: true),
            discovery,
            transports,
            paths);

        var discover = await service.DiscoverAsync(_context);
        Assert.True(discover.Success);
        Assert.Equal(2, discover.Value!.Ports.Count);
        Assert.Empty(discover.Value.Tabs);

        var opened = await service.ExecuteConnectionAsync(
            _context,
            new McpConnectionRequest(
                McpConnectionAction.Open,
                PortName: "COM7",
                CreateTab: true));
        Assert.True(opened.Success);

        var write = await service.SendAsync(
            _context,
            new McpSendRequest(opened.Value.TabId, "hello"));
        Assert.False(write.Success);
        Assert.Equal(McpErrorCodes.WriteDisabled, write.ErrorCode);
    }

    private static HeadlessSerialAgentService CreateService(
        HeadlessOptions options,
        FakePortDiscovery discovery,
        LoopbackTransportFactory transports,
        TestStoragePaths paths) =>
        new(options, transports, discovery, paths);
}
