using ChingSerials.Core.Forwarding;
using Xunit;

namespace ChingSerials.Core.Tests.Forwarding;

public sealed class LinuxInteropCommandBuilderTests
{
    private static ForwardRule Rule(
        string bindHost = "127.0.0.1",
        int listenPort = 0,
        string? remoteHost = null,
        int? remotePort = null,
        ForwardMode mode = ForwardMode.TcpServer) =>
        new(
            Id: "rule-1",
            Name: "Rule",
            Mode: mode,
            BindHost: bindHost,
            ListenPort: listenPort,
            RemoteHost: remoteHost,
            RemotePort: remotePort);

    private const string PyserialPrefix = "python3 -c \"import serial; s = serial.serial_for_url('socket://";

    [Fact]
    public void LoopbackTcpServer_BuildsExactCommands()
    {
        var rule = Rule();

        Assert.Equal(
            "socat pty,link=/tmp/vcom0,raw,echo=0 tcp:127.0.0.1:7000",
            LinuxInteropCommandBuilder.BuildSocat(rule, 7000));
        Assert.Equal(
            "ssh -R 7000:127.0.0.1:7000 user@linux-host",
            LinuxInteropCommandBuilder.BuildSshReverse(rule, 7000));
        Assert.Equal(
            PyserialPrefix + "127.0.0.1:7000'); print(s.read(64))\"",
            LinuxInteropCommandBuilder.BuildPySerial(rule, 7000));
    }

    [Fact]
    public void Build_ReturnsAllThreeCommands()
    {
        var commands = LinuxInteropCommandBuilder.Build(Rule(), 7000);

        Assert.Equal(
            "socat pty,link=/tmp/vcom0,raw,echo=0 tcp:127.0.0.1:7000",
            commands.Socat);
        Assert.Equal("ssh -R 7000:127.0.0.1:7000 user@linux-host", commands.SshReverse);
        Assert.Equal(
            PyserialPrefix + "127.0.0.1:7000'); print(s.read(64))\"",
            commands.PySerial);
    }

    [Fact]
    public void SpecificIpv4_UsesAddressVerbatim()
    {
        var rule = Rule(bindHost: "192.168.1.20");

        Assert.Equal(
            "socat pty,link=/tmp/vcom0,raw,echo=0 tcp:192.168.1.20:7000",
            LinuxInteropCommandBuilder.BuildSocat(rule, 7000));
        Assert.Equal(
            "ssh -R 7000:192.168.1.20:7000 user@linux-host",
            LinuxInteropCommandBuilder.BuildSshReverse(rule, 7000));
        Assert.Equal(
            PyserialPrefix + "192.168.1.20:7000'); print(s.read(64))\"",
            LinuxInteropCommandBuilder.BuildPySerial(rule, 7000));
    }

    [Fact]
    public void Ipv6Loopback_IsBracketedAndUsesTcp6()
    {
        var rule = Rule(bindHost: "::1");

        Assert.Equal(
            "socat pty,link=/tmp/vcom0,raw,echo=0 tcp6:[::1]:7000",
            LinuxInteropCommandBuilder.BuildSocat(rule, 7000));
        Assert.Equal(
            "ssh -R 7000:[::1]:7000 user@linux-host",
            LinuxInteropCommandBuilder.BuildSshReverse(rule, 7000));
        Assert.Equal(
            PyserialPrefix + "[::1]:7000'); print(s.read(64))\"",
            LinuxInteropCommandBuilder.BuildPySerial(rule, 7000));
    }

    [Fact]
    public void SpecificIpv6_IsBracketedAndUsesTcp6()
    {
        var rule = Rule(bindHost: "2001:db8::5");

        Assert.Equal(
            "socat pty,link=/tmp/vcom0,raw,echo=0 tcp6:[2001:db8::5]:7000",
            LinuxInteropCommandBuilder.BuildSocat(rule, 7000));
        Assert.Equal(
            "ssh -R 7000:[2001:db8::5]:7000 user@linux-host",
            LinuxInteropCommandBuilder.BuildSshReverse(rule, 7000));
        Assert.Equal(
            PyserialPrefix + "[2001:db8::5]:7000'); print(s.read(64))\"",
            LinuxInteropCommandBuilder.BuildPySerial(rule, 7000));
    }

    [Fact]
    public void WildcardIpv4_UsesAdvertisedHostWhenSupplied()
    {
        var rule = Rule(bindHost: "0.0.0.0");

        Assert.Equal(
            "socat pty,link=/tmp/vcom0,raw,echo=0 tcp:192.168.1.20:7000",
            LinuxInteropCommandBuilder.BuildSocat(rule, 7000, "192.168.1.20"));
        Assert.Equal(
            PyserialPrefix + "192.168.1.20:7000'); print(s.read(64))\"",
            LinuxInteropCommandBuilder.BuildPySerial(rule, 7000, "192.168.1.20"));
    }

