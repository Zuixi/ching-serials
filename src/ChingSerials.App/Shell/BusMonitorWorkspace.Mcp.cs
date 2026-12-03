using ChingSerials.Core;
using ChingSerials.Core.Discovery;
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
            var resolved = enabled
                ? (string.IsNullOrWhiteSpace(deviceFingerprint) ? BuildCurrentPairFingerprint() : deviceFingerprint)
                : null;

            // A bus-monitor grant must bind to the concrete A+B pair; never enable unbound.
            if (enabled && string.IsNullOrWhiteSpace(resolved))
            {
                enabled = false;
            }

            changed = _isMcpAuthorized != enabled
                || !string.Equals(_authorizedDeviceFingerprint, resolved, StringComparison.OrdinalIgnoreCase);
            _isMcpAuthorized = enabled;
            _authorizedDeviceFingerprint = enabled ? resolved : null;
        }

        if (!changed)
        {
            return;
        }

        if (!enabled)
        {
            _mcpOperationCoordinator?.CancelTabOperation(TabId, "revoked");
        }

        McpStateChanged?.Invoke(this, EventArgs.Empty);
        TabMetadataChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnMonitoringStartedForMcp(PortDescriptor portA, PortDescriptor portB)
    {
        var currentFingerprint = BuildPairFingerprint(portA, portB);
        if (!IsMcpAuthorized)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(AuthorizedDeviceFingerprint))
        {
            // Defensive bind-or-revoke for a grant that somehow lost its pair fingerprint.
            SetMcpAuthorized(true, currentFingerprint);
            return;
        }

        if (!string.Equals(AuthorizedDeviceFingerprint, currentFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            // One or both monitored ports changed: revoke the per-tab grant so the user re-authorizes.
            SetMcpAuthorized(false);
        }
    }

    private string? BuildCurrentPairFingerprint()
    {
        var a = SelectedPortA;
        var b = SelectedPortB;
        return a is not null && b is not null ? BuildPairFingerprint(a, b) : null;
    }

    private static string BuildPairFingerprint(PortDescriptor portA, PortDescriptor portB) =>
        $"{portA.Identity.Fingerprint}|{portB.Identity.Fingerprint}";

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
