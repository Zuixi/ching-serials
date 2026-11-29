using ChingSerials.Core.Automation;
using ChingSerials.Core.Storage;
using Xunit;

namespace ChingSerials.Core.Tests.Automation;

public sealed class SendHistoryStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly StoragePaths _paths;
    private readonly AtomicJsonStore _jsonStore;

    public SendHistoryStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "ChingSerials_SendHistoryTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(Path.Combine(_tempDir, "portable.txt"), string.Empty);
        _paths = new StoragePaths(_tempDir, _tempDir);
        _jsonStore = new AtomicJsonStore();
    }

    [Fact]
    public async Task Record_DeduplicatesPreservesPinAndSortsPinnedFirst()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero));
        using var store = new SendHistoryStore(_paths, _jsonStore, clock);

        await store.RecordAsync(new SendRequest("AT", PayloadFormat.Text, LineEnding: LineEndingKind.CrLf));
        clock.Advance(TimeSpan.FromSeconds(1));
        await store.RecordAsync(new SendRequest("AA 55", PayloadFormat.Hex, LineEnding: LineEndingKind.CrLf, ChecksumProviderId: "crc16-modbus"));
        clock.Advance(TimeSpan.FromSeconds(1));
        await store.RecordAsync(new SendRequest("AT+RST", PayloadFormat.Text, LineEnding: LineEndingKind.Lf));

        var initial = store.GetAll();
        Assert.Equal(3, initial.Count);
        Assert.Equal("AT+RST", initial[0].Payload);
        Assert.Equal("AA 55", initial[1].Payload);
        Assert.Equal(LineEndingKind.None, initial[1].LineEnding);
        Assert.Equal("crc16-modbus", initial[1].ChecksumProviderId);

        // Pin the oldest item ("AT"): it moves to the top.
        var atId = initial[2].Id;
        await store.TogglePinAsync(atId);
        Assert.Equal("AT", store.GetAll()[0].Payload);
        Assert.True(store.GetAll()[0].IsPinned);

        // Recording "AT" again updates LineEnding/timestamp without losing pin or duplicating.
        clock.Advance(TimeSpan.FromSeconds(5));
        await store.RecordAsync(new SendRequest("AT", PayloadFormat.Text, LineEnding: LineEndingKind.Lf));

        var afterReRecord = store.GetAll();
        Assert.Equal(3, afterReRecord.Count);
        Assert.Equal("AT", afterReRecord[0].Payload);
        Assert.True(afterReRecord[0].IsPinned);
        Assert.Equal(LineEndingKind.Lf, afterReRecord[0].LineEnding);
    }

    [Fact]
    public async Task ClearUnpinnedAndCapTrimming_AlwaysPreservePinnedEntries()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero));
        using var store = new SendHistoryStore(_paths, _jsonStore, clock);

        await store.RecordAsync(new SendRequest("PINNED-CMD", PayloadFormat.Text));
        var pinnedId = store.GetAll()[0].Id;
        await store.TogglePinAsync(pinnedId);

        for (var i = 0; i < SendHistoryStore.MaxUnpinnedEntries + 15; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await store.RecordAsync(new SendRequest($"CMD-{i}", PayloadFormat.Text));
        }

        var entries = store.GetAll();
        Assert.Equal(SendHistoryStore.MaxUnpinnedEntries + 1, entries.Count);
        Assert.Equal("PINNED-CMD", entries[0].Payload);
        Assert.True(entries[0].IsPinned);
        Assert.Equal($"CMD-{SendHistoryStore.MaxUnpinnedEntries + 14}", entries[1].Payload);

        await store.ClearUnpinnedAsync();
        var remaining = store.GetAll();
        Assert.Single(remaining);
        Assert.Equal("PINNED-CMD", remaining[0].Payload);

        await store.DeleteAsync(pinnedId);
        Assert.Empty(store.GetAll());
    }

    [Fact]
    public async Task LoadAsync_RoundTripsAcrossInstancesAndIgnoresWhitespaceInput()
    {
        using (var writer = new SendHistoryStore(_paths, _jsonStore))
        {
            await writer.RecordAsync(new SendRequest("   ", PayloadFormat.Text));
            await writer.RecordAsync(new SendRequest("AT+GMR\\r\\n", PayloadFormat.Mixed, LineEnding: LineEndingKind.None));
            await writer.TogglePinAsync(writer.GetAll()[0].Id);
        }

        using var reader = new SendHistoryStore(_paths, _jsonStore);
        await reader.LoadAsync();
        var loaded = reader.GetAll();
        Assert.Single(loaded);
        Assert.Equal("AT+GMR\\r\\n", loaded[0].Payload);
        Assert.Equal(PayloadFormat.Mixed, loaded[0].Format);
        Assert.True(loaded[0].IsPinned);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore transient cleanup failure.
        }
    }

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}
