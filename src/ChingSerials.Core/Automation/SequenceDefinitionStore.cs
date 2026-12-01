using System.Text.Json;
using System.Text.Json.Serialization;
using ChingSerials.Core.Storage;

namespace ChingSerials.Core.Automation;

/// <summary>
/// Atomic-JSON persistence for <see cref="SequenceDefinition"/> items, modelled on
/// <see cref="QuickCommandStore"/> and <see cref="AutoReplyRuleStore"/> (multi-instance safe,
/// corruption tolerant, standalone JSON import/export).
/// </summary>
public sealed class SequenceDefinitionStore : ISequenceDefinitionStore, IDisposable
{
    private const int MaxLoopCount = 10_000;
    private const int MaxLoopIntervalMs = 3_600_000;
    private const int MinLoopIntervalMs = 10;
    private const int MaxStepDelayMs = 60_000;
    private const int MaxRetries = 10;
    private const int MinExpectationTimeoutMs = 50;
    private const int MaxExpectationTimeoutMs = 60_000;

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

    private List<SequenceDefinition> _sequences = [];

    public SequenceDefinitionStore(IStoragePaths paths, IAtomicJsonStore jsonStore)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(jsonStore);

        _paths = paths;
        _jsonStore = jsonStore;
    }

    public event EventHandler? Changed;

    public IReadOnlyList<SequenceDefinition> GetAll()
    {
        lock (_stateLock)
        {
            return _sequences.ToArray();
        }
    }

    public async Task LoadAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var loaded = await _jsonStore.ReadOrDefaultAsync(
                _paths.SequencesFilePath,
                static () => new List<SequenceDefinition>(),
                ct).ConfigureAwait(false);

            var normalized = NormalizeList(loaded);
            lock (_stateLock)
            {
                _sequences = normalized;
            }
        }
        finally
        {
            _ioLock.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task UpsertAsync(SequenceDefinition sequence, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sequence);

        var normalized = Normalize(sequence);

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var working = CopyCurrentLocked();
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

            await _jsonStore.WriteAsync(_paths.SequencesFilePath, working, ct).ConfigureAwait(false);
            lock (_stateLock)
            {
                _sequences = working;
            }
        }
        finally
        {
            _ioLock.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task DeleteAsync(string sequenceId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sequenceId))
        {
            return;
        }

        var changed = false;
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var working = CopyCurrentLocked();
            if (working.RemoveAll(item =>
                item.Id.Equals(sequenceId.Trim(), StringComparison.OrdinalIgnoreCase)) > 0)
            {
                changed = true;
                await _jsonStore.WriteAsync(_paths.SequencesFilePath, working, ct).ConfigureAwait(false);
                lock (_stateLock)
                {
                    _sequences = working;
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

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var working = CopyCurrentLocked();
            var byId = working.ToDictionary(static item => item.Id, StringComparer.OrdinalIgnoreCase);
            var reordered = new List<SequenceDefinition>(working.Count);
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

            await _jsonStore.WriteAsync(_paths.SequencesFilePath, reordered, ct).ConfigureAwait(false);
            lock (_stateLock)
            {
                _sequences = reordered;
            }
        }
        finally
        {
            _ioLock.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public SequenceDefinition CreateFromQuickCommandGroup(
        QuickCommandGroup group,
        IReadOnlyList<QuickCommand> commands)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(commands);

        var ordered = commands
            .Where(static command => command is not null)
            .OrderBy(static command => command.Order)
            .ToArray();

        var steps = new SequenceStep[ordered.Length];
        for (var i = 0; i < ordered.Length; i++)
        {
            var command = ordered[i];
            steps[i] = new SequenceStep(
                Id: string.IsNullOrWhiteSpace(command.Id) ? Guid.NewGuid().ToString("N") : command.Id,
                Name: command.Name ?? string.Empty,
                Payload: command.Payload ?? string.Empty,
                Format: command.Format,
                Encoding: command.Encoding,
                LineEnding: command.LineEnding,
                ChecksumProviderId: command.ChecksumProviderId,
                Expectation: null,
                DelayAfterMs: Math.Clamp(command.DelayAfterMs ?? group.DefaultDelayMs, 0, MaxStepDelayMs),
                OnFailure: SequenceFailurePolicy.Stop,
                MaxRetries: 0,
                RetryDelayMs: 200,
                IsEnabled: true);
        }

        return Normalize(new SequenceDefinition(
            Id: Guid.NewGuid().ToString("N"),
            Name: group.Name ?? string.Empty,
            Steps: steps,
            LoopCount: 1,
            LoopIntervalMs: 500,
            Order: group.Order));
    }

    public async Task<int> ImportAsync(string filePath, bool merge = true, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        if (!File.Exists(filePath))
        {
            throw new StorageException(StorageErrorKind.PathNotFound, $"Import file not found: {filePath}", filePath);
        }

        List<SequenceDefinition>? parsed;
        try
        {
            var json = await File.ReadAllTextAsync(filePath, ct).ConfigureAwait(false);
            parsed = ParseImportJson(json);
        }
        catch (JsonException ex)
        {
            throw new StorageException(
                StorageErrorKind.InvalidFormat,
                $"Invalid sequence JSON: {ex.Message}",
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
                "Imported file did not contain a valid sequence array.",
                filePath);
        }

        var imported = NormalizeList(parsed);

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<SequenceDefinition> next;
            if (merge)
            {
                var current = CopyCurrentLocked();
                var existingIds = new HashSet<string>(
                    current.Select(static item => item.Id),
                    StringComparer.OrdinalIgnoreCase);

                next = [.. current];
                foreach (var sequence in imported)
                {
                    var item = sequence;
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

            await _jsonStore.WriteAsync(_paths.SequencesFilePath, next, ct).ConfigureAwait(false);
            lock (_stateLock)
            {
                _sequences = next;
            }
        }
        finally
        {
            _ioLock.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return imported.Count;
    }

    public async Task ExportAsync(string filePath, string? sequenceId = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        List<SequenceDefinition> snapshot;
        if (string.IsNullOrWhiteSpace(sequenceId))
        {
            snapshot = CopyCurrentLocked();
        }
        else
        {
            snapshot = CopyCurrentLocked()
                .Where(item => item.Id.Equals(sequenceId.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (snapshot.Count == 0)
            {
                throw new StorageException(
                    StorageErrorKind.PathNotFound,
                    $"Sequence '{sequenceId}' was not found.",
                    filePath);
            }
        }

        await _jsonStore.WriteAsync(filePath, snapshot, ct).ConfigureAwait(false);
    }

    public void Dispose() => _ioLock.Dispose();

    private static List<SequenceDefinition>? ParseImportJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        if (root.ValueKind == JsonValueKind.Array)
        {
            return root.Deserialize<List<SequenceDefinition>>(_importJsonOptions);
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (root.TryGetProperty("schemaVersion", out _) && root.TryGetProperty("data", out var data))
        {
            if (data.ValueKind == JsonValueKind.Array)
            {
                return data.Deserialize<List<SequenceDefinition>>(_importJsonOptions);
            }

            if (data.ValueKind == JsonValueKind.Object)
            {
                var single = data.Deserialize<SequenceDefinition>(_importJsonOptions);
                return single is null ? null : [single];
            }

            return null;
        }

        if (root.TryGetProperty("steps", out _) || root.TryGetProperty("Steps", out _))
        {
            var single = root.Deserialize<SequenceDefinition>(_importJsonOptions);
            return single is null ? null : [single];
        }

        return null;
    }

    private List<SequenceDefinition> CopyCurrentLocked()
    {
        lock (_stateLock)
        {
            return [.. _sequences];
        }
    }

    private static SequenceDefinition Normalize(SequenceDefinition sequence)
    {
        var id = string.IsNullOrWhiteSpace(sequence.Id) ? Guid.NewGuid().ToString("N") : sequence.Id.Trim();
        var name = sequence.Name?.Trim() ?? string.Empty;
        var steps = NormalizeSteps(sequence.Steps);

        return sequence with
        {
            Id = id,
            Name = name,
            Steps = steps,
            LoopCount = Math.Clamp(sequence.LoopCount, 0, MaxLoopCount),
            LoopIntervalMs = Math.Clamp(sequence.LoopIntervalMs, MinLoopIntervalMs, MaxLoopIntervalMs),
        };
    }

    private static SequenceStep[] NormalizeSteps(IReadOnlyList<SequenceStep>? source)
    {
        if (source is null || source.Count == 0)
        {
            return [];
        }

        var result = new List<SequenceStep>(source.Count);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var step in source)
        {
            if (step is null)
            {
                continue;
            }

            var id = string.IsNullOrWhiteSpace(step.Id) ? Guid.NewGuid().ToString("N") : step.Id.Trim();
            if (!seenIds.Add(id))
            {
                id = Guid.NewGuid().ToString("N");
                seenIds.Add(id);
            }

            result.Add(step with
            {
                Id = id,
                Name = step.Name?.Trim() ?? string.Empty,
                Payload = step.Payload ?? string.Empty,
                ChecksumProviderId = string.IsNullOrWhiteSpace(step.ChecksumProviderId)
                    ? null
                    : step.ChecksumProviderId.Trim(),
                Expectation = NormalizeExpectation(step.Expectation),
                DelayAfterMs = Math.Clamp(step.DelayAfterMs, 0, MaxStepDelayMs),
                MaxRetries = Math.Clamp(step.MaxRetries, 0, MaxRetries),
                RetryDelayMs = Math.Clamp(step.RetryDelayMs, 0, MaxStepDelayMs),
            });
        }

        return result.ToArray();
    }

    private static SequenceStepExpectation? NormalizeExpectation(SequenceStepExpectation? expectation) =>
        expectation is null
            ? null
            : expectation with
            {
                MatchPattern = expectation.MatchPattern ?? string.Empty,
                TimeoutMs = Math.Clamp(
                    expectation.TimeoutMs,
                    MinExpectationTimeoutMs,
                    MaxExpectationTimeoutMs),
            };

    private static List<SequenceDefinition> NormalizeList(IEnumerable<SequenceDefinition> source)
    {
        var result = new List<SequenceDefinition>();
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
