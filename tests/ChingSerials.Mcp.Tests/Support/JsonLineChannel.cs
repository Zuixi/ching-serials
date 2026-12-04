using System.Text;
using System.Text.Json.Nodes;

namespace ChingSerials.Mcp.Tests.Support;

/// <summary>Newline-delimited JSON-RPC 2.0 channel over a stream pair.</summary>
internal sealed class JsonLineChannel : IDisposable
{
    private static readonly UTF8Encoding _encoding = new(encoderShouldEmitUTF8Identifier: false);

    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;

    public JsonLineChannel(Stream read, Stream write)
    {
        _reader = new StreamReader(read, _encoding, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        _writer = new StreamWriter(write, _encoding, leaveOpen: true) { AutoFlush = false, NewLine = "\n" };
    }

    public Task SendAsync(JsonObject message) => SendRawAsync(message.ToJsonString());

    public async Task SendRawAsync(string line)
    {
        await _writer.WriteLineAsync(line).ConfigureAwait(false);
        await _writer.FlushAsync().ConfigureAwait(false);
    }

    public async Task<JsonObject?> ReadAsync(int timeoutMs = 5_000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        var line = await _reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
        if (line is null)
        {
            return null;
        }

        return JsonNode.Parse(line) as JsonObject;
    }

    public async Task<JsonObject> ReadRequiredAsync(int timeoutMs = 5_000) =>
        await ReadAsync(timeoutMs).ConfigureAwait(false)
            ?? throw new Xunit.Sdk.XunitException("Expected a JSON-RPC line but the stream reached EOF.");

    public void Dispose()
    {
        _reader.Dispose();
        _writer.Dispose();
    }
}
