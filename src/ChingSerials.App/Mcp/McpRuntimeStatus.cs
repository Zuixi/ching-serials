using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Protocol;

namespace ChingSerials.App.Mcp;

/// <summary>Observable MCP host state for the StatusStrip and Settings UI (Spec 12 §7.2).</summary>
public sealed record McpRuntimeStatus(
    bool SettingsLoaded,
    bool IsEnabled,
    bool IsEmergencyPaused,
    string HostRole,
    McpPipeHostRole PipeRole,
    bool HttpRunning,
    int? HttpPort,
    string? LastError,
    McpHttpBindMode? HttpBindMode = null)
{
    public static McpRuntimeStatus Initial { get; } = new(
        SettingsLoaded: false,
        IsEnabled: false,
        IsEmergencyPaused: false,
        HostRole: "disabled",
        PipeRole: McpPipeHostRole.Stopped,
        HttpRunning: false,
        HttpPort: null,
        LastError: null,
        HttpBindMode: null);
}
