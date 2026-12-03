namespace ChingSerials.Mcp.Relay;

/// <summary>Classification of a failed Named Pipe client connection attempt (Spec 12 §7.3).</summary>
internal enum PipeConnectFailure
{
    /// <summary>No server is listening (ERROR_FILE_NOT_FOUND / timeout while absent).</summary>
    NotFound = 0,

    /// <summary>All server instances are occupied (ERROR_PIPE_BUSY, Win32 error 231).</summary>
    Busy = 1,

    /// <summary>The pipe exists but belongs to another user or integrity level.</summary>
    AccessDenied = 2,

    /// <summary>The connect attempt exceeded its timeout.</summary>
    Timeout = 3,
}

internal sealed class PipeConnectException : Exception
{
    public PipeConnectException(PipeConnectFailure failure, string message, Exception? innerException = null)
        : base(message, innerException) =>
        Failure = failure;

    public PipeConnectFailure Failure { get; }
}

/// <summary>Test seam over <see cref="System.IO.Pipes.NamedPipeClientStream"/>.</summary>
internal interface IPipeClientConnector
{
    Task<Protocol.IMcpUpstreamConnection> ConnectAsync(
        string pipeName,
        TimeSpan timeout,
        CancellationToken cancellationToken);
}

/// <summary>Current-session GUI process probe used to avoid launching a duplicate window.</summary>
internal interface ISessionProcessProbe
{
    int CurrentSessionId { get; }

    bool IsGuiProcessRunningInCurrentSession();
}

/// <summary>Session 0 / interactive-desktop probe used by the detached launcher.</summary>
internal interface IUserSessionProbe
{
    int CurrentSessionId { get; }

    bool IsSessionZero { get; }
}

internal sealed record GuiExecutableValidation(bool IsValid, string? ResolvedPath, string? Reason)
{
    public static GuiExecutableValidation Valid(string path) => new(true, path, null);

    public static GuiExecutableValidation Invalid(string reason) => new(false, null, reason);
}

/// <summary>Resolves and validates the sibling <c>ChingSerials.App.exe</c> (ADR-0011 §2.6).</summary>
internal interface IGuiExecutableValidator
{
    GuiExecutableValidation Validate();
}

internal sealed record GuiLaunchOutcome(
    bool Launched,
    int? ProcessId,
    string? ErrorMessage,
    bool UsedExplorerFallback = false)
{
    public static GuiLaunchOutcome Success(int? processId, bool usedExplorerFallback) =>
        new(true, processId, null, usedExplorerFallback);

    public static GuiLaunchOutcome Failure(string message) => new(false, null, message);
}

/// <summary>Job-object-detached GUI launch seam (Spec 12 §7.4).</summary>
internal interface IDetachedGuiLauncher
{
    GuiLaunchOutcome Launch(string executablePath, string? arguments, bool minimized);
}
