using ChingSerials.Core.Storage;

namespace ChingSerials.Core.Updates;

/// <summary>
/// Persists runtime update bookkeeping (<c>LastUpdateCheckUtc</c>, <c>SkippedUpdateVersion</c>)
/// in isolated <c>update-state.json</c> with locked atomic read-modify-write so background update
/// checks never fire <see cref="IAppSettingsStore.Changed"/> across open serial tabs.
/// </summary>
public sealed class UpdateStateStore : IUpdateStateStore, IDisposable
{
    private static readonly DateTimeOffset _minimumValidTimestamp = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan _maxFutureSkew = TimeSpan.FromDays(1);

    private readonly IStoragePaths _paths;
    private readonly IAtomicJsonStore _jsonStore;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly Lock _stateLock = new();

    private UpdateState _current = new();

    public UpdateStateStore(IStoragePaths paths, IAtomicJsonStore jsonStore, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(jsonStore);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _paths = paths;
        _jsonStore = jsonStore;
        _timeProvider = timeProvider;
    }

    public UpdateState Current
    {
        get
        {
            lock (_stateLock)
            {
                return _current;
            }
        }
    }

    public async Task LoadAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var loaded = await _jsonStore.ReadOrDefaultAsync(
                _paths.UpdateStateFilePath,
                static () => new UpdateState(),
                ct).ConfigureAwait(false);

            var sanitized = Sanitize(loaded, _timeProvider.GetUtcNow());
            lock (_stateLock)
            {
                _current = sanitized;
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task UpdateAsync(Func<UpdateState, UpdateState> updater, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(updater);

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = _timeProvider.GetUtcNow();
            var latestOnDisk = await _jsonStore.ReadOrDefaultAsync(
                _paths.UpdateStateFilePath,
                static () => new UpdateState(),
                ct).ConfigureAwait(false);

            var baseline = Sanitize(latestOnDisk, now);
            var proposed = updater(baseline)
                ?? throw new InvalidOperationException("UpdateState updater returned null.");
            var sanitized = Sanitize(proposed, now);

            await _jsonStore.WriteAsync(_paths.UpdateStateFilePath, sanitized, ct).ConfigureAwait(false);
            lock (_stateLock)
            {
                _current = sanitized;
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public void Dispose() => _ioLock.Dispose();

    internal static UpdateState Sanitize(UpdateState state, DateTimeOffset nowUtc)
    {
        DateTimeOffset? lastCheck = state.LastUpdateCheckUtc;
        if (lastCheck is { } ts)
        {
            if (ts < _minimumValidTimestamp || ts > nowUtc + _maxFutureSkew)
            {
                lastCheck = null;
            }
        }

        string? skipped = null;
        if (!string.IsNullOrWhiteSpace(state.SkippedUpdateVersion)
            && SemanticVersion.TryParse(state.SkippedUpdateVersion, out var parsedSkipped))
        {
            skipped = parsedSkipped.ToString();
        }

        return new UpdateState(lastCheck, skipped);
    }
}
