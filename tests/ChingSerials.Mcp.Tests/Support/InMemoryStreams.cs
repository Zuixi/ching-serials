using System.IO.Pipelines;
using ChingSerials.Mcp.Protocol;

namespace ChingSerials.Mcp.Tests.Support;

/// <summary>Two independent in-memory byte pipes forming the relay's client-facing stdio pair.</summary>
internal sealed class InMemoryDuplex : IAsyncDisposable
{
    private readonly Pipe _clientToRouter = new();
    private readonly Pipe _routerToClient = new();

    public InMemoryDuplex()
    {
        RouterInput = _clientToRouter.Reader.AsStream(leaveOpen: true);
        ClientOutput = _clientToRouter.Writer.AsStream(leaveOpen: true);
        RouterOutput = _routerToClient.Writer.AsStream(leaveOpen: true);
        ClientInput = _routerToClient.Reader.AsStream(leaveOpen: true);
    }

    /// <summary>Stream the router reads client requests from.</summary>
    public Stream RouterInput { get; }

    /// <summary>Stream the router writes responses to.</summary>
    public Stream RouterOutput { get; }

    /// <summary>Stream the test writes client requests to.</summary>
    public Stream ClientOutput { get; }

    /// <summary>Stream the test reads router responses from.</summary>
    public Stream ClientInput { get; }

    /// <summary>Signals EOF on the client's stdin to the router.</summary>
    public void CloseClientInput() => _clientToRouter.Writer.Complete();

    public async ValueTask DisposeAsync()
    {
        await _clientToRouter.Writer.CompleteAsync().ConfigureAwait(false);
        await _routerToClient.Writer.CompleteAsync().ConfigureAwait(false);
    }
}

/// <summary>In-memory upstream (GUI) connection with test-controlled server-side streams.</summary>
internal sealed class InMemoryUpstreamConnection : IMcpUpstreamConnection
{
    private readonly Pipe _relayToServer = new();
    private readonly Pipe _serverToRelay = new();
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly Stream _serverInput;
    private readonly Stream _serverOutput;

    public InMemoryUpstreamConnection()
    {
        _input = _serverToRelay.Reader.AsStream(leaveOpen: true);
        _output = _relayToServer.Writer.AsStream(leaveOpen: true);
        _serverInput = _relayToServer.Reader.AsStream(leaveOpen: true);
        _serverOutput = _serverToRelay.Writer.AsStream(leaveOpen: true);
    }

    public Stream Input => _input;

    public Stream Output => _output;

    /// <summary>Requests written by the relay, read by the simulated GUI server.</summary>
    public Stream ServerInput => _serverInput;

    /// <summary>Responses written by the simulated GUI server, read by the relay.</summary>
    public Stream ServerOutput => _serverOutput;

    /// <summary>Simulates the GUI process exiting by EOF-ing the server-to-relay direction.</summary>
    public void DisconnectFromServer() => _serverToRelay.Writer.Complete();

    public async ValueTask DisposeAsync()
    {
        await _serverToRelay.Writer.CompleteAsync().ConfigureAwait(false);
        await _relayToServer.Writer.CompleteAsync().ConfigureAwait(false);
    }
}

/// <summary>Connector that hands the relay a fresh in-memory connection per call.</summary>
internal sealed class ScriptedUpstreamConnector : IMcpUpstreamConnector
{
    private int _connectCount;

    public ScriptedUpstreamConnector(Func<InMemoryUpstreamConnection, Task>? handler = null) =>
        Handler = handler;

    public Func<InMemoryUpstreamConnection, Task>? Handler { get; set; }

    /// <summary>When set, every connect attempt fails with this exception.</summary>
    public Exception? ConnectException { get; set; }

    public int ConnectCount => Volatile.Read(ref _connectCount);

    public Task<IMcpUpstreamConnection> ConnectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _connectCount);

        if (ConnectException is { } error)
        {
            return Task.FromException<IMcpUpstreamConnection>(error);
        }

        var connection = new InMemoryUpstreamConnection();

        if (Handler is { } handler)
        {
            _ = RunHandlerAsync(connection, handler);
        }

        return Task.FromResult<IMcpUpstreamConnection>(connection);
    }

    private static async Task RunHandlerAsync(
        InMemoryUpstreamConnection connection,
        Func<InMemoryUpstreamConnection, Task> handler)
    {
        try
        {
            await handler(connection).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Tests deliberately disconnect mid-stream.
        }
    }
}
