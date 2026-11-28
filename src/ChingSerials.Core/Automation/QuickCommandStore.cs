using ChingSerials.Core.Storage;

namespace ChingSerials.Core.Automation;

public sealed class QuickCommandStore : IQuickCommandStore, IDisposable
{
    private readonly IStoragePaths _paths;
    private readonly IAtomicJsonStore _jsonStore;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly Lock _stateLock = new();

    private List<QuickCommand> _commands = [];

    public QuickCommandStore(IStoragePaths paths, IAtomicJsonStore jsonStore)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(jsonStore);

        _paths = paths;
        _jsonStore = jsonStore;
    }

    public event EventHandler? Changed;

    public IReadOnlyList<QuickCommand> GetAll()
    {
        lock (_stateLock)
        {
            return _commands.ToArray();
        }
    }

    public async Task LoadAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            var loaded = await _jsonStore.ReadOrDefaultAsync(
                _paths.QuickCommandsFilePath,
                static () => new List<QuickCommand>(),
                ct);

            var normalized = NormalizeList(loaded);
            lock (_stateLock)
            {
                _commands = normalized;
            }
        }
        finally
        {
            _ioLock.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task UpsertAsync(QuickCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var normalized = NormalizeCommand(command);

        await _ioLock.WaitAsync(ct);
        try
        {
            var working = CopyCurrentLocked();

            if (normalized.ShortcutSlot is int slot)
            {
                for (var i = 0; i < working.Count; i++)
                {
                    if (working[i].ShortcutSlot == slot
                        && !working[i].Id.Equals(normalized.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        working[i] = working[i] with { ShortcutSlot = null };
                    }
                }
            }

            var existingIndex = working.FindIndex(c => c.Id.Equals(normalized.Id, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0)
            {
                working[existingIndex] = normalized;
            }
            else
            {
                if (normalized.Order <= 0 && working.Count > 0)
                {
                    normalized = normalized with { Order = working.Max(static c => c.Order) + 1 };
                }

                working.Add(normalized);
            }

            working = SortAndReindex(working);
            await _jsonStore.WriteAsync(_paths.QuickCommandsFilePath, working, ct);

            lock (_stateLock)
            {
                _commands = working;
            }
        }
        finally
        {
            _ioLock.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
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
            var removed = working.RemoveAll(c => c.Id.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                changed = true;
                working = SortAndReindex(working);
                await _jsonStore.WriteAsync(_paths.QuickCommandsFilePath, working, ct);
                lock (_stateLock)
                {
                    _commands = working;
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

    public async Task ReorderAsync(IReadOnlyList<string> orderedIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(orderedIds);

        await _ioLock.WaitAsync(ct);
        try
        {
            var working = CopyCurrentLocked();
            var byId = working.ToDictionary(static c => c.Id, StringComparer.OrdinalIgnoreCase);
            var reordered = new List<QuickCommand>(working.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var rawId in orderedIds)
            {
                if (string.IsNullOrWhiteSpace(rawId))
                {
                    continue;
                }

                var key = rawId.Trim();
                if (seen.Add(key) && byId.TryGetValue(key, out var item))
                {
                    reordered.Add(item);
                }
            }

            foreach (var item in working)
            {
                if (seen.Add(item.Id))
                {
                    reordered.Add(item);
                }
            }

            for (var i = 0; i < reordered.Count; i++)
            {
                reordered[i] = reordered[i] with { Order = i };
            }

            await _jsonStore.WriteAsync(_paths.QuickCommandsFilePath, reordered, ct);
            lock (_stateLock)
            {
                _commands = reordered;
            }
        }
        finally
        {
            _ioLock.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task ImportAsync(string filePath, bool merge = true, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var imported = await _jsonStore.ReadOrDefaultAsync(
            filePath,
            static () => new List<QuickCommand>(),
            ct);

        await _ioLock.WaitAsync(ct);
        try
        {
            List<QuickCommand> working;
            if (merge)
            {
                working = CopyCurrentLocked();
                var existingIds = new HashSet<string>(working.Select(static c => c.Id), StringComparer.OrdinalIgnoreCase);
                var usedSlots = new HashSet<int>(
                    working.Where(static c => c.ShortcutSlot.HasValue).Select(static c => c.ShortcutSlot!.Value));
                var nextOrder = working.Count > 0 ? working.Max(static c => c.Order) + 1 : 0;

                foreach (var raw in imported)
                {
                    if (raw is null)
                    {
                        continue;
                    }

                    var item = NormalizeCommand(raw);
                    if (existingIds.Contains(item.Id))
                    {
                        item = item with { Id = Guid.NewGuid().ToString("N") };
                    }

                    existingIds.Add(item.Id);

                    if (item.ShortcutSlot is int slot && !usedSlots.Add(slot))
                    {
                        item = item with { ShortcutSlot = null };
                    }

                    item = item with { Order = nextOrder++ };
                    working.Add(item);
                }
            }
            else
            {
                working = NormalizeList(imported);
            }

            working = SortAndReindex(working);
            await _jsonStore.WriteAsync(_paths.QuickCommandsFilePath, working, ct);
            lock (_stateLock)
            {
                _commands = working;
            }
        }
        finally
        {
            _ioLock.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task ExportAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        List<QuickCommand> snapshot;
        lock (_stateLock)
        {
            snapshot = [.. _commands];
        }

        await _jsonStore.WriteAsync(filePath, snapshot, ct);
    }

    public void Dispose() => _ioLock.Dispose();

    private List<QuickCommand> CopyCurrentLocked()
    {
        lock (_stateLock)
        {
            return [.. _commands];
        }
    }

    private static QuickCommand NormalizeCommand(QuickCommand command)
    {
        var id = string.IsNullOrWhiteSpace(command.Id) ? Guid.NewGuid().ToString("N") : command.Id.Trim();
        var name = string.IsNullOrWhiteSpace(command.Name) ? "Command" : command.Name.Trim();
        var group = string.IsNullOrWhiteSpace(command.GroupName) ? "Default" : command.GroupName.Trim();
        var slot = command.ShortcutSlot is >= 1 and <= 9 ? command.ShortcutSlot : null;
        var checksum = string.IsNullOrWhiteSpace(command.ChecksumProviderId) ? null : command.ChecksumProviderId.Trim();

        return command with
        {
            Id = id,
            Name = name,
            Payload = command.Payload ?? string.Empty,
            GroupName = group,
            ShortcutSlot = slot,
            ChecksumProviderId = checksum,
        };
    }

    private static List<QuickCommand> NormalizeList(IEnumerable<QuickCommand> source)
    {
        var result = new List<QuickCommand>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedSlots = new HashSet<int>();

        foreach (var raw in source)
        {
            if (raw is null)
            {
                continue;
            }

            var item = NormalizeCommand(raw);
            if (!seenIds.Add(item.Id))
            {
                item = item with { Id = Guid.NewGuid().ToString("N") };
                seenIds.Add(item.Id);
            }

            if (item.ShortcutSlot is int slot && !usedSlots.Add(slot))
            {
                item = item with { ShortcutSlot = null };
            }

            result.Add(item);
        }

        return SortAndReindex(result);
    }

    private static List<QuickCommand> SortAndReindex(List<QuickCommand> items)
    {
        var ordered = items
            .OrderBy(static c => c.Order)
            .ThenBy(static c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        for (var i = 0; i < ordered.Count; i++)
        {
            ordered[i] = ordered[i] with { Order = i };
        }

        return ordered;
    }
}
