using ChingSerials.Core.Automation;
using ChingSerials.Core.Storage;
using Xunit;

namespace ChingSerials.Core.Tests.Automation;

public sealed class AutoReplyRuleStoreTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "ChingSerialsTests", Guid.NewGuid().ToString("N"));
    private readonly StoragePaths _paths;
    private readonly AtomicJsonStore _jsonStore = new();

    public AutoReplyRuleStoreTests()
    {
        Directory.CreateDirectory(_tempRoot);
        File.WriteAllText(Path.Combine(_tempRoot, "portable.txt"), string.Empty);
        _paths = new StoragePaths(_tempRoot, _tempRoot);
    }

    [Fact]
    public async Task CrudReorderAndPersistenceRoundTrip_WorkAsExpected()
    {
        var store = new AutoReplyRuleStore(_paths, _jsonStore);
        var changed = 0;
        store.Changed += (_, _) => changed++;

        var ping = new AutoReplyRule("r-1", "Ping", "PING", ReplyPayload: "PONG");
        var status = new AutoReplyRule("r-2", "Status", "^STAT", AutoReplyMatchMode.Regex, ReplyPayload: "OK");

        await store.UpsertAsync(ping);
        await store.UpsertAsync(status);
        Assert.Equal(2, store.GetAll().Count);

        await store.ReorderAsync(["r-2", "r-1"]);
        Assert.Equal("r-2", store.GetAll()[0].Id);

        var reloaded = new AutoReplyRuleStore(_paths, _jsonStore);
        await reloaded.LoadAsync();
        Assert.Equal(2, reloaded.GetAll().Count);
        Assert.Equal("r-2", reloaded.GetAll()[0].Id);
        Assert.Equal("PONG", reloaded.GetAll()[1].ReplyPayload);

        await reloaded.DeleteAsync("r-2");
        Assert.Single(reloaded.GetAll());
        Assert.True(changed >= 3);
    }

    [Fact]
    public async Task MissingFile_LoadsEmpty()
    {
        var store = new AutoReplyRuleStore(_paths, _jsonStore);
        await store.LoadAsync();
        Assert.Empty(store.GetAll());
    }

    [Fact]
    public async Task Upsert_ReplacesByIdAndNormalizesDefaults()
    {
        var store = new AutoReplyRuleStore(_paths, _jsonStore);
        await store.UpsertAsync(new AutoReplyRule("r-1", "First", "A", ReplyPayload: "1"));

        // Blank name stays empty (UI falls back cleanly per locale), negative timings clamp, zero MaxFires becomes null.
        await store.UpsertAsync(new AutoReplyRule(
            "r-1", "   ", "B", ReplyPayload: "2",
            DelayMs: -5, CooldownMs: -1, MaxFires: 0));

        var stored = Assert.Single(store.GetAll());
        Assert.Equal("r-1", stored.Id);
        Assert.Equal("B", stored.MatchPattern);
        Assert.Equal(string.Empty, stored.Name);
        Assert.Equal(0, stored.DelayMs);
        Assert.Equal(0, stored.CooldownMs);
        Assert.Null(stored.MaxFires);
    }

    [Fact]
    public async Task Upsert_BlankId_GeneratesNonEmptyId()
    {
        var store = new AutoReplyRuleStore(_paths, _jsonStore);
        await store.UpsertAsync(new AutoReplyRule("  ", "Auto", "PING", ReplyPayload: "PONG"));

        var stored = Assert.Single(store.GetAll());
        Assert.False(string.IsNullOrWhiteSpace(stored.Id));
        Assert.Equal("Auto", stored.Name);
    }

    [Fact]
    public async Task CorruptJson_FallsBackToEmptyWithoutCrashing()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.AutoReplyRulesFilePath)!);
        await File.WriteAllTextAsync(_paths.AutoReplyRulesFilePath, "{ not valid json !!!");

        var store = new AutoReplyRuleStore(_paths, _jsonStore);
        await store.LoadAsync();
        Assert.Empty(store.GetAll());
    }

    [Fact]
    public async Task ExportAndImport_MergeAndReplaceAndInvalidFormat_WorkAsExpected()
    {
        using var source = new AutoReplyRuleStore(_paths, _jsonStore);
        await source.UpsertAsync(new AutoReplyRule("r-1", "Ping", "PING", ReplyPayload: "PONG"));
        await source.UpsertAsync(new AutoReplyRule("r-2", "Hello", "HELLO", ReplyPayload: "WORLD"));

        var exportPath = Path.Combine(_tempRoot, "exported-rules.json");
        await source.ExportAsync(exportPath);
        Assert.True(File.Exists(exportPath));

        // Merge into a store that already has a colliding ID "r-1".
        var merged = await source.ImportAsync(exportPath, merge: true);
        Assert.Equal(2, merged);
        var all = source.GetAll();
        Assert.Equal(4, all.Count);
        Assert.Equal(4, all.Select(static r => r.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        // Replace mode overwrites current rules.
        var replaced = await source.ImportAsync(exportPath, merge: false);
        Assert.Equal(2, replaced);
        Assert.Equal(2, source.GetAll().Count);

        // Malformed JSON throws StorageException(InvalidFormat) without touching existing rules.
        var badPath = Path.Combine(_tempRoot, "bad.json");
        await File.WriteAllTextAsync(badPath, "{ broken json");
        var ex = await Assert.ThrowsAsync<StorageException>(() => source.ImportAsync(badPath));
        Assert.Equal(StorageErrorKind.InvalidFormat, ex.Kind);
        Assert.Equal(2, source.GetAll().Count);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