    [Fact]
    public void WildcardIpv4_WithoutAdvertisedHost_FallsBackToLoopback()
    {
        var rule = Rule(bindHost: "0.0.0.0");

        Assert.Equal(
            "socat pty,link=/tmp/vcom0,raw,echo=0 tcp:127.0.0.1:7000",
            LinuxInteropCommandBuilder.BuildSocat(rule, 7000));
        Assert.Equal(
            "ssh -R 7000:127.0.0.1:7000 user@linux-host",
            LinuxInteropCommandBuilder.BuildSshReverse(rule, 7000));
    }

    [Fact]
    public void WildcardIpv6_UsesAdvertisedIpv6HostWhenSupplied()
    {
        var rule = Rule(bindHost: "::");

        Assert.Equal(
            "socat pty,link=/tmp/vcom0,raw,echo=0 tcp6:[2001:db8::9]:7000",
            LinuxInteropCommandBuilder.BuildSocat(rule, 7000, "2001:db8::9"));
        Assert.Equal(
            PyserialPrefix + "[2001:db8::9]:7000'); print(s.read(64))\"",
            LinuxInteropCommandBuilder.BuildPySerial(rule, 7000, "2001:db8::9"));
    }

    [Fact]
    public void WildcardIpv6_WithoutAdvertisedHost_FallsBackToIpv6Loopback()
    {
        var rule = Rule(bindHost: "::");

        Assert.Equal(
            "socat pty,link=/tmp/vcom0,raw,echo=0 tcp6:[::1]:7000",
            LinuxInteropCommandBuilder.BuildSocat(rule, 7000));
        Assert.Equal(
            "ssh -R 7000:[::1]:7000 user@linux-host",
            LinuxInteropCommandBuilder.BuildSshReverse(rule, 7000));
    }

    [Fact]
    public void HostnameAdvertisedHost_IsUsedVerbatim()
    {
        var rule = Rule(bindHost: "0.0.0.0");

        Assert.Equal(
            "socat pty,link=/tmp/vcom0,raw,echo=0 tcp:serial-gw.example.com:7000",
            LinuxInteropCommandBuilder.BuildSocat(rule, 7000, "serial-gw.example.com"));
    }

    [Fact]
    public void SshTarget_DefaultsWhenNullOrWhitespace()
    {
        var rule = Rule();

        Assert.Equal(
            "ssh -R 7000:127.0.0.1:7000 user@linux-host",
            LinuxInteropCommandBuilder.BuildSshReverse(rule, 7000));
        Assert.Equal(
            "ssh -R 7000:127.0.0.1:7000 user@linux-host",
            LinuxInteropCommandBuilder.BuildSshReverse(rule, 7000, null));
        Assert.Equal(
            "ssh -R 7000:127.0.0.1:7000 user@linux-host",
            LinuxInteropCommandBuilder.BuildSshReverse(rule, 7000, "   "));
    }

    [Fact]
    public void SshTarget_CustomValueIsUsed()
    {
        var rule = Rule();

        Assert.Equal(
            "ssh -R 7000:127.0.0.1:7000 alice@linux.example",
            LinuxInteropCommandBuilder.BuildSshReverse(rule, 7000, "alice@linux.example"));
    }

    [Fact]
    public void Build_PassesSshTargetAndAdvertisedHost()
    {
        var commands = LinuxInteropCommandBuilder.Build(
            Rule(bindHost: "0.0.0.0"),
            7000,
            sshTarget: "ops@build-host",
            advertisedHost: "192.168.1.20");

        Assert.Equal(
            "socat pty,link=/tmp/vcom0,raw,echo=0 tcp:192.168.1.20:7000",
            commands.Socat);
        Assert.Equal("ssh -R 7000:127.0.0.1:7000 ops@build-host", commands.SshReverse);
        Assert.Equal(
            PyserialPrefix + "192.168.1.20:7000'); print(s.read(64))\"",
            commands.PySerial);
    }

    [Theory]
    [InlineData("bad target")]
    [InlineData("user@host;rm -rf /")]
    [InlineData("user@host|cat")]
    [InlineData("user@host`whoami`")]
    [InlineData("user@host$(whoami)")]
    [InlineData("-oProxyCommand=evil")]
    [InlineData("user@@host")]
    [InlineData("user@")]
    public void InvalidSshTarget_ThrowsArgumentException(string sshTarget)
    {
        Assert.Throws<ArgumentException>(
            () => LinuxInteropCommandBuilder.BuildSshReverse(Rule(), 7000, sshTarget));
    }

