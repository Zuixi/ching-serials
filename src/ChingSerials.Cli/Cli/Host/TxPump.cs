using System.Threading.Channels;
using ChingSerials.Cli.Cli.Args;
using ChingSerials.Core;
using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;

namespace ChingSerials.Cli.Cli.Host;

/// <summary>
/// Bounded TX pump (Spec 13 §4, C7/C7b/F2). Interactive mode enqueues non-blockingly and discards
/// input while not connected; stream mode backpressures and retains an interrupted chunk across a
/// reconnect. Write failures never map a session-time <c>PortNotFound</c> to exit <c>3</c>.
/// </summary>
internal sealed class TxPump : IAsyncDisposable
{
    public const int Capacity = 256;

    private static readonly TimeSpan _noticeThrottle = TimeSpan.FromSeconds(1);

    private readonly IPortSession _session;
    private readonly bool _streamMode;
    private readonly NoticeWriter _notices;
    private readonly Func<SerialTransportException, Task> _onTransientDisconnect;
    private readonly Func<SerialTransportException, Task> _onFatal;
    private readonly Channel<ReadOnlyMemory<byte>> _channel;
    private readonly SemaphoreSlim _connectedSignal = new(0, 1);
    private readonly CoalescedSignal _progress = new();
    private readonly CancellationTokenSource _workerCts = new();

    private Task? _worker;
    private long _pendingBytes;
    private int _inputCompleted;

    public TxPump(
        IPortSession session,
        bool streamMode,
        NoticeWriter notices,
        Func<SerialTransportException, Task> onTransientDisconnect,
        Func<SerialTransportException, Task> onFatal)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(notices);
        ArgumentNullException.ThrowIfNull(onTransientDisconnect);
        ArgumentNullException.ThrowIfNull(onFatal);

        _session = session;
        _streamMode = streamMode;
        _notices = notices;
        _onTransientDisconnect = onTransientDisconnect;
        _onFatal = onFatal;
        _channel = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(Capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
    }

    /// <summary>Valid UTF-8 bytes accepted into the pipeline but not yet written successfully.</summary>
    public long UnsentByteCount => Interlocked.Read(ref _pendingBytes);

    public void Start() => _worker = Task.Run(() => RunAsync(_workerCts.Token));

    /// <summary>Interactive enqueue: never blocks; drops with a throttled notice when full or disconnected.</summary>
    public bool TryEnqueue(ReadOnlyMemory<byte> chunk)
    {
        if (_session.State != SessionState.Connected)
        {
            _notices.WriteThrottled("input-discarded", CliMessages.InputDiscarded(), _noticeThrottle);
            return false;
        }

        if (!_channel.Writer.TryWrite(chunk))
        {
            _notices.WriteThrottled("input-dropped", CliMessages.InputDropped(), _noticeThrottle);
            return false;
        }

        Interlocked.Add(ref _pendingBytes, chunk.Length);
        _progress.Set();
        return true;
    }

    /// <summary>Stream enqueue: applies backpressure so piped stdin is never silently dropped (C7b).</summary>
    public async Task WriteAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct)
    {
        await _channel.Writer.WriteAsync(chunk, ct).ConfigureAwait(false);
        Interlocked.Add(ref _pendingBytes, chunk.Length);
        _progress.Set();
    }

    /// <summary>Signals stdin EOF so <see cref="WaitForDrainAsync"/> can complete.</summary>
    public void SignalInputComplete()
    {
        Volatile.Write(ref _inputCompleted, 1);
        _progress.Set();
    }

    /// <summary>Wakes a retained chunk after a successful reconnect.</summary>
    public void NotifyConnected()
    {
        try
        {
            _connectedSignal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already signalled.
        }
    }

    /// <summary>
    /// Waits until stdin EOF was signalled, every accepted chunk was written, and no retained chunk
    /// is in flight. Return before arming <c>--idle-exit</c> so it never fires ahead of TX (L7).
    /// </summary>
    public async Task WaitForDrainAsync(CancellationToken ct)
    {
        while (Volatile.Read(ref _inputCompleted) == 0 || Interlocked.Read(ref _pendingBytes) > 0)
        {
            ct.ThrowIfCancellationRequested();
            var version = _progress.Version;
            if (Volatile.Read(ref _inputCompleted) != 0 && Interlocked.Read(ref _pendingBytes) == 0)
            {
                return;
            }

            await _progress.WaitForChangeAsync(version, ct).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Writer.TryComplete();
        _workerCts.Cancel();
        if (_worker is not null)
        {
            try
            {
                await _worker.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Bounded.
            }
            catch (OperationCanceledException)
            {
                // Expected.
            }
        }

        _workerCts.Dispose();
        _connectedSignal.Dispose();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (await _channel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (_channel.Reader.TryRead(out var chunk))
                {
                    await SendAsync(chunk, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }
        catch (ChannelClosedException)
        {
            // Channel completed.
        }
    }

    private async Task SendAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct)
    {
        var length = chunk.Length;
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (_session.State != SessionState.Connected)
            {
                if (!_streamMode)
                {
                    Complete(length);
                    _notices.WriteThrottled("input-discarded", CliMessages.InputDiscarded(), _noticeThrottle);
                    return;
                }

                await WaitForConnectedAsync(ct).ConfigureAwait(false);
            }

            try
            {
                await _session.SendRawAsync(chunk, ct).ConfigureAwait(false);
                Complete(length);
                return;
            }
            catch (SerialTransportException ex) when (ex.Kind is SerialErrorKind.PortNotFound or SerialErrorKind.DeviceRemoved)
            {
                await _onTransientDisconnect(ex).ConfigureAwait(false);
                if (!_streamMode)
                {
                    Complete(length);
                    _notices.WriteThrottled("input-discarded", CliMessages.InputDiscarded(), _noticeThrottle);
                    return;
                }

                // C7b: retain the chunk and retry after the reconnect controller restores Connected.
                await WaitForConnectedAsync(ct).ConfigureAwait(false);
            }
            catch (SerialTransportException ex)
            {
                Complete(length);
                await _onFatal(ex).ConfigureAwait(false);
                return;
            }
        }
    }

    private async Task WaitForConnectedAsync(CancellationToken ct)
    {
        while (_session.State != SessionState.Connected)
        {
            ct.ThrowIfCancellationRequested();
            await _connectedSignal.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private void Complete(int length)
    {
        Interlocked.Add(ref _pendingBytes, -length);
        _progress.Set();
    }
}
