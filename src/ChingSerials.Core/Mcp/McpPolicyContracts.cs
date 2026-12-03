namespace ChingSerials.Core.Mcp;

/// <summary>One gate-evaluated MCP operation (tool call, resource read, or prompt).</summary>
public sealed record McpPolicyRequest(
    string OperationName,
    McpCapability Capability,
    McpTransportKind Transport,
    string ConnectionId,
    int? ClientProcessId = null,
    Guid? TabId = null,
    bool IsCreateTab = false,
    bool IsBlockingWait = false,
    bool IsConnectionOperation = false,
    string? RequestedPortOrFingerprint = null,
    string? ExpectedDeviceFingerprint = null,
    bool AllowOnBusMonitor = false);

/// <summary>
/// Outcome of a policy evaluation. When <see cref="Allowed"/> is true and the call is a blocking wait,
/// disposing this decision releases the acquired wait slot (idempotent).
/// </summary>
public sealed class McpPolicyDecision : IDisposable
{
    private IDisposable? _waitLease;

    internal McpPolicyDecision(bool allowed, string errorCode, string? message, IDisposable? waitLease)
    {
        Allowed = allowed;
        ErrorCode = errorCode;
        Message = message;
        _waitLease = waitLease;
    }

    public bool Allowed { get; }

    public string ErrorCode { get; }

    public string? Message { get; }

    public static McpPolicyDecision Allow(IDisposable? waitLease = null) =>
        new(true, McpErrorCodes.None, null, waitLease);

    public static McpPolicyDecision Deny(string errorCode, string message) =>
        new(false, errorCode, message, null);

    public void Dispose() => Interlocked.Exchange(ref _waitLease, null)?.Dispose();
}
