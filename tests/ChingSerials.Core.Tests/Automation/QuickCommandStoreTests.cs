using ChingSerials.Core.Automation;
using ChingSerials.Core.Storage;
using Xunit;

namespace ChingSerials.Core.Tests.Automation;

public sealed class QuickCommandStoreTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "ChingSerialsTests", Guid.NewGuid().ToString("N"));
    private readonly StoragePaths _paths;
    private readonly AtomicJsonStore _jsonStore = new();

    public QuickCommandStoreTests()
    {
        Directory.CreateDirectory(_tempRoot);
        File.WriteAllText(Path.Combine(_tempRoot, "portable.txt"), string.Empty);
        _paths = new StoragePaths(_tempRoot, _tempRoot);
    }

    [Fact]
    public async Task CrudReorderAndPersistenceRoundTrip_WorkAsExpected()
    {
        var store = new QuickCommandStore(_paths, _jsonStore);
        var changedEvents = 0;
        store.Changed += (_, _) => changedEvents++;

        var cmd1 = new QuickCommand("cmd-1", "Ping", "AT", PayloadFormat.Text, LineEnding: LineEndingKind.CrLf, GroupName: "Modem", ShortcutSlot: 1);
        var cmd2 = new QuickCommand("cmd-2", "Status", "01 03 00 00", PayloadFormat.Hex, ChecksumProviderId: "crc16-modbus", GroupName: "Modbus", ShortcutSlot: 2);

        await store.UpsertAsync(cmd1);
        await store.UpsertAsync(cmd2);

        Assert.Equal(2, store.GetAll().Count);

        await store.ReorderAsync(["cmd-2", "cmd-1"]);
        var reordered = store.GetAll();
        Assert.Equal("cmd-2", reordered[0].Id);
        Assert.Equal("cmd-1", reordered[1].Id);

        // Reload in fresh store instance
        var reloaded = new QuickCommandStore(_paths, _jsonStore);
        await reloaded.LoadAsync();
        Assert.Equal(2, reloaded.GetAll().Count);
        Assert.Equal("cmd-2", reloaded.GetAll()[0].Id);

        await reloaded.DeleteAsync("cmd-2");
        Assert.Single(reloaded.GetAll());
        Assert.Equal("cmd-1", reloaded.GetAll()[0].Id);
        Assert.True(changedEvents >= 3);
    }

    [Fact]
    public async Task UpsertAsync_ReassigningShortcutSlot_ClearsPreviousOwner()
    {
        var store = new QuickCommandStore(_paths, _jsonStore);

        await store.UpsertAsync(new QuickCommand("a", "First", "AT+A", ShortcutSlot: 3));
        await store.UpsertAsync(new QuickCommand("b", "Second", "AT+B", ShortcutSlot: 3));

        var all = store.GetAll();
        var first = Assert.Single(all, static c => c.Id == "a");
        var second = Assert.Single(all, static c => c.Id == "b");

        Assert.Null(first.ShortcutSlot);
        Assert.Equal(3, second.ShortcutSlot);
    }

    [Fact]
    public async Task ExportAndImport_SupportsMergeAndReplaceModes()
    {
        var store = new QuickCommandStore(_paths, _jsonStore);
        await store.UpsertAsync(new QuickCommand("shared-id", "Original", "AT", ShortcutSlot: 1));

        var exportPath = Path.Combine(_tempRoot, "export.json");
        await store.ExportAsync(exportPath);

        // Merge import with colliding ID and colliding ShortcutSlot
        await store.ImportAsync(exportPath, merge: true);
        var merged = store.GetAll();
        Assert.Equal(2, merged.Count);
        Assert.NotEqual(merged[0].Id, merged[1].Id);
        Assert.Equal(1, merged.Count(static c => c.ShortcutSlot == 1));

        // Replace import
        await store.ImportAsync(exportPath, merge: false);
        var replaced = store.GetAll();
        Assert.Single(replaced);
        Assert.Equal("shared-id", replaced[0].Id);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
