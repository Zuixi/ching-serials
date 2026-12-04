using System.Text.Json;
using ChingSerials.Core.Forwarding;
using ChingSerials.Core.Storage;
using Xunit;

namespace ChingSerials.Core.Tests.Forwarding;

public sealed class ForwardRuleStoreTests : IDisposable
{
    private static readonly JsonSerializerOptions _serializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly string _tempRoot =
        Path.Combine(Path.GetTempPath(), "ChingSerialsTests", Guid.NewGuid().ToString("N"));

    private readonly StoragePaths _paths;
    private readonly AtomicJsonStore _jsonStore = new();

    public ForwardRuleStoreTests()
    {
        Directory.CreateDirectory(_tempRoot);
        File.WriteAllText(Path.Combine(_tempRoot, "portable.txt"), string.Empty);
        _paths = new StoragePaths(_tempRoot, _tempRoot);
    }

    private static ForwardRule TcpRule(string id, string name, int order = 0) =>
        new(
            Id: id,
            Name: name,
            Mode: ForwardMode.TcpServer,
            BindHost: "127.0.0.1",
            ListenPort: 7000,
            MaxClients: 4,
            Order: order);

    [Fact]
    public void StoragePaths_ExposeForwardRulesFilePath()
    {
        Assert.Equal(
            Path.Combine(_paths.DataDirectory, "forward-rules.json"),
            _paths.ForwardRulesFilePath);
    }

    [Fact]
    public async Task CrudReorderAndPersistence_RoundTripsConfigurationOnly()
    {
        using var store = new ForwardRuleStore(_paths, _jsonStore);
        var changed = 0;
        store.Changed += (_, _) => changed++;

        var first = new ForwardRule(
            Id: "rule-1",
            Name: "Observer",
            Mode: ForwardMode.TcpServer,
            Direction: ForwardDirection.Bidirectional,
            BindHost: "0.0.0.0",
            ListenPort: 0,
            MaxClients: 16,
            MirrorLocalTx: false,
            Order: 5);
        var second = new ForwardRule(
            Id: "rule-2",
            Name: "Collector",
            Mode: ForwardMode.TcpClient,
            RemoteHost: "collector.example.com",
            RemotePort: 9000,
            Order: 1);

        await store.UpsertAsync(first);
        await store.UpsertAsync(second);

        Assert.Equal(2, store.GetAll().Count);
        Assert.Equal(2, changed);

        await store.ReorderAsync(["rule-2", "rule-1"]);
        Assert.Equal(["rule-2", "rule-1"], store.GetAll().Select(static item => item.Id));
        Assert.Equal([0, 1], store.GetAll().Select(static item => item.Order));
        Assert.Equal(3, changed);

        using var reloaded = new ForwardRuleStore(_paths, _jsonStore);
        var reloadedChanges = 0;
        reloaded.Changed += (_, _) => reloadedChanges++;
        await reloaded.LoadAsync();

        var loaded = reloaded.GetAll();
        Assert.Equal(2, loaded.Count);
        Assert.Equal(1, reloadedChanges);

        var observer = Assert.Single(loaded, static item => item.Id == "rule-1");
        Assert.Equal("Observer", observer.Name);
        Assert.Equal(ForwardMode.TcpServer, observer.Mode);
        Assert.Equal(ForwardDirection.Bidirectional, observer.Direction);
        Assert.Equal("0.0.0.0", observer.BindHost);
        Assert.Equal(16, observer.MaxClients);
        Assert.Equal(0, observer.ListenPort);

        var collector = Assert.Single(loaded, static item => item.Id == "rule-2");
        Assert.Equal(ForwardMode.TcpClient, collector.Mode);
        Assert.Equal("collector.example.com", collector.RemoteHost);
        Assert.Equal(9000, collector.RemotePort);

        await reloaded.DeleteAsync("rule-2");
        Assert.Single(reloaded.GetAll());
        Assert.Equal(2, reloadedChanges);

        var json = await File.ReadAllTextAsync(_paths.ForwardRulesFilePath);
        Assert.DoesNotContain("\"state\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"boundPort\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"activeClients\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"droppedOutbound\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"lastErrorKey\"", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MissingFile_LoadsEmptyAndFiresChangedOnce()
    {
        using var store = new ForwardRuleStore(_paths, _jsonStore);
        var changed = 0;
        store.Changed += (_, _) => changed++;

        await store.LoadAsync();

        Assert.Empty(store.GetAll());
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task CorruptJson_LoadsEmptyAndBacksUpCorruptFile()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.ForwardRulesFilePath)!);
        await File.WriteAllTextAsync(_paths.ForwardRulesFilePath, "{ not valid json !!!");

        using var store = new ForwardRuleStore(_paths, _jsonStore);
        await store.LoadAsync();

        Assert.Empty(store.GetAll());
        Assert.True(File.Exists($"{_paths.ForwardRulesFilePath}.corrupt"));
        Assert.Contains(
            "not valid json",
            await File.ReadAllTextAsync($"{_paths.ForwardRulesFilePath}.corrupt"));
    }

