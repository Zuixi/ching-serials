using ChingSerials.Core.Storage;

namespace ChingSerials.Core.Automation;

/// <summary>
/// A persisted outbound command recorded by <see cref="ISendHistoryStore"/>.
/// Preserves format and checksum for recall; <see cref="LineEnding"/> is retained for legacy
/// JSON compatibility (active line ending is owned per device by <c>DeviceProfile.SendLineEnding</c>).
/// </summary>
public sealed record SendHistoryEntry(
    string Id,
    string Payload,
    PayloadFormat Format = PayloadFormat.Text,
    LineEndingKind LineEnding = LineEndingKind.CrLf,
    string? ChecksumProviderId = null,
    bool IsPinned = false,
    DateTimeOffset LastUsedUtc = default);

/// <summary>
/// Persists recent and pinned send-composer commands across launches using atomic JSON storage.
/// </summary>
public interface ISendHistoryStore
{
    IReadOnlyList<SendHistoryEntry> GetAll();

    event EventHandler? Changed;

    Task LoadAsync(CancellationToken ct = default);

    Task RecordAsync(SendRequest request, CancellationToken ct = default);

    Task TogglePinAsync(string id, CancellationToken ct = default);

    Task DeleteAsync(string id, CancellationToken ct = default);

    Task ClearUnpinnedAsync(CancellationToken ct = default);
}

public sealed class SendHistoryStore : ISendHistoryStore, IDisposable
{
    public const int MaxUnpinnedEntries = 100;

    private readonly IStoragePaths _paths;
    private readonly IAtomicJsonStore _jsonStore;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly Lock _stateLock = new();

    private List<SendHistoryEntry> _entries = [];

    public SendHistoryStore(IStoragePaths paths, IAtomicJsonStore jsonStore, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(jsonStore);

        _paths = paths;
        _jsonStore = jsonStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public event EventHandler? Changed;

    public IReadOnlyList<SendHistoryEntry> GetAll()
    {
        lock (_stateLock)
        {
            return _entries.ToArray();
        }
    }

    public async Task LoadAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            var loaded = await _jsonStore.ReadOrDefaultAsync(
                _paths.SendHistoryFilePath,
                static () => new List<SendHistoryEntry>(),
                ct);

            var normalized = NormalizeAndSort(loaded);
            lock (_stateLock)
            {
                _entries = normalized;
            }
        }
        finally
        {
            _ioLock.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task RecordAsync(SendRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.RawInput))
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();
        var lineEnding = request.Format == PayloadFormat.Hex ? LineEndingKind.None : request.LineEnding;
        var checksumId = string.IsNullOrWhiteSpace(request.ChecksumProviderId)
            ? null
            : request.ChecksumProviderId.Trim();

