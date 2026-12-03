using System.IO.Pipes;
using System.Runtime.InteropServices;
using ChingSerials.Mcp.Protocol;
using Windows.Win32;

namespace ChingSerials.Mcp.Relay;

/// <summary>
/// Real <see cref="NamedPipeClientStream"/> connector. Error classes are preserved so the relay can
/// distinguish <c>ERROR_PIPE_BUSY</c> (never launch) from "no server" (launch allowed) and a
/// foreign-owner/integrity mismatch (never launch) per Spec 12 §7.3 and ADR-0011 §1.3.
/// </summary>
internal sealed class NamedPipeClientConnector : IPipeClientConnector
{
    private const int ErrorFileNotFound = 2;
    private const int ErrorAccessDenied = 5;
    private const int ErrorSemTimeout = 121;
    private const int ErrorPipeBusy = 231;

    public async Task<IMcpUpstreamConnection> ConnectAsync(
        string pipeName,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);

#pragma warning disable CA2000 // Every failure path disposes the pipe; success transfers ownership to the connection.
        var pipe = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
#pragma warning restore CA2000

        try
        {
            var timeoutMs = timeout <= TimeSpan.Zero ? 0 : (int)Math.Ceiling(timeout.TotalMilliseconds);
            await pipe.ConnectAsync(timeoutMs, cancellationToken).ConfigureAwait(false);
            return new NamedPipeUpstreamConnection(pipe);
        }
        catch (UnauthorizedAccessException ex)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw new PipeConnectException(
                PipeConnectFailure.AccessDenied,
                $"Access denied connecting to the MCP pipe '{pipeName}'.",
                ex);
        }
        catch (TimeoutException ex)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw Classify(pipeName, ex);
        }
        catch (IOException ex)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw Classify(pipeName, ex);
        }
        catch (OperationCanceledException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static PipeConnectException Classify(string pipeName, Exception innerException)
    {
        var failure = ProbeFailure(pipeName);
        return failure switch
        {
            PipeConnectFailure.Busy => new PipeConnectException(
                PipeConnectFailure.Busy,
                $"All Ching Serials MCP pipe instances are busy ('{pipeName}').",
                innerException),
            PipeConnectFailure.AccessDenied => new PipeConnectException(
                PipeConnectFailure.AccessDenied,
                $"The MCP pipe '{pipeName}' is owned by another user or integrity level.",
                innerException),
            PipeConnectFailure.NotFound => new PipeConnectException(
                PipeConnectFailure.NotFound,
                $"No Ching Serials MCP server is listening on '{pipeName}'.",
                innerException),
            _ => new PipeConnectException(
                PipeConnectFailure.Timeout,
                $"Timed out connecting to the MCP pipe '{pipeName}'.",
                innerException),
        };
    }

    private static PipeConnectFailure ProbeFailure(string pipeName)
    {
        // WaitNamedPipe with a zero timeout reports why an instance is unavailable without blocking.
        if (NativeMethods.WaitNamedPipe(ToWin32PipePath(pipeName), 0) != false)
        {
            // The pipe became available between the failed connect and this probe; treat it as a
            // transient timeout so the caller may retry.
            return PipeConnectFailure.Timeout;
        }

        return Marshal.GetLastPInvokeError() switch
        {
            // WaitNamedPipe reports ERROR_SEM_TIMEOUT when a pipe exists but every instance is
            // busy; ERROR_PIPE_BUSY is included for the CreateFile-style classification.
            ErrorSemTimeout or ErrorPipeBusy => PipeConnectFailure.Busy,
            ErrorAccessDenied => PipeConnectFailure.AccessDenied,
            ErrorFileNotFound => PipeConnectFailure.NotFound,
            _ => PipeConnectFailure.NotFound,
        };
    }

    /// <summary>
    /// Win32 <c>WaitNamedPipeW</c> needs the full <c>\\.\pipe\</c> path, unlike
    /// <see cref="NamedPipeClientStream"/> which accepts the bare name (Spec 12 §7.3).
    /// </summary>
    internal static string ToWin32PipePath(string pipeName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        const string prefix = @"\\.\pipe\";
        return pipeName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? pipeName
            : prefix + pipeName;
    }

    private sealed class NamedPipeUpstreamConnection(NamedPipeClientStream pipe) : IMcpUpstreamConnection
    {
        public Stream Input => pipe;

        public Stream Output => pipe;

        public ValueTask DisposeAsync() => pipe.DisposeAsync();
    }
}
