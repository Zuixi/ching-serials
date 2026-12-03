namespace ChingSerials.Mcp.Protocol;

/// <summary>
/// Duplex pass-through stream that records the last read/write activity so
/// <see cref="McpPipeHost"/> can enforce an idle timeout without polling the pipe directly.
/// </summary>
internal sealed class ActivityTrackingStream(Stream inner) : Stream
{
    private long _lastActivityTicks = Environment.TickCount64;

    public TimeSpan IdleFor =>
        TimeSpan.FromMilliseconds(Environment.TickCount64 - Volatile.Read(ref _lastActivityTicks));

    public override bool CanRead => inner.CanRead;

    public override bool CanWrite => inner.CanWrite;

    public override bool CanSeek => inner.CanSeek;

    public override long Length => inner.Length;

    public override long Position
    {
        get => inner.Position;
        set => inner.Position = value;
    }

    public override void Flush() => inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) =>
        inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = inner.Read(buffer, offset, count);
        MarkActivity();
        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        var read = inner.Read(buffer);
        MarkActivity();
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        TrackAsync(inner.ReadAsync(buffer, offset, count, cancellationToken));

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        TrackAsync(inner.ReadAsync(buffer, cancellationToken));

    public override void Write(byte[] buffer, int offset, int count)
    {
        inner.Write(buffer, offset, count);
        MarkActivity();
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        inner.Write(buffer);
        MarkActivity();
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        TrackAsync(inner.WriteAsync(buffer, offset, count, cancellationToken));

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        TrackAsync(inner.WriteAsync(buffer, cancellationToken));

    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

    public override void SetLength(long value) => inner.SetLength(value);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    private void MarkActivity() => Volatile.Write(ref _lastActivityTicks, Environment.TickCount64);

    private async Task<int> TrackAsync(Task<int> task)
    {
        var result = await task.ConfigureAwait(false);
        MarkActivity();
        return result;
    }

    private async ValueTask<int> TrackAsync(ValueTask<int> task)
    {
        var result = await task.ConfigureAwait(false);
        MarkActivity();
        return result;
    }

    private async Task TrackAsync(Task task)
    {
        await task.ConfigureAwait(false);
        MarkActivity();
    }

    private async ValueTask TrackAsync(ValueTask task)
    {
        await task.ConfigureAwait(false);
        MarkActivity();
    }
}
