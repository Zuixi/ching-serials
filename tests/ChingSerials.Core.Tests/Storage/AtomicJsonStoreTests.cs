using ChingSerials.Core.Storage;
using Xunit;

namespace ChingSerials.Core.Tests.Storage;

public sealed class AtomicJsonStoreTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "ChingSerialsTests", Guid.NewGuid().ToString("N"));
    private readonly AtomicJsonStore _store = new();

    public AtomicJsonStoreTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task WriteAndRead_RoundTripsRecordWithEnumsAndSchemaVersion()
    {
        var path = Path.Combine(_tempRoot, "nested", "settings.json");
        var expected = new AppSettings(
            Language: "zh-CN",
            Theme: "dark",
            ViewportFontSize: 15.0,
            ShowTimestamps: false,
            ParseAnsiColors: false,
            EnterSends: false,
            AutoReconnect: false,
            IsToolShelfOpen: true,
            ActiveToolPanelId: "quick-commands",
            MaxBufferedFrames: 5000,
            LastDeviceFingerprint: "vid:1a86|pid:7523|sn:001");

        await _store.WriteAsync(path, expected);

        var rawJson = await File.ReadAllTextAsync(path);
        Assert.Contains("\"schemaVersion\": 1", rawJson, StringComparison.Ordinal);

        var actual = await _store.ReadOrDefaultAsync(path, static () => new AppSettings());
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task ReadOrDefault_WhenCorruptJson_BacksUpFileAndReturnsDefault()
    {
        var path = Path.Combine(_tempRoot, "corrupt.json");
        await File.WriteAllTextAsync(path, "{ not valid json !!!");

        var fallback = new AppSettings(Language: "en-US", Theme: "light");
        var actual = await _store.ReadOrDefaultAsync(path, () => fallback);

        Assert.Equal(fallback, actual);
        Assert.False(File.Exists(path));
        var backups = Directory.GetFiles(_tempRoot, "corrupt.json.corrupt.*");
        Assert.Single(backups);
    }

    [Fact]
    public async Task ConcurrentWrites_FourWritersFiftyTimesEach_ProduceZeroCorruptFilesAndZeroExceptions()
    {
        var path = Path.Combine(_tempRoot, "concurrent.json");
        var tasks = Enumerable.Range(0, 4).Select(writerId => Task.Run(async () =>
        {
            for (var i = 0; i < 50; i++)
            {
                var payload = new AppSettings(
                    Language: (i & 1) == 0 ? "en-US" : "zh-CN",
                    ViewportFontSize: 12.0 + (writerId % 4),
                    MaxBufferedFrames: 1000 + (writerId * 100) + i,
                    LastDeviceFingerprint: $"writer-{writerId}-iter-{i}");
                await _store.WriteAsync(path, payload);
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        var finalValue = await _store.ReadOrDefaultAsync(path, static () => new AppSettings(LastDeviceFingerprint: "default"));
        Assert.NotEqual("default", finalValue.LastDeviceFingerprint);
        Assert.Empty(Directory.GetFiles(_tempRoot, "*.tmp"));
        Assert.Empty(Directory.GetFiles(_tempRoot, "*.corrupt.*"));
    }

    [Fact]
    public async Task WriteAsync_WhenTargetIsLocked_ThrowsStorageExceptionWithFilePath()
    {
        var path = Path.Combine(_tempRoot, "locked.json");
        await using var locker = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);

        var ex = await Assert.ThrowsAsync<StorageException>(
            () => _store.WriteAsync(path, new AppSettings()));

        Assert.Equal(path, ex.FilePath);
        Assert.True(ex.Kind is StorageErrorKind.IoFailure or StorageErrorKind.AccessDenied);
    }

    [Fact]
    public void ClassifyIoException_MapsAllStorageErrorKinds()
    {
        Assert.Equal(StorageErrorKind.AccessDenied, AtomicJsonStore.ClassifyIoException(new UnauthorizedAccessException()));
        Assert.Equal(StorageErrorKind.PathNotFound, AtomicJsonStore.ClassifyIoException(new DirectoryNotFoundException()));
        Assert.Equal(StorageErrorKind.PathNotFound, AtomicJsonStore.ClassifyIoException(new FileNotFoundException()));
        Assert.Equal(StorageErrorKind.InvalidFormat, AtomicJsonStore.ClassifyIoException(new System.Text.Json.JsonException()));
        Assert.Equal(
            StorageErrorKind.DiskFull,
            AtomicJsonStore.ClassifyIoException(new IOException("disk full", unchecked((int)0x80070070))));
        Assert.Equal(StorageErrorKind.IoFailure, AtomicJsonStore.ClassifyIoException(new IOException("generic")));
        Assert.Equal(StorageErrorKind.Unknown, AtomicJsonStore.ClassifyIoException(null));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
