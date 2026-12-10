namespace ChingSerials.Core.Mcp;

public enum McpAccessScope : byte
{
    PerTab = 0,
    AllPorts = 1,
}

public enum McpOutputMode : byte
{
    Full = 0,
    ConciseText = 1,
}

public enum McpHttpBindMode : byte
{
    Loopback = 0,
    Lan = 1,
}

/// <summary>
/// Isolated, security-critical MCP settings persisted in <c>mcp.json</c>. The Bearer token is
/// deliberately NOT a member of this record; it is stored separately as a DPAPI blob.
/// </summary>
public sealed record McpSettings(
    bool IsEnabled = false,
    bool IsEmergencyPaused = false,
    bool EnableHttpTransport = false,
    int HttpPort = 11228,
    long Revision = 0,
    McpAccessScope Scope = McpAccessScope.PerTab,
    bool AllowRead = true,
    bool AllowWrite = false,
    bool AllowHardwareControl = false,
    bool AllowCapture = false,
    bool AutoLaunchGui = true,
    bool AutoLaunchGuiMinimized = true,
    McpOutputMode OutputMode = McpOutputMode.Full,
    int DefaultMaxReadBytes = 16_384,
    int MaxCallsPerSecond = 20,
    int MaxConcurrentWaits = 16,
    int MaxConcurrentWaitsPerTab = 4,
    int MaxSendPayloadBytes = 65_536,
    int MaxCaptureMegabytes = 1_024,
    McpHttpBindMode HttpBindMode = McpHttpBindMode.Loopback)
{
    public static McpSettings Default { get; } = new();
}

public interface IMcpSettingsStore
{
    McpSettings Current { get; }

    /// <summary>
    /// True when the most recent token read could not be decrypted with this Windows user's DPAPI
    /// key (for example a Portable folder copied to another machine/user). Never logged.
    /// </summary>
    bool LastTokenDecryptFailed { get; }

    /// <summary>Raised monotonically on load, update, and external file change.</summary>
    event EventHandler<McpSettings>? Changed;

    Task LoadAsync(CancellationToken ct = default);

    /// <summary>
    /// Cross-process read-modify-write: acquires <c>mcp.json.lock</c>, reloads from disk, applies
    /// <paramref name="update"/>, sanitizes, writes atomically, and releases the lock. The callback MUST be
    /// field-level (<c>s =&gt; s with { X = value }</c>) and MUST NOT alter <see cref="McpSettings.Revision"/>;
    /// the store increments it. A callback that changes <see cref="McpSettings.Revision"/> is rejected.
    /// </summary>
    Task<McpSettings> UpdateAsync(Func<McpSettings, McpSettings> update, CancellationToken ct = default);

    /// <summary>Returns the decrypted Bearer token, or null if absent/undecryptable. Never logged.</summary>
    string? GetBearerToken();

    /// <summary>
    /// Generates a 32-byte CSPRNG unpadded base64url token (43 chars), stores it DPAPI-protected via the
    /// same locked read-modify-write, and returns it. Throws <c>StorageException</c> on persistence failure.
    /// </summary>
    Task<string> RegenerateBearerTokenAsync(CancellationToken ct = default);
}
