using System.Text.Json;
using System.Text.Json.Serialization;
using ChingSerials.Core.Storage;

namespace ChingSerials.Core.Forwarding;

/// <summary>
/// Atomic-JSON persistence for <see cref="ForwardRule"/> configuration only (never runtime state),
/// modelled on <see cref="ChingSerials.Core.Automation.AutoReplyRuleStore"/> and
/// <see cref="ChingSerials.Core.Automation.SequenceDefinitionStore"/> (multi-instance safe,
/// corruption tolerant, standalone JSON import/export).
/// </summary>
public sealed class ForwardRuleStore : IForwardRuleStore, IDisposable
{
    private static readonly JsonSerializerOptions _importJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly IStoragePaths _paths;
    private readonly IAtomicJsonStore _jsonStore;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    private ForwardRule[] _rules = [];
    private int _disposed;

    public ForwardRuleStore(IStoragePaths paths, IAtomicJsonStore jsonStore)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(jsonStore);

        _paths = paths;
        _jsonStore = jsonStore;
    }

    public event EventHandler? Changed;

    public IReadOnlyList<ForwardRule> GetAll() => [.. Volatile.Read(ref _rules)];

    public async Task LoadAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            // Copy the corrupt file to the stable ".corrupt" path before AtomicJsonStore moves it
            // to its own timestamped backup, so the documented backup name is always available.
            await BackupCorruptFileIfNeededAsync(_paths.ForwardRulesFilePath, ct).ConfigureAwait(false);

            var loaded = await _jsonStore.ReadOrDefaultAsync(
                _paths.ForwardRulesFilePath,
                static () => new List<ForwardRule>(),
                ct).ConfigureAwait(false);

            Volatile.Write(ref _rules, NormalizeList(loaded));
        }
        finally
        {
            TryReleaseIoLock();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task UpsertAsync(ForwardRule rule, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var normalized = Normalize(rule);

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            var working = CopyCurrent();
            var index = working.FindIndex(item =>
                item.Id.Equals(normalized.Id, StringComparison.OrdinalIgnoreCase));

            if (index >= 0)
            {
                working[index] = normalized;
            }
            else
            {
                working.Add(normalized);
            }

            await PersistAsync(working, ct).ConfigureAwait(false);
        }
        finally
        {
            TryReleaseIoLock();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task DeleteAsync(string ruleId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ruleId))
        {
            return;
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var changed = false;
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            var working = CopyCurrent();
            if (working.RemoveAll(item =>
                item.Id.Equals(ruleId.Trim(), StringComparison.OrdinalIgnoreCase)) > 0)
            {
                await PersistAsync(working, ct).ConfigureAwait(false);
                changed = true;
            }
        }
        finally
        {
            TryReleaseIoLock();
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task ReorderAsync(IReadOnlyList<string> orderedIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(orderedIds);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            var working = CopyCurrent();
            var byId = working.ToDictionary(static item => item.Id, StringComparer.OrdinalIgnoreCase);
            var reordered = new List<ForwardRule>(working.Count);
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

            await PersistAsync(reordered, ct).ConfigureAwait(false);
        }
        finally
        {
            TryReleaseIoLock();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task<int> ImportAsync(string filePath, bool merge = true, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (!File.Exists(filePath))
        {
            throw new StorageException(
                StorageErrorKind.PathNotFound,
                $"Import file not found: {filePath}",
                filePath);
        }

        List<ForwardRule>? parsed;
        try
        {
            var json = await File.ReadAllTextAsync(filePath, ct).ConfigureAwait(false);
            parsed = ParseImportJson(json);
        }
        catch (JsonException ex)
        {
            throw new StorageException(
                StorageErrorKind.InvalidFormat,
                $"Invalid forwarding rules JSON: {ex.Message}",
                filePath,
                ex);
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
            throw new StorageException(
                StorageErrorKind.InvalidFormat,
                "Imported file did not contain a valid forwarding rule array.",
                filePath);
        }

        var imported = NormalizeList(parsed);

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            List<ForwardRule> next;
            if (merge)
            {
                var current = CopyCurrent();
                var existingIds = new HashSet<string>(
                    current.Select(static item => item.Id),
                    StringComparer.OrdinalIgnoreCase);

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
                next = [.. imported];
            }

            await PersistAsync(next, ct).ConfigureAwait(false);
        }
        finally
        {
            TryReleaseIoLock();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return imported.Length;
    }

    public async Task ExportAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var snapshot = CopyCurrent();
        await _jsonStore.WriteAsync(filePath, snapshot, ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _ioLock.Dispose();
        }
    }

    private void TryReleaseIoLock()
    {
        try
        {
            _ioLock.Release();
        }
        catch (ObjectDisposedException)
        {
            // Dispose raced an active operation; lock cleanup has already completed.
        }
    }

    private static List<ForwardRule>? ParseImportJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        if (root.ValueKind == JsonValueKind.Array)
        {
            return root.Deserialize<List<ForwardRule>>(_importJsonOptions);
        }

        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("schemaVersion", out _)
            && root.TryGetProperty("data", out var dataElement)
            && dataElement.ValueKind == JsonValueKind.Array)
        {
            return dataElement.Deserialize<List<ForwardRule>>(_importJsonOptions);
        }

        return null;
    }

    private static async Task BackupCorruptFileIfNeededAsync(string filePath, CancellationToken ct)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return;
            }

            var json = await File.ReadAllTextAsync(filePath, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
            {
                BackupCorruptFile(filePath);
                return;
            }

            try
            {
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;
                List<ForwardRule>? parsed = null;

                if (root.ValueKind == JsonValueKind.Array)
                {
                    parsed = root.Deserialize<List<ForwardRule>>(_importJsonOptions);
                }
                else if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("schemaVersion", out _)
                    && root.TryGetProperty("data", out var dataElement)
                    && dataElement.ValueKind == JsonValueKind.Array)
                {
                    parsed = dataElement.Deserialize<List<ForwardRule>>(_importJsonOptions);
                }

                if (parsed is null)
                {
                    BackupCorruptFile(filePath);
                }
            }
            catch (JsonException)
            {
                BackupCorruptFile(filePath);
            }
        }
        catch (IOException)
        {
            // Best-effort diagnostics: a locked or vanished file is left for AtomicJsonStore.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort diagnostics: unable to read the file, so nothing to back up.
        }
    }

    private static void BackupCorruptFile(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return;
            }

            File.Copy(filePath, $"{filePath}.corrupt", overwrite: true);
        }
        catch (IOException)
        {
            // Best-effort backup; corrupt-file recovery must still load an empty rule set.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort backup; corrupt-file recovery must still load an empty rule set.
        }
    }

    private List<ForwardRule> CopyCurrent()
    {
        var snapshot = Volatile.Read(ref _rules);
        return [.. snapshot];
    }

    private async Task PersistAsync(List<ForwardRule> rules, CancellationToken ct)
    {
        await _jsonStore.WriteAsync(_paths.ForwardRulesFilePath, rules, ct).ConfigureAwait(false);
        Volatile.Write(ref _rules, [.. rules]);
    }

    private static ForwardRule Normalize(ForwardRule rule) =>
        rule with
        {
            Id = string.IsNullOrWhiteSpace(rule.Id) ? Guid.NewGuid().ToString("N") : rule.Id.Trim(),
            Name = rule.Name?.Trim() ?? string.Empty,
            BindHost = string.IsNullOrWhiteSpace(rule.BindHost)
                ? ForwardingLimits.DefaultBindHost
                : rule.BindHost.Trim(),
            RemoteHost = string.IsNullOrWhiteSpace(rule.RemoteHost) ? null : rule.RemoteHost.Trim(),
        };

    private static ForwardRule[] NormalizeList(IEnumerable<ForwardRule> source)
    {
        var result = new List<ForwardRule>();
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

        return [.. result];
    }
}
