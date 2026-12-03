namespace ChingSerials.Mcp.Protocol;

/// <summary>Role of this process in the pipe-based primary election (Spec 12 §7.2).</summary>
public enum McpPipeHostRole
{
    /// <summary>Not running.</summary>
    Stopped = 0,

    /// <summary>Owns the first pipe instance and serves clients (and HTTP, when enabled).</summary>
    Primary = 1,

    /// <summary>Another same-user primary exists; retries acquisition periodically.</summary>
    Secondary = 2,

    /// <summary>The pipe name is squatted by a foreign owner; never hosts a pipe.</summary>
    PipeConflictSquatted = 3,
}

/// <summary>Result of probing an existing pipe (Spec 12 §7.2).</summary>
public enum McpPipeProbeResult
{
    /// <summary>A same-user server accepted the probe connection.</summary>
    Connected = 0,

    /// <summary>No server is listening on the pipe name.</summary>
    NotListening = 1,

    /// <summary>A pipe exists but denies this user: it is owned by another security principal.</summary>
    ForeignOwner = 2,
}

/// <summary>Tuning seams for <see cref="McpPipeHost"/> election, injectable for fast tests.</summary>
public sealed class McpPipeElectionOptions
{
    /// <summary>Retry interval used while another window is primary (default <c>2 s ± jitter</c>).</summary>
    public TimeSpan RetryInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Timeout for the <c>CurrentUserOnly</c> probe connect (default <c>500 ms</c>).</summary>
    public TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>When true, disables the ±10 % jitter on <see cref="RetryInterval"/> (deterministic tests).</summary>
    public bool DisableJitter { get; init; }

    /// <summary>Optional custom probe used by tests to simulate a foreign-owner pipe.</summary>
    public Func<string, CancellationToken, Task<McpPipeProbeResult>>? ProbeAsync { get; init; }
}
