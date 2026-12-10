using System.Threading.Channels;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using ChingSerials.Mcp.Protocol;
using Xunit;

namespace ChingSerials.Mcp.Tests;

public sealed class McpSettingsWatcherTests
{
    [Fact]
    public async Task RepeatedStartStop_WhileTheDirectoryIsMissing_DoesNotThrow()
    {
        using var fixture = new TempStorageFixture();
        var missingDataDirectory = Path.Combine(fixture.Root, "race-directory");
        var paths = new StoragePaths(missingDataDirectory, missingDataDirectory);
        using var store = new McpSettingsStore(paths, new AtomicJsonStore());

        var watcher = new McpSettingsWatcher(
            paths.McpSettingsFilePath,
            store,
            TimeSpan.FromMilliseconds(25));

        for (var i = 0; i < 10; i++)
        {
            watcher.Start();
            watcher.Stop();
        }

        // Create the directory while a recovery poll is in flight, then race Start/Stop again.
        Directory.CreateDirectory(missingDataDirectory);
        await Task.Delay(100);
        for (var i = 0; i < 10; i++)
        {
            watcher.Start();
            watcher.Stop();
        }

        watcher.Dispose();
        await Task.Delay(300);

        Assert.Throws<ObjectDisposedException>(watcher.Start);
    }

    [Fact]
    public async Task ExternalEdits_RaiseAccurateSliceFlags()
    {
        using var fixture = new TempStorageFixture();
        using var readerStore = new McpSettingsStore(fixture.Paths, new AtomicJsonStore());
        await readerStore.LoadAsync();

        using var writerStore = new McpSettingsStore(fixture.Paths, new AtomicJsonStore());

        var changes = Channel.CreateUnbounded<McpSettingsChange>();
        using var watcher = new McpSettingsWatcher(
            fixture.McpFilePath,
            readerStore,
            TimeSpan.FromMilliseconds(75));
        watcher.Changed += (_, change) => changes.Writer.TryWrite(change);
        watcher.Start();

        await Task.Delay(250);

        await writerStore.UpdateAsync(static settings => settings with { IsEmergencyPaused = true });
        var pipeChange = await ReadChangeAsync(changes);
        Assert.True(pipeChange.PipeChanged);
        Assert.False(pipeChange.HttpChanged);
        Assert.False(pipeChange.PolicyChanged);

        await writerStore.UpdateAsync(static settings => settings with { HttpPort = 11_229 });
        var httpChange = await ReadChangeAsync(changes);
        Assert.False(httpChange.PipeChanged);
        Assert.True(httpChange.HttpChanged);
        Assert.False(httpChange.PolicyChanged);

        await writerStore.UpdateAsync(static settings => settings with { HttpBindMode = McpHttpBindMode.Lan });
        var bindModeChange = await ReadChangeAsync(changes);
        Assert.False(bindModeChange.PipeChanged);
        Assert.True(bindModeChange.HttpChanged);
        Assert.False(bindModeChange.PolicyChanged);

        await writerStore.UpdateAsync(static settings => settings with { AllowWrite = true });
        var policyChange = await ReadChangeAsync(changes);
        Assert.False(policyChange.PipeChanged);
        Assert.False(policyChange.HttpChanged);
        Assert.True(policyChange.PolicyChanged);
    }

    [Fact]
    public async Task Start_WhenDataDirectoryIsMissing_DoesNotThrowAndWatchesOnceCreated()
    {
        using var fixture = new TempStorageFixture();
        var missingDataDirectory = Path.Combine(fixture.Root, "not-created-yet");
        var paths = new StoragePaths(missingDataDirectory, missingDataDirectory);
        using var store = new McpSettingsStore(paths, new AtomicJsonStore());

        var changes = Channel.CreateUnbounded<McpSettingsChange>();
        using var watcher = new McpSettingsWatcher(
            paths.McpSettingsFilePath,
            store,
            TimeSpan.FromMilliseconds(50));
        watcher.Changed += (_, change) => changes.Writer.TryWrite(change);

        watcher.Start();

        await store.UpdateAsync(static settings => settings with { IsEmergencyPaused = true });
        await Task.Delay(1_200);
        await store.UpdateAsync(static settings => settings with { AllowCapture = true });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        McpSettingsChange? policyChange = null;
        while (policyChange is null)
        {
            var change = await changes.Reader.ReadAsync(cts.Token);
            if (change.PolicyChanged)
            {
                policyChange = change;
            }
        }

        Assert.True(policyChange.PolicyChanged);
    }

    private static async Task<McpSettingsChange> ReadChangeAsync(
        ChannelReader<McpSettingsChange> changes)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await changes.ReadAsync(cts.Token);
    }

    private sealed class TempStorageFixture : IDisposable
    {
        public TempStorageFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "ChingSerialsMcpTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Paths = new StoragePaths(Root, Root);
        }

        public string Root { get; }

        public StoragePaths Paths { get; }

        public string McpFilePath => Paths.McpSettingsFilePath;

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch (IOException)
            {
                // Best-effort cleanup.
            }
            catch (UnauthorizedAccessException)
            {
                // Best-effort cleanup.
            }
        }
    }
}
