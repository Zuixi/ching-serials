using System.Text;

namespace ChingSerials.Mcp.Protocol;

/// <summary>
/// Buffered newline-delimited reader with a hard character cap. Unlike
/// <see cref="StreamReader.ReadLineAsync(CancellationToken)"/>, a peer that never sends a newline
/// cannot grow an unbounded buffer and exhaust memory, and unlike a one-character async loop it
/// reads in 4 KiB chunks and scans them without per-character allocations.
/// </summary>
internal sealed class BoundedLineReader(StreamReader reader)
{
    private const int BufferSize = 4_096;

    private readonly char[] _buffer = new char[BufferSize];
    private int _pos;
    private int _len;

    /// <summary>Reads the next line, or <c>null</c> at EOF with no pending characters.</summary>
    /// <exception cref="JsonRpcLineTooLongException">The line exceeded <paramref name="maxLength"/>.</exception>
    public async ValueTask<string?> ReadLineAsync(int maxLength, CancellationToken token)
    {
        StringBuilder? builder = null;

        while (true)
        {
            if (_pos >= _len)
            {
                _len = await reader.ReadAsync(_buffer.AsMemory(), token).ConfigureAwait(false);
                _pos = 0;
                if (_len == 0)
                {
                    // A final line without a trailing newline is still a line.
                    return builder?.ToString();
                }
            }

            var buffered = _buffer.AsSpan(_pos, _len - _pos);
            var newlineIndex = buffered.IndexOf('\n');
            var count = newlineIndex >= 0 ? newlineIndex : buffered.Length;
            var accumulated = builder?.Length ?? 0;

            if (accumulated + count > maxLength)
            {
                throw new JsonRpcLineTooLongException(maxLength);
            }

            if (builder is null)
            {
                if (newlineIndex >= 0)
                {
                    _pos += newlineIndex + 1;
                    if (count > 0 && buffered[count - 1] == '\r')
                    {
                        count--;
                    }

                    return buffered[..count].ToString();
                }

                builder = new StringBuilder(Math.Min(maxLength, BufferSize));
            }

            builder.Append(buffered[..count]);
            _pos += count;

            if (newlineIndex >= 0)
            {
                _pos++; // Consume '\n'.
                if (builder.Length > 0 && builder[^1] == '\r')
                {
                    builder.Length--;
                }

                return builder.ToString();
            }
        }
    }
}

/// <summary>Raised when a peer sends a JSON-RPC line longer than the configured cap.</summary>
internal sealed class JsonRpcLineTooLongException(int maxLength)
    : Exception($"The JSON-RPC line exceeds the {maxLength}-character limit.")
{
    public int MaxLength { get; } = maxLength;
}
