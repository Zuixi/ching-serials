using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace ChingSerials.Mcp.Tests.Support;

/// <summary>Minimal newline-delimited JSON-RPC client for the real Named Pipe host.</summary>
internal sealed class PipeJsonClient : IAsyncDisposable
{
    private static readonly UTF8Encoding _encoding = new(encoderShouldEmitUTF8Identifier: false);

    private readonly NamedPipeClientStream _pipe;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;

    private PipeJsonClient(NamedPipeClientStream pipe)
    {
        _pipe = pipe;
        _reader = new StreamReader(pipe, _encoding, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        _writer = new StreamWriter(pipe, _encoding, leaveOpen: true) { AutoFlush = false, NewLine = "\n" };
    }

    public static async Task<PipeJsonClient> ConnectAsync(string pipeName, int timeoutMs = 5_000)
    {
        var pipe = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        await pipe.ConnectAsync(timeoutMs).ConfigureAwait(false);
        return new PipeJsonClient(pipe);
    }

    public async Task SendAsync(JsonObject message)
    {
        await _writer.WriteLineAsync(message.ToJsonString()).ConfigureAwait(false);
        await _writer.FlushAsync().ConfigureAwait(false);
    }

    public async Task<JsonObject?> ReadAsync(int timeoutMs = 5_000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            var line = await _reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
            return line is null ? null : JsonNode.Parse(line) as JsonObject;
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("Timed out waiting for a pipe response.");
        }
    }

    public async Task<JsonObject> ReadRequiredAsync(int timeoutMs = 5_000) =>
        await ReadAsync(timeoutMs).ConfigureAwait(false)
            ?? throw new Xunit.Sdk.XunitException("The pipe server closed before responding.");

    public async Task<JsonObject> InitializeAsync(long id = 1, string protocolVersion = "2025-06-18")
    {
        await SendAsync(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = "initialize",
                ["params"] = new JsonObject
                {
                    ["protocolVersion"] = protocolVersion,
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "pipe-test", ["version"] = "1.0" },
                },
            }).ConfigureAwait(false);

        var response = await ReadRequiredAsync().ConfigureAwait(false);

        await SendAsync(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/initialized",
            }).ConfigureAwait(false);

        return response;
    }

    public async Task<JsonObject> CallToolAsync(long id, string name, JsonObject? arguments = null)
    {
        await SendAsync(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = name,
                    ["arguments"] = arguments ?? new JsonObject(),
                },
            }).ConfigureAwait(false);

        return await ReadRequiredAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _reader.Dispose();
        _writer.Dispose();
        await _pipe.DisposeAsync().ConfigureAwait(false);
    }
}
