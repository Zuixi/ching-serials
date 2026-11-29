using ChingSerials.Core.Automation;
using ChingSerials.Core.Processing;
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

    [Fact]
    public async Task LoadAsync_MigratesLegacyV1ArrayLosslessly()
    {
        var legacyCommands = new List<QuickCommand>
        {
            new("v1-a", "Reset", "AT+RST", PayloadFormat.Text, LineEnding: LineEndingKind.CrLf, GroupName: "AT Set", Order: 0, ShortcutSlot: 1),
            new("v1-b", "Poll", "AA 55", PayloadFormat.Hex, GroupName: "Modbus", Order: 1),
        };
        await _jsonStore.WriteAsync(_paths.QuickCommandsFilePath, legacyCommands);

        var store = new QuickCommandStore(_paths, _jsonStore);
        await store.LoadAsync();

        var groups = store.GetGroups();
        Assert.Contains(groups, static g => g.Name == "Default");
        Assert.Contains(groups, static g => g.Name == "AT Set");
        Assert.Contains(groups, static g => g.Name == "Modbus");

        var commands = store.GetAll();
        Assert.Equal(2, commands.Count);
        var atGroup = Assert.Single(groups, static g => g.Name == "AT Set");
        Assert.Equal(atGroup.Id, commands[0].GroupId);
        Assert.Equal(1, commands[0].ShortcutSlot);
    }

    [Fact]
    public async Task GroupCrud_RenameReorderMoveAndDelete_MaintainConsistency()
    {
        var store = new QuickCommandStore(_paths, _jsonStore);

        await store.UpsertGroupAsync(new QuickCommandGroup("grp-at", "AT Commands", DefaultDelayMs: 250));
        await store.UpsertGroupAsync(new QuickCommandGroup("grp-init", "Init Sequence", DefaultDelayMs: 500));

        await store.UpsertAsync(new QuickCommand("c1", "Ping", "AT", GroupId: "grp-at", GroupName: "AT Commands"));
        await store.UpsertAsync(new QuickCommand("c2", "Hello", @"HI\x0D\x0A", PayloadFormat.Mixed, GroupId: "grp-init", GroupName: "Init Sequence", DelayAfterMs: 300));

        // Rename updates member commands' GroupName
        await store.RenameGroupAsync("grp-at", "Modem AT");
        Assert.Equal("Modem AT", Assert.Single(store.GetAll(), static c => c.Id == "c1").GroupName);

        // Reorder groups
        await store.ReorderGroupsAsync(["grp-init", "grp-at", QuickCommandStore.DefaultGroupId]);
        var orderedGroups = store.GetGroups();
        Assert.Equal("grp-init", orderedGroups[0].Id);
        Assert.Equal("grp-at", orderedGroups[1].Id);

        // Move command to another group
        await store.MoveCommandsToGroupAsync(["c2"], "grp-at");
        Assert.Equal("grp-at", Assert.Single(store.GetAll(), static c => c.Id == "c2").GroupId);

        // Export single group
        var groupExportPath = Path.Combine(_tempRoot, "modem-at.json");
        await store.ExportGroupAsync(groupExportPath, "grp-at");
        Assert.True(File.Exists(groupExportPath));

        // Delete group while moving commands to Default
        await store.DeleteGroupAsync("grp-at", deleteCommands: false);
        Assert.DoesNotContain(store.GetGroups(), static g => g.Id == "grp-at");
        Assert.All(store.GetAll(), static c => Assert.Equal(QuickCommandStore.DefaultGroupId, c.GroupId));

        // Delete remaining non-default group with commands
        await store.UpsertAsync(new QuickCommand("c3", "Temp", "TMP", GroupId: "grp-init"));
        await store.DeleteGroupAsync("grp-init", deleteCommands: true);
        Assert.DoesNotContain(store.GetAll(), static c => c.Id == "c3");

        // Deleting the last remaining group is a no-op
        Assert.Single(store.GetGroups());
        await store.DeleteGroupAsync(store.GetGroups()[0].Id, deleteCommands: true);
        Assert.Single(store.GetGroups());
    }

    [Fact]
    public async Task ImportSscomAsync_ParsesUtf8AndGbkIniFilesIntoGroup()
    {
        var iniPath = Path.Combine(_tempRoot, "modem_sscom.ini");
        var content = """
            [Settings]
            AddCrLf=1
            N1=AT+GMR
            B1=查询版本
            N2=AA 55 01 02
            H2=1
            B2=读取状态
            N3=H,DE AD BE EF
            N4=A,AT+RST
            """;

        var gbkBytes = EncodingRegistry.GetEncoding(TextEncodingKind.Gbk).GetBytes(content);
        await File.WriteAllBytesAsync(iniPath, gbkBytes);

        var store = new QuickCommandStore(_paths, _jsonStore);
        var importedCount = await store.ImportSscomAsync(iniPath);

        Assert.Equal(4, importedCount);
        var group = Assert.Single(store.GetGroups(), static g => g.Name == "modem_sscom");
        var items = store.GetAll().Where(c => c.GroupId == group.Id).ToList();
        Assert.Equal(4, items.Count);

        Assert.Equal("查询版本", items[0].Name);
        Assert.Equal("AT+GMR", items[0].Payload);
        Assert.Equal(PayloadFormat.Text, items[0].Format);
        Assert.Equal(LineEndingKind.CrLf, items[0].LineEnding);

        Assert.Equal("读取状态", items[1].Name);
        Assert.Equal("AA 55 01 02", items[1].Payload);
        Assert.Equal(PayloadFormat.Hex, items[1].Format);
        Assert.Equal(LineEndingKind.None, items[1].LineEnding);

        Assert.Equal("DE AD BE EF", items[2].Payload);
        Assert.Equal(PayloadFormat.Hex, items[2].Format);

        Assert.Equal("AT+RST", items[3].Payload);
        Assert.Equal(PayloadFormat.Text, items[3].Format);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
