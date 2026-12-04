using ChingSerials.Core.Forwarding;
using Xunit;

namespace ChingSerials.Core.Tests.Forwarding;

public sealed class ForwardRuleValidatorTests
{
    private static ForwardRule Rule(
        string id = "rule-1",
        string name = "Rule",
        ForwardMode mode = ForwardMode.TcpServer,
        ForwardDirection direction = ForwardDirection.SerialToNetworkOnly,
        string bindHost = ForwardingLimits.DefaultBindHost,
        int listenPort = 0,
        string? remoteHost = null,
        int? remotePort = null,
        int maxClients = ForwardingLimits.DefaultMaxClients,
        bool mirrorLocalTx = false,
        int ttlSeconds = ForwardingLimits.DefaultUdpPeerIdleTtlSeconds) =>
        new(
            Id: id,
            Name: name,
            Mode: mode,
            Direction: direction,
            BindHost: bindHost,
            ListenPort: listenPort,
            RemoteHost: remoteHost,
            RemotePort: remotePort,
            MaxClients: maxClients,
            MirrorLocalTx: mirrorLocalTx,
            UdpPeerIdleTtlSeconds: ttlSeconds);

    [Fact]
    public void DefaultTcpServerRule_IsValid()
    {
        var result = ForwardRuleValidator.Validate(Rule());

        Assert.True(result.IsValid);
        Assert.Null(result.ErrorKey);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7000)]
    [InlineData(ForwardingLimits.MaxPort)]
    public void TcpServer_ListenPortRange_IsAccepted(int listenPort)
    {
        Assert.True(ForwardRuleValidator.Validate(Rule(listenPort: listenPort)).IsValid);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(ForwardingLimits.MaxPort + 1)]
    public void TcpServer_ListenPortOutOfRange_IsRejected(int listenPort)
    {
        var result = ForwardRuleValidator.Validate(Rule(listenPort: listenPort));

        Assert.False(result.IsValid);
        Assert.Equal(ForwardRuleValidator.ErrorInvalidPort, result.ErrorKey);
    }

    [Fact]
    public void RuleLimit_RejectsOnceSessionIsFull()
    {
        Assert.True(ForwardRuleValidator.Validate(Rule(), activeRuleCount: ForwardingLimits.MaxRulesPerSession - 1).IsValid);

        var result = ForwardRuleValidator.Validate(Rule(), activeRuleCount: ForwardingLimits.MaxRulesPerSession);

        Assert.False(result.IsValid);
        Assert.Equal(ForwardRuleValidator.ErrorRuleLimit, result.ErrorKey);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankId_IsRejected(string id)
    {
        var result = ForwardRuleValidator.Validate(Rule(id: id));

        Assert.False(result.IsValid);
        Assert.Equal(ForwardRuleValidator.ErrorInvalidId, result.ErrorKey);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankName_IsRejected(string name)
    {
        var result = ForwardRuleValidator.Validate(Rule(name: name));

        Assert.False(result.IsValid);
        Assert.Equal(ForwardRuleValidator.ErrorInvalidName, result.ErrorKey);
    }

    [Fact]
    public void MirrorLocalTx_WithBidirectional_IsRejected()
    {
        var result = ForwardRuleValidator.Validate(
            Rule(direction: ForwardDirection.Bidirectional, mirrorLocalTx: true));

        Assert.False(result.IsValid);
        Assert.Equal(ForwardRuleValidator.ErrorMirrorTxBidirectional, result.ErrorKey);
    }

    [Fact]
    public void MirrorLocalTx_WithSerialToNetworkOnly_IsAccepted()
    {
        Assert.True(ForwardRuleValidator.Validate(Rule(mirrorLocalTx: true)).IsValid);
    }

    [Fact]
    public void Bidirectional_WithoutMirrorLocalTx_IsAccepted()
    {
        Assert.True(ForwardRuleValidator.Validate(
            Rule(direction: ForwardDirection.Bidirectional)).IsValid);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("")]
    [InlineData("192.168.1.300")]
    [InlineData("not an ip")]
    public void TcpServer_InvalidBindHost_IsRejected(string bindHost)
    {
        var result = ForwardRuleValidator.Validate(Rule(bindHost: bindHost));

        Assert.False(result.IsValid);
        Assert.Equal(ForwardRuleValidator.ErrorInvalidHost, result.ErrorKey);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(33)]
    [InlineData(-1)]
    public void TcpServer_InvalidMaxClients_IsRejected(int maxClients)
    {
        var result = ForwardRuleValidator.Validate(Rule(maxClients: maxClients));

        Assert.False(result.IsValid);
        Assert.Equal(ForwardRuleValidator.ErrorInvalidMaxClients, result.ErrorKey);
    }

    [Theory]
    [InlineData("host.example.com", 7000)]
    [InlineData("192.168.1.5", 1)]
    [InlineData("::1", ForwardingLimits.MaxPort)]
    [InlineData("sensor-01", 502)]
    public void TcpClient_ValidTarget_IsAccepted(string remoteHost, int remotePort)
    {
        var result = ForwardRuleValidator.Validate(
            Rule(mode: ForwardMode.TcpClient, remoteHost: remoteHost, remotePort: remotePort));

        Assert.True(result.IsValid);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad host")]
    [InlineData("fe80::1%$(id)")]
    [InlineData("fe80::1%1;id")]
    [InlineData("[::1]")]
    [InlineData("-badhost")]
    public void TcpClient_MissingOrInvalidRemoteHost_IsRejected(string? remoteHost)
    {
        var result = ForwardRuleValidator.Validate(
            Rule(mode: ForwardMode.TcpClient, remoteHost: remoteHost, remotePort: 7000));

        Assert.False(result.IsValid);
        Assert.Equal(ForwardRuleValidator.ErrorInvalidHost, result.ErrorKey);
    }

    [Theory]
    [InlineData("fe80::1%12")]
    [InlineData("fe80::1%eth0")]
    public void TcpClient_SafeScopedIpv6RemoteHost_IsAccepted(string remoteHost)
    {
        var result = ForwardRuleValidator.Validate(
            Rule(mode: ForwardMode.TcpClient, remoteHost: remoteHost, remotePort: 7000));

        Assert.True(result.IsValid);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(ForwardingLimits.MaxPort + 1)]
    public void TcpClient_InvalidRemotePort_IsRejected(int? remotePort)
    {
        var result = ForwardRuleValidator.Validate(
            Rule(mode: ForwardMode.TcpClient, remoteHost: "collector.example.com", remotePort: remotePort));

        Assert.False(result.IsValid);
        Assert.Equal(ForwardRuleValidator.ErrorInvalidPort, result.ErrorKey);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7000)]
    [InlineData(ForwardingLimits.MaxPort)]
    public void Udp_PassiveOnly_IsAccepted(int listenPort)
    {
        var result = ForwardRuleValidator.Validate(
            Rule(mode: ForwardMode.Udp, listenPort: listenPort));

        Assert.True(result.IsValid);
    }

    [Fact]
    public void Udp_UnicastOnly_IsAccepted()
    {
        var result = ForwardRuleValidator.Validate(
            Rule(mode: ForwardMode.Udp, listenPort: 0, remoteHost: "192.168.1.20", remotePort: 7000));

        Assert.True(result.IsValid);
    }

    [Fact]
    public void Udp_Hybrid_IsAccepted()
    {
        var result = ForwardRuleValidator.Validate(
            Rule(mode: ForwardMode.Udp, listenPort: 7001, remoteHost: "collector.local", remotePort: 7000));

        Assert.True(result.IsValid);
    }

    [Fact]
    public void Udp_NegativeListenPortWithoutRemoteTarget_RequiresTarget()
    {
        var result = ForwardRuleValidator.Validate(
            Rule(mode: ForwardMode.Udp, listenPort: -1));

        Assert.False(result.IsValid);
        Assert.Equal(ForwardRuleValidator.ErrorUdpTargetRequired, result.ErrorKey);
    }

    [Fact]
    public void Udp_HostWithoutPort_RequiresTarget()
    {
        var result = ForwardRuleValidator.Validate(
            Rule(mode: ForwardMode.Udp, listenPort: 7000, remoteHost: "192.168.1.20"));

        Assert.False(result.IsValid);
        Assert.Equal(ForwardRuleValidator.ErrorUdpTargetRequired, result.ErrorKey);
    }

    [Fact]
    public void Udp_PortWithoutHost_IsRejected()
    {
        var result = ForwardRuleValidator.Validate(
            Rule(mode: ForwardMode.Udp, listenPort: 7000, remotePort: 7000));

        Assert.False(result.IsValid);
        Assert.Equal(ForwardRuleValidator.ErrorInvalidHost, result.ErrorKey);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(ForwardingLimits.MaxPort + 1)]
    public void Udp_InvalidRemotePort_IsRejected(int remotePort)
    {
        var result = ForwardRuleValidator.Validate(
            Rule(mode: ForwardMode.Udp, remoteHost: "192.168.1.20", remotePort: remotePort));

        Assert.False(result.IsValid);
        Assert.Equal(ForwardRuleValidator.ErrorInvalidPort, result.ErrorKey);
    }

    [Theory]
    [InlineData("bad host")]
    [InlineData("host;rm -rf /")]
    public void Udp_InvalidRemoteHost_IsRejected(string remoteHost)
    {
        var result = ForwardRuleValidator.Validate(
            Rule(mode: ForwardMode.Udp, remoteHost: remoteHost, remotePort: 7000));

        Assert.False(result.IsValid);
        Assert.Equal(ForwardRuleValidator.ErrorInvalidHost, result.ErrorKey);
    }

    [Fact]
    public void Udp_NegativeListenPortWithCompleteRemoteTarget_IsInvalidPort()
    {
        var result = ForwardRuleValidator.Validate(
            Rule(mode: ForwardMode.Udp, listenPort: -1, remoteHost: "192.168.1.20", remotePort: 7000));

        Assert.False(result.IsValid);
        Assert.Equal(ForwardRuleValidator.ErrorInvalidPort, result.ErrorKey);
    }

    [Fact]
    public void Udp_ListenPortAboveMax_IsInvalidPort()
    {
        var result = ForwardRuleValidator.Validate(
            Rule(mode: ForwardMode.Udp, listenPort: ForwardingLimits.MaxPort + 1));

        Assert.False(result.IsValid);
        Assert.Equal(ForwardRuleValidator.ErrorInvalidPort, result.ErrorKey);
    }

    [Fact]
    public void Udp_InvalidBindHost_IsRejected()
    {
        var result = ForwardRuleValidator.Validate(
            Rule(mode: ForwardMode.Udp, bindHost: "definitely-not-an-ip"));

        Assert.False(result.IsValid);
        Assert.Equal(ForwardRuleValidator.ErrorInvalidHost, result.ErrorKey);
    }

    [Theory]
    [InlineData(ForwardingLimits.MinUdpPeerIdleTtlSeconds - 1)]
    [InlineData(ForwardingLimits.MaxUdpPeerIdleTtlSeconds + 1)]
    public void Udp_InvalidTtl_IsRejected(int ttlSeconds)
    {
        var result = ForwardRuleValidator.Validate(
            Rule(mode: ForwardMode.Udp, ttlSeconds: ttlSeconds));

        Assert.False(result.IsValid);
        Assert.Equal(ForwardRuleValidator.ErrorInvalidTtl, result.ErrorKey);
    }

    [Theory]
    [InlineData(ForwardingLimits.MinUdpPeerIdleTtlSeconds)]
    [InlineData(ForwardingLimits.MaxUdpPeerIdleTtlSeconds)]
    public void Udp_TtlBoundaries_AreAccepted(int ttlSeconds)
    {
        Assert.True(ForwardRuleValidator.Validate(
            Rule(mode: ForwardMode.Udp, ttlSeconds: ttlSeconds)).IsValid);
    }

    [Theory]
    [InlineData(ForwardMode.TcpServer, "127.0.0.1", false)]
    [InlineData(ForwardMode.TcpServer, " 127.0.0.1 ", false)]
    [InlineData(ForwardMode.TcpServer, "127.0.0.2", false)]
    [InlineData(ForwardMode.TcpServer, "::1", false)]
    [InlineData(ForwardMode.TcpServer, " ::1 ", false)]
    [InlineData(ForwardMode.TcpServer, "0.0.0.0", true)]
    [InlineData(ForwardMode.TcpServer, "::", true)]
    [InlineData(ForwardMode.TcpServer, "192.168.1.20", true)]
    [InlineData(ForwardMode.TcpServer, "not-an-ip", true)]
    [InlineData(ForwardMode.Udp, "127.0.0.1", false)]
    [InlineData(ForwardMode.Udp, "10.0.0.5", true)]
    [InlineData(ForwardMode.Udp, "0.0.0.0", true)]
    [InlineData(ForwardMode.TcpClient, "0.0.0.0", false)]
    [InlineData(ForwardMode.TcpClient, "192.168.1.20", false)]
    public void IsLanExposed_ClassifiesBindHosts(ForwardMode mode, string bindHost, bool expected)
    {
        var rule = Rule(mode: mode, bindHost: bindHost);

        Assert.Equal(expected, ForwardRuleValidator.IsLanExposed(rule));
    }

    [Fact]
    public void Validate_NullRule_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => ForwardRuleValidator.Validate(null!));
    }

    [Fact]
    public void Fail_ProducesInvalidResultWithKey()
    {
        var result = ForwardValidationResult.Fail("Forward_Error_Test", "detail");

        Assert.False(result.IsValid);
        Assert.Equal("Forward_Error_Test", result.ErrorKey);
        Assert.Equal("detail", result.ErrorDetail);
    }
}
