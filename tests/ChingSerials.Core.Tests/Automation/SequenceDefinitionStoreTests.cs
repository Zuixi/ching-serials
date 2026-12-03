using System.Collections.Concurrent;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using Xunit;

namespace ChingSerials.Core.Tests.Automation;

public sealed class SequenceDefinitionStoreTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "ChingSerialsTests", Guid.NewGuid().ToString("N"));
    private readonly StoragePaths _paths;
    private readonly AtomicJsonStore _jsonStore = new();

    public SequenceDefinitionStoreTests()
    {
        Directory.CreateDirectory(_tempRoot);
        File.WriteAllText(Path.Combine(_tempRoot, "portable.txt"), string.Empty);
        _paths = new StoragePaths(_tempRoot, _tempRoot);
    }

    private static SequenceStep Step(string id, string payload, int delayAfterMs = 0) =>
        new(
            Id: id,
            Name: id,
            Payload: payload,
            LineEnding: LineEndingKind.None,
            DelayAfterMs: delayAfterMs);

    [Fact]
    public async Task CrudReorderAndPersistenceRoundTrip_WorkAsExpected()
    {
        var store = new SequenceDefinitionStore(_paths, _jsonStore);
        var changed = 0;
        store.Changed += (_, _) => changed++;

        var first = new SequenceDefinition("seq-1", "First", [Step("s1", "AT")]);
        var second = new SequenceDefinition("seq-2", "Second", [Step("s1", "AT+2")], LoopCount: 2);

        await store.UpsertAsync(first);
        await store.UpsertAsync(second);
        Assert.Equal(2, store.GetAll().Count);

        await store.ReorderAsync(["seq-2", "seq-1"]);
        Assert.Equal("seq-2", store.GetAll()[0].Id);

        var reloaded = new SequenceDefinitionStore(_paths, _jsonStore);
        await reloaded.LoadAsync();
        Assert.Equal(2, reloaded.GetAll().Count);
        Assert.Equal("seq-2", reloaded.GetAll()[0].Id);
        Assert.Equal("AT+2", reloaded.GetAll()[0].Steps[0].Payload);

        await reloaded.DeleteAsync("seq-2");
        Assert.Single(reloaded.GetAll());
        Assert.True(changed >= 3);
    }

    [Fact]
    public async Task ReorderAsync_AssignsSequentialOrderAndPersists()
    {
        var store = new SequenceDefinitionStore(_paths, _jsonStore);
        await store.UpsertAsync(new SequenceDefinition("seq-1", "First", [Step("s1", "AT")], Order: 9));
        await store.UpsertAsync(new SequenceDefinition("seq-2", "Second", [Step("s1", "AT+2")], Order: 2));

        await store.ReorderAsync(["seq-2", "seq-1"]);

        var reordered = store.GetAll();
        Assert.Equal(["seq-2", "seq-1"], reordered.Select(static item => item.Id));
        Assert.Equal([0, 1], reordered.Select(static item => item.Order));

        var reloaded = new SequenceDefinitionStore(_paths, _jsonStore);
        await reloaded.LoadAsync();
        Assert.Equal([0, 1], reloaded.GetAll().Select(static item => item.Order));
    }

    [Fact]
    public async Task MissingFile_LoadsEmpty()
    {
        var store = new SequenceDefinitionStore(_paths, _jsonStore);
        await store.LoadAsync();
        Assert.Empty(store.GetAll());
    }

    [Fact]
    public async Task CorruptJson_FallsBackToEmptyWithoutCrashing()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.SequencesFilePath)!);
        await File.WriteAllTextAsync(_paths.SequencesFilePath, "{ not valid json !!!");

        var store = new SequenceDefinitionStore(_paths, _jsonStore);
        await store.LoadAsync();
        Assert.Empty(store.GetAll());
    }

    [Fact]
    public async Task Upsert_BlankIdGeneratesIdAndNormalizesBounds()
    {
        var store = new SequenceDefinitionStore(_paths, _jsonStore);
        await store.UpsertAsync(new SequenceDefinition(
            "  ",
            " Normalized ",
            [Step(" ", "AT")],
            LoopCount: 99_999,
            LoopIntervalMs: 1));

        var stored = Assert.Single(store.GetAll());
        Assert.False(string.IsNullOrWhiteSpace(stored.Id));
        Assert.Equal("Normalized", stored.Name);
        Assert.InRange(stored.LoopCount, 0, 10_000);
        Assert.Equal(10, stored.LoopIntervalMs);
        Assert.False(string.IsNullOrWhiteSpace(stored.Steps[0].Id));
    }

    [Fact]
    public async Task ExportAndImport_MergeReplaceAndSingleExport_WorkAsExpected()
    {
        using var source = new SequenceDefinitionStore(_paths, _jsonStore);
        await source.UpsertAsync(new SequenceDefinition("seq-1", "First", [Step("s1", "AT")]));
        await source.UpsertAsync(new SequenceDefinition("seq-2", "Second", [Step("s2", "AT+2")]));

        var exportPath = Path.Combine(_tempRoot, "exported-sequences.json");
        await source.ExportAsync(exportPath);
        Assert.True(File.Exists(exportPath));

        var merged = await source.ImportAsync(exportPath, merge: true);
        Assert.Equal(2, merged);
        Assert.Equal(4, source.GetAll().Count);

        var replaced = await source.ImportAsync(exportPath, merge: false);
        Assert.Equal(2, replaced);
        Assert.Equal(2, source.GetAll().Count);

        var singlePath = Path.Combine(_tempRoot, "single-sequence.json");
        await source.ExportAsync(singlePath, "seq-1");
        var singleStore = new SequenceDefinitionStore(
            new StoragePaths(_tempRoot, _tempRoot),
            _jsonStore);
        Assert.Equal(1, await singleStore.ImportAsync(singlePath, merge: false));
        Assert.Equal("seq-1", Assert.Single(singleStore.GetAll()).Id);
    }

    [Fact]
    public async Task Import_MalformedJson_ThrowsInvalidFormatWithoutTouchingState()
    {
        var store = new SequenceDefinitionStore(_paths, _jsonStore);
        await store.UpsertAsync(new SequenceDefinition("seq-1", "First", [Step("s1", "AT")]));

        var badPath = Path.Combine(_tempRoot, "bad.json");
        await File.WriteAllTextAsync(badPath, "{ broken json");

        var ex = await Assert.ThrowsAsync<StorageException>(() => store.ImportAsync(badPath));
        Assert.Equal(StorageErrorKind.InvalidFormat, ex.Kind);
        Assert.Single(store.GetAll());
    }

    [Fact]
    public void CreateFromQuickCommandGroup_MapsCommandsInOrder()
    {
        var store = new SequenceDefinitionStore(_paths, _jsonStore);
        var group = new QuickCommandGroup("g-1", "Bring-up", Order: 3, DefaultDelayMs: 250);
        var commands = new List<QuickCommand>
        {
            new("c-2", "Second", "AA 55", PayloadFormat.Hex, Order: 2),
            new("c-1", "First", "AT", PayloadFormat.Text, LineEnding: LineEndingKind.CrLf, Order: 1, DelayAfterMs: 500),
        };

        var sequence = store.CreateFromQuickCommandGroup(group, commands);

        Assert.Equal("Bring-up", sequence.Name);
        Assert.Equal(3, sequence.Order);
        Assert.Equal(1, sequence.LoopCount);
        Assert.Equal(2, sequence.Steps.Count);
        Assert.Equal("c-1", sequence.Steps[0].Id);
        Assert.Equal("AT", sequence.Steps[0].Payload);
        Assert.Equal(LineEndingKind.CrLf, sequence.Steps[0].LineEnding);
        Assert.Equal(500, sequence.Steps[0].DelayAfterMs);
        Assert.Equal("c-2", sequence.Steps[1].Id);
        Assert.Equal(PayloadFormat.Hex, sequence.Steps[1].Format);
        Assert.Equal(250, sequence.Steps[1].DelayAfterMs);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}

