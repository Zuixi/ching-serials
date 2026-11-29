using System.Text.Json.Nodes;
using ChingSerials.Core.Storage;

namespace ChingSerials.Core.Automation;

public sealed class QuickCommandStore : IQuickCommandStore, IDisposable
{
    public const string DefaultGroupId = "default";
    public const string DefaultGroupName = "Default";
    public const int CurrentDocumentSchemaVersion = 2;
    public const int MinDelayMs = 0;
    public const int MaxDelayMs = 60_000;
    public const int DefaultGroupDelayMs = 100;

    private readonly IStoragePaths _paths;
    private readonly IAtomicJsonStore _jsonStore;
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private readonly Lock _stateLock = new();

    // Immutable snapshots swapped atomically so GetGroups()/GetAll() are O(1) zero-allocation.
    private QuickCommandGroup[] _groups = [QuickCommandDocumentNormalizer.CreateDefaultGroup()];
    private QuickCommand[] _commands = [];

    public QuickCommandStore(IStoragePaths paths, IAtomicJsonStore jsonStore)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(jsonStore);

        _paths = paths;
        _jsonStore = jsonStore;
    }

    public event EventHandler? Changed;

    public IReadOnlyList<QuickCommandGroup> GetGroups()
    {
        lock (_stateLock)
        {
            return _groups;
        }
    }

    public IReadOnlyList<QuickCommand> GetAll()
    {
        lock (_stateLock)
        {
            return _commands;
        }
    }

    public async Task LoadAsync(CancellationToken ct = default)
    {
        await _ioGate.WaitAsync(ct);
        try
        {
            var node = await _jsonStore.ReadOrDefaultAsync<JsonNode?>(_paths.QuickCommandsFilePath, static () => null, ct);
            var document = QuickCommandDocumentNormalizer.DeserializeNode(node);
            var (groups, commands) = QuickCommandDocumentNormalizer.Normalize(document.Groups, document.Commands);

            lock (_stateLock)
            {
                _groups = groups;
                _commands = commands;
            }
        }
        finally
        {
            _ioGate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task UpsertGroupAsync(QuickCommandGroup group, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(group);

        await _ioGate.WaitAsync(ct);
        try
        {
            var (groups, commands) = CopyCurrentLocked();
            var normalizedId = string.IsNullOrWhiteSpace(group.Id) ? Guid.NewGuid().ToString("N") : group.Id.Trim();
            var normalizedName = string.IsNullOrWhiteSpace(group.Name) ? DefaultGroupName : group.Name.Trim();
            var normalizedDelay = Math.Clamp(group.DefaultDelayMs, MinDelayMs, MaxDelayMs);

            var existingIndex = groups.FindIndex(g => g.Id.Equals(normalizedId, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0)
            {
                var existing = groups[existingIndex];
                groups[existingIndex] = existing with
                {
                    Name = normalizedName,
                    DefaultDelayMs = normalizedDelay,
                    Order = group.Order >= 0 ? group.Order : existing.Order,
                };

                for (var i = 0; i < commands.Count; i++)
                {
                    if (string.Equals(commands[i].GroupId, existing.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        commands[i] = commands[i] with { GroupId = existing.Id, GroupName = normalizedName };
                    }
                }
            }
            else
            {
                groups.Add(new QuickCommandGroup(normalizedId, normalizedName, groups.Count, normalizedDelay));
            }

            var (finalGroups, finalCommands) = QuickCommandDocumentNormalizer.Normalize(groups, commands);
            await PersistLockedAsync(finalGroups, finalCommands, ct);
        }
        finally
        {
            _ioGate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task RenameGroupAsync(string groupId, string newName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);

        var trimmedName = newName.Trim();
        var changed = false;

        await _ioGate.WaitAsync(ct);
        try
        {
            var (groups, commands) = CopyCurrentLocked();
            var index = groups.FindIndex(g => g.Id.Equals(groupId, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                var target = groups[index];
                groups[index] = target with { Name = trimmedName };

                for (var i = 0; i < commands.Count; i++)
                {
                    if (string.Equals(commands[i].GroupId, target.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        commands[i] = commands[i] with { GroupName = trimmedName };
                    }
                }

                var (finalGroups, finalCommands) = QuickCommandDocumentNormalizer.Normalize(groups, commands);
                await PersistLockedAsync(finalGroups, finalCommands, ct);
                changed = true;
            }
        }
        finally
        {
            _ioGate.Release();
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task DeleteGroupAsync(string groupId, bool deleteCommands = false, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);

        var changed = false;

        await _ioGate.WaitAsync(ct);
        try
        {
            var (groups, commands) = CopyCurrentLocked();
            if (groups.Count <= 1)
            {
                return;
            }

            var index = groups.FindIndex(g => g.Id.Equals(groupId, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                return;
            }

            var removed = groups[index];
            groups.RemoveAt(index);

            if (deleteCommands)
            {
                commands.RemoveAll(c => string.Equals(c.GroupId, removed.Id, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                var fallback = groups.FirstOrDefault(g => g.Id.Equals(DefaultGroupId, StringComparison.OrdinalIgnoreCase))
                    ?? groups[0];
                for (var i = 0; i < commands.Count; i++)
                {
                    if (string.Equals(commands[i].GroupId, removed.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        commands[i] = commands[i] with
                        {
                            GroupId = fallback.Id,
                            GroupName = fallback.Name,
                        };
                    }
                }
            }

            var (finalGroups, finalCommands) = QuickCommandDocumentNormalizer.Normalize(groups, commands);
            await PersistLockedAsync(finalGroups, finalCommands, ct);
            changed = true;
        }
        finally
        {
            _ioGate.Release();
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task ReorderGroupsAsync(IReadOnlyList<string> orderedGroupIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(orderedGroupIds);

        await _ioGate.WaitAsync(ct);
        try
        {
            var (groups, commands) = CopyCurrentLocked();
            var byId = groups.ToDictionary(static g => g.Id, StringComparer.OrdinalIgnoreCase);
            var reordered = new List<QuickCommandGroup>(groups.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var id in orderedGroupIds)
            {
                if (!string.IsNullOrWhiteSpace(id) && byId.TryGetValue(id, out var group) && seen.Add(group.Id))
                {
                    reordered.Add(group with { Order = reordered.Count });
                }
            }

            foreach (var group in groups)
            {
                if (seen.Add(group.Id))
                {
                    reordered.Add(group with { Order = reordered.Count });
                }
            }

            var (finalGroups, finalCommands) = QuickCommandDocumentNormalizer.Normalize(reordered, commands);
            await PersistLockedAsync(finalGroups, finalCommands, ct);
        }
        finally
        {
            _ioGate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task UpsertAsync(QuickCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        await _ioGate.WaitAsync(ct);
        try
        {
            var (groups, commands) = CopyCurrentLocked();
            var targetGroup = QuickCommandDocumentNormalizer.ResolveOrCreateGroup(groups, command.GroupId, command.GroupName);
            var normalized = QuickCommandDocumentNormalizer.NormalizeCommand(command, targetGroup);

            var existingIndex = commands.FindIndex(c => c.Id.Equals(normalized.Id, StringComparison.OrdinalIgnoreCase));

            if (normalized.ShortcutSlot is int slot)
            {
                for (var i = 0; i < commands.Count; i++)
                {
                    if (i != existingIndex && commands[i].ShortcutSlot == slot)
                    {
                        commands[i] = commands[i] with { ShortcutSlot = null };
                    }
                }
            }

            if (existingIndex >= 0)
            {
                var preservedOrder = command.Order == 0 ? commands[existingIndex].Order : normalized.Order;
                commands[existingIndex] = normalized with { Order = preservedOrder };
            }
            else
            {
                var nextOrder = command.Order == 0 ? commands.Count : normalized.Order;
                commands.Add(normalized with { Order = nextOrder });
            }

            var (finalGroups, finalCommands) = QuickCommandDocumentNormalizer.Normalize(groups, commands);
            await PersistLockedAsync(finalGroups, finalCommands, ct);
        }
        finally
        {
            _ioGate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        var removed = false;
        await _ioGate.WaitAsync(ct);
        try
        {
            var (groups, commands) = CopyCurrentLocked();
            if (commands.RemoveAll(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                var (finalGroups, finalCommands) = QuickCommandDocumentNormalizer.Normalize(groups, commands);
                await PersistLockedAsync(finalGroups, finalCommands, ct);
                removed = true;
            }
        }
        finally
        {
            _ioGate.Release();
        }

        if (removed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task ReorderAsync(IReadOnlyList<string> orderedIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(orderedIds);

        await _ioGate.WaitAsync(ct);
        try
        {
            var (groups, commands) = CopyCurrentLocked();
            var byId = commands.ToDictionary(static c => c.Id, StringComparer.OrdinalIgnoreCase);
            var reordered = new List<QuickCommand>(commands.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var id in orderedIds)
            {
                if (!string.IsNullOrWhiteSpace(id) && byId.TryGetValue(id, out var cmd) && seen.Add(cmd.Id))
                {
                    reordered.Add(cmd with { Order = reordered.Count });
                }
            }

            foreach (var cmd in commands)
            {
                if (seen.Add(cmd.Id))
                {
                    reordered.Add(cmd with { Order = reordered.Count });
                }
            }

            var (finalGroups, finalCommands) = QuickCommandDocumentNormalizer.Normalize(groups, reordered);
            await PersistLockedAsync(finalGroups, finalCommands, ct);
        }
        finally
        {
            _ioGate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task MoveCommandsToGroupAsync(
        IReadOnlyList<string> commandIds,
        string targetGroupId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(commandIds);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetGroupId);

        if (commandIds.Count == 0)
        {
            return;
        }

        var changed = false;
        await _ioGate.WaitAsync(ct);
        try
        {
            var (groups, commands) = CopyCurrentLocked();
            var targetGroup = groups.FirstOrDefault(g => g.Id.Equals(targetGroupId, StringComparison.OrdinalIgnoreCase));
            if (targetGroup is null)
            {
                return;
            }

            var idSet = new HashSet<string>(
                commandIds.Where(static id => !string.IsNullOrWhiteSpace(id)),
                StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < commands.Count; i++)
            {
                if (idSet.Contains(commands[i].Id)
                    && !string.Equals(commands[i].GroupId, targetGroup.Id, StringComparison.OrdinalIgnoreCase))
                {
                    commands[i] = commands[i] with
                    {
                        GroupId = targetGroup.Id,
                        GroupName = targetGroup.Name,
                    };
                    changed = true;
                }
            }

            if (changed)
            {
                var (finalGroups, finalCommands) = QuickCommandDocumentNormalizer.Normalize(groups, commands);
                await PersistLockedAsync(finalGroups, finalCommands, ct);
            }
        }
        finally
        {
            _ioGate.Release();
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task ImportAsync(string filePath, bool merge = true, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        if (!File.Exists(filePath))
        {
            throw new StorageException(
                StorageErrorKind.PathNotFound,
                $"Quick commands import file '{filePath}' was not found.",
                filePath);
        }

        if (Path.GetExtension(filePath).Equals(".ini", StringComparison.OrdinalIgnoreCase))
        {
            await ImportSscomAsync(filePath, targetGroupName: null, ct);
            return;
        }

        await _ioGate.WaitAsync(ct);
        try
        {
            var node = await _jsonStore.ReadOrDefaultAsync<JsonNode?>(filePath, static () => null, ct);
            var importedDoc = QuickCommandDocumentNormalizer.DeserializeNode(node);
            var (importedGroups, importedCommands) = QuickCommandDocumentNormalizer.Normalize(importedDoc.Groups, importedDoc.Commands);

            QuickCommandGroup[] finalGroups;
            QuickCommand[] finalCommands;

            if (!merge)
            {
                finalGroups = importedGroups;
                finalCommands = importedCommands;
            }
            else
            {
                var (workingGroups, workingCommands) = CopyCurrentLocked();
                var groupIdMap = new Dictionary<string, QuickCommandGroup>(StringComparer.OrdinalIgnoreCase);

                foreach (var importedGroup in importedGroups)
                {
                    var match = workingGroups.FirstOrDefault(g => g.Id.Equals(importedGroup.Id, StringComparison.OrdinalIgnoreCase))
                        ?? workingGroups.FirstOrDefault(g => g.Name.Equals(importedGroup.Name, StringComparison.OrdinalIgnoreCase));

                    if (match is not null)
                    {
                        groupIdMap[importedGroup.Id] = match;
                    }
                    else
                    {
                        var added = importedGroup with { Order = workingGroups.Count };
                        workingGroups.Add(added);
                        groupIdMap[importedGroup.Id] = added;
                    }
                }

                var existingIds = new HashSet<string>(
                    workingCommands.Select(static c => c.Id),
                    StringComparer.OrdinalIgnoreCase);
                var usedSlots = new HashSet<int>(
                    workingCommands.Where(static c => c.ShortcutSlot.HasValue).Select(static c => c.ShortcutSlot!.Value));

                foreach (var item in importedCommands)
                {
                    var resolvedGroup = item.GroupId is not null && groupIdMap.TryGetValue(item.GroupId, out var mapped)
                        ? mapped
                        : QuickCommandDocumentNormalizer.ResolveOrCreateGroup(workingGroups, item.GroupId, item.GroupName);

                    var resolvedId = existingIds.Add(item.Id) ? item.Id : Guid.NewGuid().ToString("N");
                    existingIds.Add(resolvedId);

                    var slot = item.ShortcutSlot;
                    if (slot is int s && !usedSlots.Add(s))
                    {
                        slot = null;
                    }

                    workingCommands.Add(item with
                    {
                        Id = resolvedId,
                        GroupId = resolvedGroup.Id,
                        GroupName = resolvedGroup.Name,
                        Order = workingCommands.Count,
                        ShortcutSlot = slot,
                    });
                }

                (finalGroups, finalCommands) = QuickCommandDocumentNormalizer.Normalize(workingGroups, workingCommands);
            }

            await PersistLockedAsync(finalGroups, finalCommands, ct);
        }
        finally
        {
            _ioGate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task<int> ImportSscomAsync(string filePath, string? targetGroupName = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        if (!File.Exists(filePath))
        {
            throw new StorageException(
                StorageErrorKind.PathNotFound,
                $"SSCOM import file '{filePath}' was not found.",
                filePath);
        }

        var groupName = !string.IsNullOrWhiteSpace(targetGroupName)
            ? targetGroupName.Trim()
            : Path.GetFileNameWithoutExtension(filePath);
        if (string.IsNullOrWhiteSpace(groupName))
        {
            groupName = "SSCOM";
        }

        var tempGroupId = Guid.NewGuid().ToString("N");
        var parsed = await SscomQuickCommandParser.ParseFileAsync(filePath, tempGroupId, groupName, ct);
        if (parsed.Count == 0)
        {
            return 0;
        }

        await _ioGate.WaitAsync(ct);
        try
        {
            var (groups, commands) = CopyCurrentLocked();
            var targetGroup = QuickCommandDocumentNormalizer.ResolveOrCreateGroup(groups, groupId: null, groupName);

            foreach (var item in parsed)
            {
                commands.Add(item with
                {
                    GroupId = targetGroup.Id,
                    GroupName = targetGroup.Name,
                    Order = commands.Count,
                });
            }

            var (finalGroups, finalCommands) = QuickCommandDocumentNormalizer.Normalize(groups, commands);
            await PersistLockedAsync(finalGroups, finalCommands, ct);
        }
        finally
        {
            _ioGate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return parsed.Count;
    }

    public async Task ExportAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        QuickCommandsDocument snapshot;
        lock (_stateLock)
        {
            snapshot = new QuickCommandsDocument(CurrentDocumentSchemaVersion, _groups, _commands);
        }

        await _jsonStore.WriteAsync(filePath, snapshot, ct);
    }

    public async Task ExportGroupAsync(string filePath, string groupId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);

        QuickCommandsDocument snapshot;
        lock (_stateLock)
        {
            var group = Array.Find(_groups, g => g.Id.Equals(groupId, StringComparison.OrdinalIgnoreCase));
            if (group is null)
            {
                snapshot = new QuickCommandsDocument(CurrentDocumentSchemaVersion, [], []);
            }
            else
            {
                var groupCommands = _commands
                    .Where(c => string.Equals(c.GroupId, group.Id, StringComparison.OrdinalIgnoreCase))
                    .Select(static (c, idx) => c with { Order = idx })
                    .ToArray();
                snapshot = new QuickCommandsDocument(
                    CurrentDocumentSchemaVersion,
                    [group with { Order = 0 }],
                    groupCommands);
            }
        }

        await _jsonStore.WriteAsync(filePath, snapshot, ct);
    }

    public void Dispose() => _ioGate.Dispose();

    private async Task PersistLockedAsync(
        QuickCommandGroup[] groups,
        QuickCommand[] commands,
        CancellationToken ct)
    {
        var document = new QuickCommandsDocument(CurrentDocumentSchemaVersion, groups, commands);
        await _jsonStore.WriteAsync(_paths.QuickCommandsFilePath, document, ct);

        lock (_stateLock)
        {
            _groups = groups;
            _commands = commands;
        }
    }

    private (List<QuickCommandGroup> Groups, List<QuickCommand> Commands) CopyCurrentLocked()
    {
        lock (_stateLock)
        {
            return ([.. _groups], [.. _commands]);
        }
    }
}
