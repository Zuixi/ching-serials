using System.Text.Json;
using System.Text.Json.Serialization;
using ChingSerials.Core.Storage;

namespace ChingSerials.Core.Automation;

/// <summary>
/// Atomic-JSON persistence for <see cref="AutoReplyRule"/> items, modelled on
/// <see cref="QuickCommandStore"/> (multi-instance safe, corruption tolerant).
/// </summary>
public sealed class AutoReplyRuleStore : IAutoReplyRuleStore, IDisposable
{
    private const int MaxDelayMs = 60_000;
    private const int MaxCooldownMs = 3_600_000;
    private static readonly JsonSerializerOptions _importJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly IStoragePaths _paths;
    private readonly IAtomicJsonStore _jsonStore;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly Lock _stateLock = new();

    private List<AutoReplyRule> _rules = [];

    public AutoReplyRuleStore(IStoragePaths paths, IAtomicJsonStore jsonStore)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(jsonStore);

        _paths = paths;
        _jsonStore = jsonStore;
    }

    public event EventHandler? Changed;

    public IReadOnlyList<AutoReplyRule> GetAll()
    {
        lock (_stateLock)
        {
            return _rules.ToArray();
        }
    }

    public async Task LoadAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            var loaded = await _jsonStore.ReadOrDefaultAsync(
                _paths.AutoReplyRulesFilePath,
                static () => new List<AutoReplyRule>(),
                ct);

            var normalized = NormalizeList(loaded);
            lock (_stateLock)
            {
                _rules = normalized;
            }
        }
        finally
        {
            _ioLock.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task UpsertAsync(AutoReplyRule rule, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rule);

        var normalized = Normalize(rule);

        await _ioLock.WaitAsync(ct);
        try
        {
            var working = CopyCurrentLocked();
            var existingIndex = working.FindIndex(r => r.Id.Equals(normalized.Id, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0)
            {
                working[existingIndex] = normalized;
            }
            else
            {
                working.Add(normalized);
            }

            await _jsonStore.WriteAsync(_paths.AutoReplyRulesFilePath, working, ct);
            lock (_stateLock)
            {
                _rules = working;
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
            if (working.RemoveAll(r => r.Id.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase)) > 0)
            {
                changed = true;
                await _jsonStore.WriteAsync(_paths.AutoReplyRulesFilePath, working, ct);
                lock (_stateLock)
                {
                    _rules = working;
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
            var byId = working.ToDictionary(static r => r.Id, StringComparer.OrdinalIgnoreCase);
            var reordered = new List<AutoReplyRule>(working.Count);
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

            await _jsonStore.WriteAsync(_paths.AutoReplyRulesFilePath, reordered, ct);
            lock (_stateLock)
            {
                _rules = reordered;
            }
        }
        finally
        {
            _ioLock.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task<int> ImportAsync(string filePath, bool merge = true, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        if (!File.Exists(filePath))
        {
            throw new StorageException(StorageErrorKind.PathNotFound, $"Import file not found: {filePath}", filePath);
        }

        List<AutoReplyRule>? parsed;
        try
        {
            var json = await File.ReadAllTextAsync(filePath, ct);
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("schemaVersion", out _)
                && root.TryGetProperty("data", out var dataElement)
                && dataElement.ValueKind == JsonValueKind.Array)
            {
                parsed = dataElement.Deserialize<List<AutoReplyRule>>(_importJsonOptions);
            }
            else if (root.ValueKind == JsonValueKind.Array)
            {
                parsed = root.Deserialize<List<AutoReplyRule>>(_importJsonOptions);
            }
            else
            {
                parsed = null;
            }
        }
        catch (JsonException ex)
        {
            throw new StorageException(StorageErrorKind.InvalidFormat, $"Invalid auto-reply rules JSON: {ex.Message}", filePath, ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new StorageException(StorageErrorKind.AccessDenied, ex.Message, filePath, ex);
        }
        catch (IOException ex)
        {
            throw new StorageException(StorageErrorKind.IoFailure, ex.Message, filePath, ex);
        }

        if (parsed is null)
        {
            throw new StorageException(StorageErrorKind.InvalidFormat, "Imported file did not contain a valid rules array.", filePath);
        }

        var imported = NormalizeList(parsed);

        await _ioLock.WaitAsync(ct);
        try
        {
            List<AutoReplyRule> next;
            if (merge)
            {
                var current = CopyCurrentLocked();
                var existingIds = new HashSet<string>(current.Select(static r => r.Id), StringComparer.OrdinalIgnoreCase);
                next = [.. current];
                foreach (var rule in imported)
                {
                    var item = rule;
                    if (!existingIds.Add(item.Id))
                    {
                        item = item with { Id = Guid.NewGuid().ToString("N") };
                        existingIds.Add(item.Id);
                    }

                    next.Add(item);
                }
            }
            else
            {
                next = imported;
            }

            await _jsonStore.WriteAsync(_paths.AutoReplyRulesFilePath, next, ct);
            lock (_stateLock)
            {
                _rules = next;
            }
        }
        finally
        {
            _ioLock.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return imported.Count;
    }

    public async Task ExportAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var snapshot = CopyCurrentLocked();
        await _jsonStore.WriteAsync(filePath, snapshot, ct);
    }

    public void Dispose() => _ioLock.Dispose();

    private List<AutoReplyRule> CopyCurrentLocked()
    {
        lock (_stateLock)
        {
            return [.. _rules];
        }
    }

    private static AutoReplyRule Normalize(AutoReplyRule rule)
    {
        var id = string.IsNullOrWhiteSpace(rule.Id) ? Guid.NewGuid().ToString("N") : rule.Id.Trim();
        var name = rule.Name?.Trim() ?? string.Empty;
        var checksum = string.IsNullOrWhiteSpace(rule.ReplyChecksumProviderId)
            ? null
            : rule.ReplyChecksumProviderId.Trim();
        var maxFires = rule.MaxFires is > 0 ? rule.MaxFires : null;

        return rule with
        {
            Id = id,
            Name = name,
            MatchPattern = rule.MatchPattern ?? string.Empty,
            ReplyPayload = rule.ReplyPayload ?? string.Empty,
            ReplyChecksumProviderId = checksum,
            DelayMs = Math.Clamp(rule.DelayMs, 0, MaxDelayMs),
            CooldownMs = Math.Clamp(rule.CooldownMs, 0, MaxCooldownMs),
            MaxFires = maxFires,
        };
    }

    private static List<AutoReplyRule> NormalizeList(IEnumerable<AutoReplyRule> source)
    {
        var result = new List<AutoReplyRule>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in source)
        {
            if (raw is null)
            {
                continue;
            }

            var item = Normalize(raw);
            if (!seenIds.Add(item.Id))
            {
                item = item with { Id = Guid.NewGuid().ToString("N") };
                seenIds.Add(item.Id);
            }

            result.Add(item);
        }

        return result;
    }
}