        await _ioLock.WaitAsync(ct);
        try
        {
            var working = CopyCurrentLocked();
            var existingIndex = working.FindIndex(e =>
                e.Format == request.Format
                && string.Equals(e.Payload, request.RawInput, StringComparison.Ordinal));

            SendHistoryEntry updated;
            if (existingIndex >= 0)
            {
                var existing = working[existingIndex];
                working.RemoveAt(existingIndex);
                updated = existing with
                {
                    LineEnding = lineEnding,
                    ChecksumProviderId = checksumId,
                    LastUsedUtc = now,
                };
            }
            else
            {
                updated = new SendHistoryEntry(
                    Id: Guid.NewGuid().ToString("N"),
                    Payload: request.RawInput,
                    Format: request.Format,
                    LineEnding: lineEnding,
                    ChecksumProviderId: checksumId,
                    IsPinned: false,
                    LastUsedUtc: now);
            }

            working.Insert(0, updated);
            working = SortAndTrim(working);

            await _jsonStore.WriteAsync(_paths.SendHistoryFilePath, working, ct);
            lock (_stateLock)
            {
                _entries = working;
            }
        }
        finally
        {
            _ioLock.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task TogglePinAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        var changed = false;
        await _ioLock.WaitAsync(ct);
        try
        {
            var working = CopyCurrentLocked();
            var idx = working.FindIndex(e => e.Id.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                changed = true;
                working[idx] = working[idx] with { IsPinned = !working[idx].IsPinned };
                working = SortAndTrim(working);

                await _jsonStore.WriteAsync(_paths.SendHistoryFilePath, working, ct);
                lock (_stateLock)
                {
                    _entries = working;
                }
            }
        }
        finally
        {
            _ioLock.Release();
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        var changed = false;
        await _ioLock.WaitAsync(ct);
        try
        {
            var working = CopyCurrentLocked();
            if (working.RemoveAll(e => e.Id.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase)) > 0)
            {
                changed = true;
                await _jsonStore.WriteAsync(_paths.SendHistoryFilePath, working, ct);
                lock (_stateLock)
                {
                    _entries = working;
                }
            }
        }
        finally
        {
            _ioLock.Release();
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task ClearUnpinnedAsync(CancellationToken ct = default)
    {
        var changed = false;
        await _ioLock.WaitAsync(ct);
        try
        {
            var working = CopyCurrentLocked();
            if (working.RemoveAll(static e => !e.IsPinned) > 0)
            {
                changed = true;
                await _jsonStore.WriteAsync(_paths.SendHistoryFilePath, working, ct);
                lock (_stateLock)
                {
                    _entries = working;
                }
            }
        }
        finally
        {
            _ioLock.Release();
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose() => _ioLock.Dispose();

    private List<SendHistoryEntry> CopyCurrentLocked()
    {
        lock (_stateLock)
        {
            return [.. _entries];
        }
    }

    private static List<SendHistoryEntry> NormalizeAndSort(IEnumerable<SendHistoryEntry> source)
    {
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dedup = new List<SendHistoryEntry>();

        foreach (var raw in source)
        {
            if (raw is null || string.IsNullOrWhiteSpace(raw.Payload))
            {
                continue;
            }

            var id = string.IsNullOrWhiteSpace(raw.Id) ? Guid.NewGuid().ToString("N") : raw.Id.Trim();
            if (!seenIds.Add(id))
            {
                id = Guid.NewGuid().ToString("N");
                seenIds.Add(id);
            }

            var normalized = raw with
            {
                Id = id,
                LineEnding = raw.Format == PayloadFormat.Hex ? LineEndingKind.None : raw.LineEnding,
                ChecksumProviderId = string.IsNullOrWhiteSpace(raw.ChecksumProviderId)
                    ? null
                    : raw.ChecksumProviderId.Trim(),
            };

            var dupIndex = dedup.FindIndex(e =>
                e.Format == normalized.Format
                && string.Equals(e.Payload, normalized.Payload, StringComparison.Ordinal));
            if (dupIndex >= 0)
            {
                var existing = dedup[dupIndex];
                if (normalized.IsPinned || normalized.LastUsedUtc > existing.LastUsedUtc)
                {
                    dedup[dupIndex] = normalized with
                    {
                        IsPinned = existing.IsPinned || normalized.IsPinned,
                        LastUsedUtc = normalized.LastUsedUtc >= existing.LastUsedUtc
                            ? normalized.LastUsedUtc
                            : existing.LastUsedUtc,
                    };
                }
            }
            else
            {
                dedup.Add(normalized);
            }
        }

        return SortAndTrim(dedup);
    }

    private static List<SendHistoryEntry> SortAndTrim(List<SendHistoryEntry> entries)
    {
        entries.Sort(static (a, b) =>
        {
            var pinCompare = b.IsPinned.CompareTo(a.IsPinned);
            if (pinCompare != 0)
            {
                return pinCompare;
            }

            return b.LastUsedUtc.CompareTo(a.LastUsedUtc);
        });

        var result = new List<SendHistoryEntry>(entries.Count);
        var unpinnedCount = 0;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.IsPinned)
            {
                result.Add(entry);
            }
            else if (unpinnedCount < MaxUnpinnedEntries)
            {
                result.Add(entry);
                unpinnedCount++;
            }
        }

        return result;
    }
}
