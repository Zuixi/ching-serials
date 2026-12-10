using System.Text;
using System.Text.Json;
using ChingSerials.App.Blocks.ReceiveViewport;
using ChingSerials.App.Blocks.Settings;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using Xunit;

namespace ChingSerials.App.Tests;

/// <summary>
/// M11.5 provenance surface: only agent-originated TX frames and markers carry the <c>[MCP]</c>
/// badge, and agent notes render as <c>note: &lt;text&gt;</c>.
/// </summary>
public sealed class FrameViewProjectorMcpTests
{
    [Fact]
    public void McpTxFrame_ShowsBadge()
    {
        var item = Project(FrameDirection.Tx, FrameOrigin.Mcp, "ping");

        Assert.NotNull(item);
        Assert.True(item.ShowMcpBadge);
    }

    [Fact]
    public void UserTxFrame_DoesNotShowBadge()
    {
        var item = Project(FrameDirection.Tx, FrameOrigin.User, "ping");

        Assert.NotNull(item);
        Assert.False(item.ShowMcpBadge);
    }

    [Fact]
    public void AutomationTxFrame_DoesNotShowBadge()
    {
        var item = Project(FrameDirection.Tx, FrameOrigin.Automation, "ping");

        Assert.NotNull(item);
        Assert.False(item.ShowMcpBadge);
    }

    [Fact]
    public void McpRxFrame_DoesNotShowBadge()
    {
        var item = Project(FrameDirection.Rx, FrameOrigin.Mcp, "pong");

        Assert.NotNull(item);
        Assert.False(item.ShowMcpBadge);
    }

    [Fact]
    public void McpAgentNoteMarker_ShowsBadgeAndRendersNotePrefix()
    {
        var item = Project(
            FrameDirection.Marker,
            FrameOrigin.Mcp,
            $"{RenderedFrameItem.AgentNoteMarkerPrefix}flash started");

        Assert.NotNull(item);
        Assert.True(item.ShowMcpBadge);
        Assert.Equal("note: flash started", item.PlainText);
    }

    [Fact]
    public void NonMcpMarker_DoesNotShowBadge()
    {
        var item = Project(FrameDirection.Marker, FrameOrigin.User, "manual note");

        Assert.NotNull(item);
        Assert.False(item.ShowMcpBadge);
    }

    private static RenderedFrameItem? Project(
        FrameDirection direction,
        FrameOrigin origin,
        string text)
    {
        var frame = new DataFrame(
            SequenceId: 1,
            Timestamp: DateTimeOffset.UnixEpoch,
            Direction: direction,
            Payload: Encoding.UTF8.GetBytes(text),
            Origin: origin);

        return FrameViewProjector.Project(
            in frame,
            new DisplayOptions(),
            CompiledSearchFilter.Empty,
            out _,
            out _,
            out _);
    }
}

/// <summary>
/// M11.5 settings surface: client snippets must match each client's actual config shape.
/// </summary>
public sealed class McpConfigTemplateBuilderTests
{
    private const string ExePath = @"C:\Program Files\Ching Serials\ChingSerials.Mcp.exe";

    [Fact]
    public void ClaudeCodeCommand_RegistersServerWithQuotedExe()
    {
        Assert.Equal(
            "claude mcp add ching-serials -- \"C:\\Program Files\\Ching Serials\\ChingSerials.Mcp.exe\"",
            McpConfigTemplateBuilder.BuildClaudeCodeCommand(ExePath));
    }

    [Fact]
    public void CursorConfig_UsesTopLevelMcpServers()
    {
        using var doc = JsonDocument.Parse(McpConfigTemplateBuilder.BuildCursorConfig(ExePath));
        var server = doc.RootElement.GetProperty("mcpServers").GetProperty("ching-serials");

        Assert.Equal(ExePath, server.GetProperty("command").GetString());
    }

    [Fact]
    public void VsCodeConfig_UsesTopLevelServersAndStdioType()
    {
        using var doc = JsonDocument.Parse(McpConfigTemplateBuilder.BuildVsCodeConfig(ExePath));
        Assert.False(doc.RootElement.TryGetProperty("mcpServers", out _));

        var server = doc.RootElement.GetProperty("servers").GetProperty("ching-serials");
        Assert.Equal("stdio", server.GetProperty("type").GetString());
        Assert.Equal(ExePath, server.GetProperty("command").GetString());
    }

