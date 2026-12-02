namespace ChingSerials.Core.Automation;

/// <summary>
/// UI-free async mutual-exclusion gate for automated TX transitions. Disposal is a normal,
/// non-throwing outcome: <see cref="TryEnterAsync"/> returns <see langword="null"/> once the gate is
/// disposed (or while it is disposing), so late fire-and-forget callers never observe
/// <see cref="ObjectDisposedException"/> and never leak unobserved task exceptions.
/// </summary>
public sealed class TxArbitrationGate : IAsyncDisposable
{
    // Managed-only gate: AvailableWaitHandle is never accessed, so it owns no OS handle and is
    // intentionally never disposed (waiters may still be draining during teardown).
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Lock _stateLock = new();
    private bool _disposed;

    public bool IsDisposed
    {
        get
        {
            lock (_stateLock)
            {
                return _disposed;
            }
        }
    }

    /// <summary>
    /// Creates a source cancelled by <paramref name="ct"/> or by gate disposal, or
    /// <see langword="null"/> if the gate is already disposed. The dispose token is only read
    /// under the state lock, strictly before the underlying source can be disposed.
    /// </summary>
    public CancellationTokenSource? TryCreateLinkedSource(CancellationToken ct)
    {
        lock (_stateLock)
        {
            return _disposed
                ? null
                : CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        }
    }

    /// <summary>
    /// Waits for exclusive ownership. Returns <see langword="null"/> if the gate is disposed
    /// before or while waiting. Throws <see cref="OperationCanceledException"/> only when
    /// <paramref name="ct"/> is cancelled on a live gate.
    /// </summary>
#pragma warning disable CA2000 // Linked source ownership transfers to the returned lease.
    public async Task<TxArbitrationLease?> TryEnterAsync(CancellationToken ct = default)
    {
        var linked = TryCreateLinkedSource(ct);
        if (linked is null)
        {
            return null;
        }

        try
        {
            await _semaphore.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsDisposed)
        {
            linked.Dispose();
            return null;
        }
        catch
        {
            linked.Dispose();
            throw;
        }

        if (IsDisposed)
        {
            _semaphore.Release();
            linked.Dispose();
            return null;
        }

        return new TxArbitrationLease(_semaphore, linked);
    }
#pragma warning restore CA2000

    /// <summary>
    /// Cancels all waiters and in-flight owners' tokens, then drains the gate so no caller can
    /// touch the guarded resources after this task completes.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        await _disposeCts.CancelAsync().ConfigureAwait(false);

        await _semaphore.WaitAsync().ConfigureAwait(false);
        _semaphore.Release();

        _disposeCts.Dispose();
    }
}

/// <summary>Exclusive ownership of a <see cref="TxArbitrationGate"/>; dispose to release.</summary>
public sealed class TxArbitrationLease : IDisposable
{
    private SemaphoreSlim? _semaphore;
    private readonly CancellationTokenSource _linked;

    internal TxArbitrationLease(SemaphoreSlim semaphore, CancellationTokenSource linked)
    {
        _semaphore = semaphore;
        _linked = linked;
    }

    /// <summary>Cancelled by the caller's token or by gate disposal.</summary>
    public CancellationToken Token => _linked.Token;

    public void Dispose()
    {
        var semaphore = Interlocked.Exchange(ref _semaphore, null);
        if (semaphore is null)
        {
            return;
        }

        semaphore.Release();
        _linked.Dispose();
    }
}