    [Theory]
    [InlineData("192.168.1.20;reboot")]
    [InlineData("host with space")]
    [InlineData("'quoted'")]
    [InlineData("fe80::1%$(id)")]
    [InlineData("fe80::1%1;id")]
    [InlineData("fe80::1%1|cat")]
    [InlineData("[::1]")]
    public void InvalidAdvertisedHost_ThrowsArgumentException(string advertisedHost)
    {
        var rule = Rule(bindHost: "0.0.0.0");

        Assert.Throws<ArgumentException>(
            () => LinuxInteropCommandBuilder.BuildSocat(rule, 7000, advertisedHost));
        Assert.Throws<ArgumentException>(
            () => LinuxInteropCommandBuilder.BuildPySerial(rule, 7000, advertisedHost));
        Assert.Throws<ArgumentException>(
            () => LinuxInteropCommandBuilder.Build(rule, 7000, advertisedHost: advertisedHost));
    }

    [Theory]
    [InlineData("fe80::1%12")]
    [InlineData("fe80::1%eth0")]
    public void SafeScopedIpv6_IsFormattedWithoutShellPayload(string scopedIpv6)
    {
        var rule = Rule(mode: ForwardMode.TcpClient, remoteHost: scopedIpv6, remotePort: 7000);

        Assert.Equal(
            $"socat pty,link=/tmp/vcom0,raw,echo=0 tcp6:[{scopedIpv6}]:7000",
            LinuxInteropCommandBuilder.BuildSocat(rule, boundPort: 0));
    }

    [Fact]
    public void EphemeralBoundPort_IsInterpolated()
    {
        var rule = Rule(listenPort: 0);

        Assert.Equal(
            "socat pty,link=/tmp/vcom0,raw,echo=0 tcp:127.0.0.1:43210",
            LinuxInteropCommandBuilder.BuildSocat(rule, 43210));
        Assert.Equal(
            "ssh -R 43210:127.0.0.1:43210 user@linux-host",
            LinuxInteropCommandBuilder.BuildSshReverse(rule, 43210));
        Assert.Equal(
            PyserialPrefix + "127.0.0.1:43210'); print(s.read(64))\"",
            LinuxInteropCommandBuilder.BuildPySerial(rule, 43210));
    }

    [Fact]
    public void MissingBoundPort_FallsBackToConfiguredListenPort()
    {
        var rule = Rule(listenPort: 7000);

        Assert.Equal(
            "socat pty,link=/tmp/vcom0,raw,echo=0 tcp:127.0.0.1:7000",
            LinuxInteropCommandBuilder.BuildSocat(rule, boundPort: 0));
    }

    [Fact]
    public void UnknownBoundPort_Throws()
    {
        var rule = Rule(listenPort: 0);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => LinuxInteropCommandBuilder.BuildSocat(rule, boundPort: 0));
    }

    [Fact]
    public void TcpClientRule_UsesRemoteTarget()
    {
        var rule = Rule(
            mode: ForwardMode.TcpClient,
            remoteHost: "collector.example.com",
            remotePort: 9000);

        Assert.Equal(
            "socat pty,link=/tmp/vcom0,raw,echo=0 tcp:collector.example.com:9000",
            LinuxInteropCommandBuilder.BuildSocat(rule, boundPort: 0));
        Assert.Equal(
            PyserialPrefix + "collector.example.com:9000'); print(s.read(64))\"",
            LinuxInteropCommandBuilder.BuildPySerial(rule, boundPort: 0));
        Assert.Throws<NotSupportedException>(
            () => LinuxInteropCommandBuilder.Build(rule, boundPort: 0));
        Assert.Throws<NotSupportedException>(
            () => LinuxInteropCommandBuilder.BuildSshReverse(rule, boundPort: 0));
    }

    [Fact]
    public void UdpRule_ThrowsNotSupportedException()
    {
        var udpRule = Rule(mode: ForwardMode.Udp, listenPort: 7000);

        Assert.Throws<NotSupportedException>(() => LinuxInteropCommandBuilder.Build(udpRule, 7000));
        Assert.Throws<NotSupportedException>(() => LinuxInteropCommandBuilder.BuildSocat(udpRule, 7000));
        Assert.Throws<NotSupportedException>(() => LinuxInteropCommandBuilder.BuildSshReverse(udpRule, 7000));
        Assert.Throws<NotSupportedException>(() => LinuxInteropCommandBuilder.BuildPySerial(udpRule, 7000));
    }

    [Fact]
    public void InvalidBindHost_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(
            () => LinuxInteropCommandBuilder.BuildSocat(Rule(bindHost: "not-an-ip"), 7000));
    }
}