    [Fact]
    public async Task WrongShapeJson_LoadsEmptyAndBacksUpCorruptFile()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.ForwardRulesFilePath)!);
        await File.WriteAllTextAsync(_paths.ForwardRulesFilePath, "[1, 2, 3]");

        using var store = new ForwardRuleStore(_paths, _jsonStore);
        await store.LoadAsync();

        Assert.Empty(store.GetAll());
        Assert.True(File.Exists($"{_paths.ForwardRulesFilePath}.corrupt"));
        Assert.Contains(
            "[1, 2, 3]",
            await File.ReadAllTextAsync($"{_paths.ForwardRulesFilePath}.corrupt"));
    }

    [Fact]
    public async Task Upsert_BlankIdGeneratesIdAndNormalizesName()
    {
        using var store = new ForwardRuleStore(_paths, _jsonStore);

        await store.UpsertAsync(new ForwardRule(
            Id: "   ",
            Name: "  Normalized  ",
            BindHost: "  ",
            RemoteHost: "  "));

        var stored = Assert.Single(store.GetAll());
        Assert.False(string.IsNullOrWhiteSpace(stored.Id));
        Assert.Equal("Normalized", stored.Name);
        Assert.Equal(ForwardingLimits.DefaultBindHost, stored.BindHost);
        Assert.Null(stored.RemoteHost);
    }

    [Fact]
    public async Task Upsert_SameId_ReplacesInsteadOfDuplicating()
    {
        using var store = new ForwardRuleStore(_paths, _jsonStore);

        await store.UpsertAsync(TcpRule("rule-1", "Old"));
        await store.UpsertAsync(TcpRule("rule-1", "New"));

        var stored = Assert.Single(store.GetAll());
        Assert.Equal("New", stored.Name);
    }

    [Fact]
    public async Task ExportAndImport_MergeReplaceAndExportRoundTrip()
    {
        using var source = new ForwardRuleStore(_paths, _jsonStore);
        await source.UpsertAsync(TcpRule("rule-1", "First"));
        await source.UpsertAsync(TcpRule("rule-2", "Second"));

        var exportPath = Path.Combine(_tempRoot, "exported-rules.json");
        await source.ExportAsync(exportPath);
        Assert.True(File.Exists(exportPath));

        var merged = await source.ImportAsync(exportPath, merge: true);
        Assert.Equal(2, merged);
        Assert.Equal(4, source.GetAll().Count);
        Assert.Equal(4, source.GetAll().Select(static rule => rule.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        var replaced = await source.ImportAsync(exportPath, merge: false);
        Assert.Equal(2, replaced);
        Assert.Equal(2, source.GetAll().Count);
    }

    [Fact]
    public async Task Import_MalformedJson_ThrowsInvalidFormatWithoutTouchingState()
    {
        using var store = new ForwardRuleStore(_paths, _jsonStore);
        await store.UpsertAsync(TcpRule("rule-1", "Keep me"));

        var badPath = Path.Combine(_tempRoot, "bad-rules.json");
        await File.WriteAllTextAsync(badPath, "{ broken json");

        var exception = await Assert.ThrowsAsync<StorageException>(
            () => store.ImportAsync(badPath));
        Assert.Equal(StorageErrorKind.InvalidFormat, exception.Kind);
        Assert.Single(store.GetAll());
    }

    [Fact]
    public async Task Import_MissingFile_ThrowsPathNotFound()
    {
        using var store = new ForwardRuleStore(_paths, _jsonStore);

        var exception = await Assert.ThrowsAsync<StorageException>(
            () => store.ImportAsync(Path.Combine(_tempRoot, "does-not-exist.json")));

        Assert.Equal(StorageErrorKind.PathNotFound, exception.Kind);
    }

    [Fact]
    public async Task Delete_UnknownOrBlankId_DoesNotFireChanged()
    {
        using var store = new ForwardRuleStore(_paths, _jsonStore);
        await store.UpsertAsync(TcpRule("rule-1", "First"));

        var changed = 0;
        store.Changed += (_, _) => changed++;

        await store.DeleteAsync("missing");
        await store.DeleteAsync("   ");

        Assert.Equal(0, changed);
        Assert.Single(store.GetAll());
    }

    [Fact]
    public async Task Load_DuplicateIdsInFile_AreReassigned()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.ForwardRulesFilePath)!);
        var rules = new[]
        {
            TcpRule("dup", "First"),
            TcpRule("dup", "Second"),
        };

        var envelope = JsonSerializer.Serialize(
            new Dictionary<string, object> { ["schemaVersion"] = 1, ["data"] = rules },
            _serializerOptions);
        await File.WriteAllTextAsync(_paths.ForwardRulesFilePath, envelope);

        using var store = new ForwardRuleStore(_paths, _jsonStore);
        await store.LoadAsync();

        Assert.Equal(2, store.GetAll().Count);
        Assert.Equal(
            2,
            store.GetAll().Select(static rule => rule.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
