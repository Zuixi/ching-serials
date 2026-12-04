namespace ChingSerials.Core.Mcp;

/// <summary>Authorization surface of a workbench tab exposed to MCP.</summary>
public enum McpTabKind : byte
{
    SerialSession = 0,
    BusMonitor = 1,
}

/// <summary>Transport that carried an MCP call.</summary>
public enum McpTransportKind : byte
{
    NamedPipe = 0,
    StreamableHttp = 1,
    HeadlessStdio = 2,
}

/// <summary>Capability tier required by an MCP operation.</summary>
public enum McpCapability : byte
{
    Read = 0,
    Write = 1,
    HardwareControl = 2,
    Capture = 3,
}

/// <summary>Canonical UPPER_SNAKE_CASE codes serialized verbatim in MCP results and audit entries.</summary>
public static class McpErrorCodes
{
    public const string None = "";
    public const string McpDisabled = "MCP_DISABLED";
    public const string Paused = "PAUSED";
    public const string Cancelled = "CANCELLED";
    public const string GuiUnavailable = "GUI_UNAVAILABLE";
    public const string TabNotFound = "TAB_NOT_FOUND";
    public const string TabMcpNotAuthorized = "TAB_MCP_NOT_AUTHORIZED";
    public const string BusMonitorReadOnly = "BUS_MONITOR_READ_ONLY";
    public const string ReadDisabled = "READ_DISABLED";
    public const string WriteDisabled = "WRITE_DISABLED";
    public const string HwControlDisabled = "HW_CONTROL_DISABLED";
    public const string CaptureDisabled = "CAPTURE_DISABLED";
    public const string TabBusy = "TAB_BUSY";
    public const string ReleasedForFlash = "RELEASED_FOR_FLASH";
    public const string NotConnected = "NOT_CONNECTED";
    public const string AlreadyConnected = "ALREADY_CONNECTED";
    public const string PortNotFound = "PORT_NOT_FOUND";
    public const string PortBusy = "PORT_BUSY";
    public const string RateLimited = "RATE_LIMITED";
    public const string WaitLimitExceeded = "WAIT_LIMIT_EXCEEDED";
    public const string WaitOverflow = "WAIT_OVERFLOW";
    public const string ExpectTimeout = "EXPECT_TIMEOUT";
    public const string SendTimeout = "SEND_TIMEOUT";
    public const string InvalidArgument = "INVALID_ARGUMENT";
    public const string InvalidHex = "INVALID_HEX";
    public const string InvalidMixed = "INVALID_MIXED";
    public const string InvalidRegex = "INVALID_REGEX";
    public const string ScanBudgetExceeded = "SCAN_BUDGET_EXCEEDED";
    public const string UnknownChecksum = "UNKNOWN_CHECKSUM";
    public const string PayloadTooLarge = "PAYLOAD_TOO_LARGE";
    public const string SequenceNotFound = "SEQUENCE_NOT_FOUND";
    public const string InfiniteLoopNotAllowed = "INFINITE_LOOP_NOT_ALLOWED";
    public const string NoWaveformParser = "NO_WAVEFORM_PARSER";
    public const string CaptureAlreadyActive = "CAPTURE_ALREADY_ACTIVE";
    public const string CaptureNotActive = "CAPTURE_NOT_ACTIVE";
    public const string CaptureLimitExceeded = "CAPTURE_LIMIT_EXCEEDED";
    public const string StorageError = "STORAGE_ERROR";
    public const string TransportError = "TRANSPORT_ERROR";
}

/// <summary>
/// Transport-agnostic operation result. <see cref="Message"/> is ALWAYS English (agent-facing),
/// independent of the GUI language; only GUI surfaces are localized.
/// </summary>
public readonly record struct AgentResult<T>(
    bool Success,
    T? Value,
    string ErrorCode,
    string? Message = null,
    string? ConflictSource = null)
{
#pragma warning disable CA1000 // Spec 12 §2.2 mandates AgentResult<T>.Ok/Fail factories.
    public static AgentResult<T> Ok(T value) => new(true, value, McpErrorCodes.None);

    public static AgentResult<T> Fail(string errorCode, string message, string? conflictSource = null) =>
        new(false, default, errorCode, message, conflictSource);

    public static AgentResult<T> FailWithValue(
        string errorCode,
        string message,
        T value,
        string? conflictSource = null) =>
        new(false, value, errorCode, message, conflictSource);
#pragma warning restore CA1000
}

/// <summary>Point-in-time authorization view of one tab.</summary>
public sealed record McpTabAuthorizationSnapshot(
    Guid TabId,
    McpTabKind Kind,
    string Title,
    bool IsMcpEnabled,
    string? DeviceFingerprint);

/// <summary>Effective authorization profile applied by the policy gate.</summary>
public sealed record McpPolicyProfile(
    bool BypassMasterSettingsSwitch,
    McpAccessScope EffectiveScope,
    bool AllowRead,
    bool AllowWrite,
    bool AllowHardwareControl,
    bool AllowCapture,
    string? PinnedPortSpec = null);

public interface IMcpAuthorizationContext
{
    McpTabAuthorizationSnapshot? TryGetTab(Guid tabId);

    IReadOnlyList<McpTabAuthorizationSnapshot> GetOpenTabs();
}

public interface IMcpRuntimeState
{
    McpSettings CurrentSettings { get; }

    McpPolicyProfile GetEffectiveProfile();

    bool IsEmergencyPaused { get; }

    event EventHandler? PolicyOrPauseChanged;
}

/// <summary>Redacted audit record. NEVER carries payload text, patterns, tokens, or headers.</summary>
public sealed record McpAuditEntry(
    DateTimeOffset Timestamp,
    McpTransportKind Transport,
    string ConnectionId,
    int? ClientProcessId,
    string OperationName,
    Guid? TabId,
    bool Succeeded,
    string ErrorCode,
    long ElapsedMs,
    int? BytesTransferred);

public interface IMcpAuditSink
{
    void Record(McpAuditEntry entry);

    IReadOnlyList<McpAuditEntry> GetRecent(int maxCount = 50);

    event EventHandler? Changed;
}