/// <summary>
/// Shared zero-hardware doubles for the interactive sequence runner tests. Kept in this owned
/// test file so each test source stays within the 700-line budget.
/// </summary>

internal sealed class FakeSession : IPortSession
{
    private readonly ConcurrentQueue<SendRequest> _sent = new();

    public Func<SendRequest, Task>? SendHandler { get; set; }

    public SendRequest[] Sent => _sent.ToArray();

    public SessionState State { get; private set; } = SessionState.Connected;

    public PortDescriptor? CurrentPort => null;

    public SerialConfig CurrentConfig => new();

    public FramingOptions FramingOptions => new();

    public PinSignals CurrentPins => new();

    public IRawFrameStore Frames => throw new NotSupportedException();

    public TrafficSnapshot Traffic => throw new NotSupportedException();

    public bool AutoReconnectEnabled { get; set; }

    public Func<PortDescriptor, bool>? ReconnectPortClaimer { get; set; }

    public event EventHandler<SessionStateChangedEventArgs>? StateChanged;

    public event EventHandler<SessionErrorEventArgs>? ErrorOccurred { add { } remove { } }

    public event EventHandler<PinSignals>? PinChanged { add { } remove { } }

    public void SetState(SessionState next)
    {
        var previous = State;
        State = next;
        StateChanged?.Invoke(this, new SessionStateChangedEventArgs(previous, next, null));
    }

