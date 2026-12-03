using ChingSerials.Core;
using ChingSerials.Core.Mcp;

namespace ChingSerials.App.Shell;

/// <summary>
/// M11.4 bus-monitor MCP surface. Bus Monitor tabs are strictly passive: MCP may read frames and
/// append <c>[MCP]</c> note markers, but it can never write to either transport.
/// </summary>
public sealed partial class BusMonitorWorkspace
{
    private bool _isMcpAuthorized;
    private string? _authorizedDeviceFingerprint;

    public bool IsMcpAuthorized
    {
        get
        {
            lock (_stateLock)
            {
                return _isMcpAuthorized;
            }
        }
    }

    public string? AuthorizedDeviceFingerprint
    {
        get
        {
            lock (_stateLock)
            {
                return _authorizedDeviceFingerprint;
            }
        }
    }

    public event EventHandler? McpStateChanged;

    public void SetMcpAuthorized(bool enabled, string? deviceFingerprint = null)
    {
        bool changed;
        lock (_stateLock)
        {
            var normalized = enabled ? deviceFingerprint : null;
            changed = _isMcpAuthorized != enabled
                || !string.Equals(_authorizedDeviceFingerprint, normalized, StringComparison.OrdinalIgnoreCase);
            _isMcpAuthorized = enabled;
            _authorizedDeviceFingerprint = normalized;
        }

        if (!changed)
        {
            return;
        }

        McpStateChanged?.Invoke(this, EventArgs.Empty);
        TabMetadataChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task<AgentResult<long>> AppendMcpNoteAsync(string text, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var normalized = (text ?? string.Empty).Trim();
        if (normalized.Length == 0)
        {
            return Task.FromResult(
                AgentResult<long>.Fail(McpErrorCodes.InvalidArgument, "The note text must not be empty."));
        }

        MonitorSession.AppendMarker($"marker:agent_note:{normalized}", FrameOrigin.Mcp);
        return Task.FromResult(AgentResult<long>.Ok(MonitorSession.Frames.LatestSequenceId));
    }
}