    [Fact]
    public void Wsl2Config_RewritesDrivePath()
    {
        using var doc = JsonDocument.Parse(McpConfigTemplateBuilder.BuildWsl2Config(ExePath));
        var command = doc.RootElement
            .GetProperty("mcpServers")
            .GetProperty("ching-serials")
            .GetProperty("command")
            .GetString();

        Assert.Equal(
            "/mnt/c/Program Files/Ching Serials/ChingSerials.Mcp.exe",
            command);
    }

    [Fact]
    public void HttpConfig_CarriesLoopbackUrlAndBearerHeader()
    {
        using var doc = JsonDocument.Parse(McpConfigTemplateBuilder.BuildHttpConfig(11228, "secret"));
        var server = doc.RootElement.GetProperty("mcpServers").GetProperty("ching-serials");

        Assert.Equal("http", server.GetProperty("type").GetString());
        Assert.Equal("http://127.0.0.1:11228/mcp", server.GetProperty("url").GetString());
        Assert.Equal(
            "Bearer secret",
            server.GetProperty("headers").GetProperty("Authorization").GetString());
    }

    [Fact]
    public void MaskToken_KeepsOnlyTailOrUsesPlaceholder()
    {
        Assert.Equal("••••••••oken", McpConfigTemplateBuilder.MaskToken("supersecrettoken"));
        Assert.Equal("<bearer-token>", McpConfigTemplateBuilder.MaskToken(null));
        Assert.Equal("<bearer-token>", McpConfigTemplateBuilder.MaskToken(string.Empty));
    }

    [Fact]
    public void HttpConfig_WithMaskedToken_DoesNotLeakPlaintext()
    {
        const string token = "supersecrettoken";
        using var doc = JsonDocument.Parse(
            McpConfigTemplateBuilder.BuildHttpConfig(11228, McpConfigTemplateBuilder.MaskToken(token)));
        var authorization = doc.RootElement
            .GetProperty("mcpServers")
            .GetProperty("ching-serials")
            .GetProperty("headers")
            .GetProperty("Authorization")
            .GetString();

        Assert.Equal("Bearer ••••••••oken", authorization);
        Assert.DoesNotContain(token, authorization);
    }

    [Fact]
    public void HttpConfig_WithRevealedToken_CarriesPlaintext()
    {
        using var doc = JsonDocument.Parse(
            McpConfigTemplateBuilder.BuildHttpConfig(11228, "supersecrettoken"));
        var authorization = doc.RootElement
            .GetProperty("mcpServers")
            .GetProperty("ching-serials")
            .GetProperty("headers")
            .GetProperty("Authorization")
            .GetString();

        Assert.Equal("Bearer supersecrettoken", authorization);
    }

    [Fact]
    public void HttpConfig_WithCustomHost_UsesRequestedHostAndNormalizesEdgeCases()
    {
        using var lanDoc = JsonDocument.Parse(
            McpConfigTemplateBuilder.BuildHttpConfig(11228, "secret", "192.168.1.50"));
        var lanUrl = lanDoc.RootElement
            .GetProperty("mcpServers")
            .GetProperty("ching-serials")
            .GetProperty("url")
            .GetString();
        Assert.Equal("http://192.168.1.50:11228/mcp", lanUrl);

        Assert.Equal("http://[fe80::1]:11228/mcp", McpConfigTemplateBuilder.BuildHttpUrl(11228, "fe80::1"));
        Assert.Equal("http://[fe80::1]:11228/mcp", McpConfigTemplateBuilder.BuildHttpUrl(11228, "[fe80::1]"));
        Assert.Equal("http://[fe80::1%25eth0]:11228/mcp", McpConfigTemplateBuilder.BuildHttpUrl(11228, "fe80::1%eth0"));
        Assert.Equal("http://[fe80::1%25eth0]:11228/mcp", McpConfigTemplateBuilder.BuildHttpUrl(11228, "fe80::1%25eth0"));
        Assert.Equal("http://<lan-ip>:11228/mcp", McpConfigTemplateBuilder.BuildHttpUrl(11228, McpConfigTemplateBuilder.LanHostPlaceholder));
        Assert.Equal("http://127.0.0.1:11228/mcp", McpConfigTemplateBuilder.BuildHttpUrl(11228, null));
        Assert.Equal("http://127.0.0.1:11228/mcp", McpConfigTemplateBuilder.BuildHttpUrl(11228, "  "));
        Assert.Equal("http://127.0.0.1:11228/mcp", McpConfigTemplateBuilder.BuildHttpUrl(11228, "invalid host/path"));
    }