    public Task ConnectAsync(PortDescriptor port, SerialConfig config, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task DisconnectAsync(CancellationToken ct = default)
    {
        SetState(SessionState.Disconnected);
        return Task.CompletedTask;
    }

    public async Task SendAsync(SendRequest request, CancellationToken ct = default)
    {
        _sent.Enqueue(request);
        if (SendHandler is not null)
        {
            await SendHandler(request).ConfigureAwait(false);
        }
    }

    public async Task<SendOutcome> SendWithResultAsync(SendRequest request, CancellationToken ct = default)
    {
        await SendAsync(request, ct).ConfigureAwait(false);
        return new SendOutcome(_sent.Count, request.RawInput.Length);
    }

    public Task<SendOutcome> SendRawWithResultAsync(
        ReadOnlyMemory<byte> payload,
        FrameOrigin origin = FrameOrigin.User,
        CancellationToken ct = default) =>
        Task.FromResult(new SendOutcome(0, payload.Length));

    public void AppendMarker(string markerText, FrameOrigin origin = FrameOrigin.Unknown)
    {
    }

    public Task SendRawAsync(ReadOnlyMemory<byte> payload, CancellationToken ct = default) => Task.CompletedTask;

    public void UpdateFraming(FramingOptions options, ReceiveViewMode activeViewMode)
    {
    }

    public void SetDtr(bool enabled)
    {
    }

    public void SetRts(bool enabled)
    {
    }

    public Task SendBreakAsync(int durationMs = 250, CancellationToken ct = default) => Task.CompletedTask;

    public void ClearFrames()
    {
    }

    public void ResetCounters()
    {
    }

    public void AttachTap(ISessionTap tap)
    {
    }

    public void DetachTap(string tapId)
    {
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Deterministic <see cref="TimeProvider"/> for zero-sleep timeout/retry/loop tests.</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    public override long GetTimestamp()
    {
        lock (_gate)
        {
            return _now.Ticks;
        }
    }

    public void Advance(TimeSpan delta)
    {
        List<(TimerCallback Callback, object? State)>? due = null;
        lock (_gate)
        {
            _now += delta;
            foreach (var timer in _timers)
            {
                if (timer.TryTake(_now.Ticks, out var callback, out var state))
                {
                    (due ??= []).Add((callback, state));
                }
            }
        }

        if (due is null)
        {
            return;
        }

        foreach (var (callback, state) in due)
        {
            callback(state);
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        lock (_gate)
        {
            _timers.Add(timer);
        }

        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback onTick, object? tickState) : ITimer
    {
        private bool _armed;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._gate)
            {
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    _armed = false;
                    return true;
                }

                PeriodTicks = period > TimeSpan.Zero && period != Timeout.InfiniteTimeSpan ? period.Ticks : 0;
                DueAtTicks = owner._now.Ticks + dueTime.Ticks;
                _armed = true;
                return true;
            }
        }

        public bool TryTake(long nowTicks, out TimerCallback callback, out object? state)
        {
            callback = onTick;
            state = tickState;
            if (!_armed || DueAtTicks > nowTicks)
            {
                return false;
            }

            _armed = PeriodTicks > 0;
            if (_armed)
            {
                DueAtTicks = nowTicks + PeriodTicks;
            }

            return true;
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                _armed = false;
                owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        private long DueAtTicks { get; set; }

        private long PeriodTicks { get; set; }
    }
}