    [Fact]
    public void SelectPreferredLanAddress_RanksPhysicalOverVirtualSupportsTailscaleAndPublicFallback()
    {
        // Virtual Hyper-V/WSL adapter with gateway comes first, but physical adapter must win.
        var physicalWins = McpConfigTemplateBuilder.SelectPreferredLanAddress(new[]
        {
            new LanInterfaceCandidate(System.Net.IPAddress.Parse("172.24.0.1"), HasIpv4Gateway: true, IsVirtualAdapter: true),
            new LanInterfaceCandidate(System.Net.IPAddress.Loopback, HasIpv4Gateway: true, IsVirtualAdapter: false),
            new LanInterfaceCandidate(System.Net.IPAddress.Parse("169.254.10.20"), HasIpv4Gateway: true, IsVirtualAdapter: false),
            new LanInterfaceCandidate(System.Net.IPAddress.Parse("8.8.8.8"), HasIpv4Gateway: true, IsVirtualAdapter: false),
            new LanInterfaceCandidate(System.Net.IPAddress.Parse("192.168.1.42"), HasIpv4Gateway: true, IsVirtualAdapter: false),
        });
        Assert.Equal("192.168.1.42", physicalWins);

        // Tailscale CGNAT (100.64.0.0/10) beats public IPv4 on the same tier and beats virtual adapters.
        var tailscaleWins = McpConfigTemplateBuilder.SelectPreferredLanAddress(new[]
        {
            new LanInterfaceCandidate(System.Net.IPAddress.Parse("172.24.0.1"), HasIpv4Gateway: true, IsVirtualAdapter: true),
            new LanInterfaceCandidate(System.Net.IPAddress.Parse("203.0.113.5"), HasIpv4Gateway: false, IsVirtualAdapter: false),
            new LanInterfaceCandidate(System.Net.IPAddress.Parse("100.100.12.34"), HasIpv4Gateway: false, IsVirtualAdapter: false),
        });
        Assert.Equal("100.100.12.34", tailscaleWins);

        // Public IPv4 fallback works when no RFC1918/CGNAT address is present.
        var publicFallback = McpConfigTemplateBuilder.SelectPreferredLanAddress(new[]
        {
            new LanInterfaceCandidate(System.Net.IPAddress.Parse("203.0.113.5"), HasIpv4Gateway: true, IsVirtualAdapter: false),
        });
        Assert.Equal("203.0.113.5", publicFallback);

        var onlyFiltered = McpConfigTemplateBuilder.SelectPreferredLanAddress(new[]
        {
            new LanInterfaceCandidate(System.Net.IPAddress.Loopback, HasIpv4Gateway: true, IsVirtualAdapter: false),
            new LanInterfaceCandidate(System.Net.IPAddress.Parse("169.254.1.2"), HasIpv4Gateway: true, IsVirtualAdapter: false),
            new LanInterfaceCandidate(System.Net.IPAddress.IPv6Loopback, HasIpv4Gateway: true, IsVirtualAdapter: false),
        });
        Assert.Null(onlyFiltered);

        Assert.True(McpConfigTemplateBuilder.IsVirtualAdapterName("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter"));
        Assert.True(McpConfigTemplateBuilder.IsVirtualAdapterName("DockerNAT", "Virtual Switch"));
        Assert.False(McpConfigTemplateBuilder.IsVirtualAdapterName("Wi-Fi", "Intel(R) Wi-Fi 6E AX211"));
        Assert.False(McpConfigTemplateBuilder.IsVirtualAdapterName("Tailscale", "Tailscale Tunnel"));
    }

    [Fact]
    public void SshTunnelCommand_ForwardsLoopbackPortBidirectionally()
    {
        Assert.Equal(
            "ssh -N -R 127.0.0.1:11228:127.0.0.1:11228 <user>@<server>",
            McpConfigTemplateBuilder.BuildSshReverseTunnelCommand(11228));
    }

    [Theory]
    [InlineData(@"C:\apps\cs.exe", "/mnt/c/apps/cs.exe")]
    [InlineData(@"D:\", "/mnt/d")]
    [InlineData("/usr/local/bin/cs", "/usr/local/bin/cs")]
    public void ToWslPath_MapsWindowsDrives(string input, string expected)
    {
        Assert.Equal(expected, McpConfigTemplateBuilder.ToWslPath(input));
    }
}
