using ChingSerials.Core.Storage;
using Xunit;

namespace ChingSerials.Core.Tests.Storage;

public sealed class SettingsAndProfileStoreTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "ChingSerialsTests", Guid.NewGuid().ToString("N"));
    private readonly StoragePaths _paths;
    private readonly AtomicJsonStore _jsonStore = new();

    public SettingsAndProfileStoreTests()
    {
        Directory.CreateDirectory(_tempRoot);
        File.WriteAllText(Path.Combine(_tempRoot, "portable.txt"), string.Empty);
        _paths = new StoragePaths(_tempRoot, _tempRoot);
    }

    [Fact]
    public async Task AppSettingsStore_SanitizesAndPersistsAcrossInstances()
    {
        var store1 = new AppSettingsStore(_paths, _jsonStore);
        await store1.SaveAsync(new AppSettings(
            Language: "zh-CN",
            Theme: "dark",
            ViewportFontSize: 99.0,
            MaxBufferedFrames: 5,
            ShowTxFrames: false,
            MainWindowBounds: new WindowBounds(120, 80, 1440, 900, IsMaximized: true),
            ToolShelfWidth: 999.0));

        Assert.Equal(24.0, store1.Current.ViewportFontSize);
        Assert.Equal(500, store1.Current.MaxBufferedFrames);
        Assert.False(store1.Current.ShowTxFrames);
        Assert.Equal(new WindowBounds(120, 80, 1440, 900, IsMaximized: true), store1.Current.MainWindowBounds);
        Assert.Equal(560.0, store1.Current.ToolShelfWidth);

        var store2 = new AppSettingsStore(_paths, _jsonStore);
        await store2.LoadAsync();
        Assert.Equal("zh-CN", store2.Current.Language);
        Assert.Equal("dark", store2.Current.Theme);
        Assert.Equal(24.0, store2.Current.ViewportFontSize);
        Assert.Equal(500, store2.Current.MaxBufferedFrames);
        Assert.False(store2.Current.ShowTxFrames);
        Assert.Equal(new WindowBounds(120, 80, 1440, 900, IsMaximized: true), store2.Current.MainWindowBounds);
        Assert.Equal(560.0, store2.Current.ToolShelfWidth);

        await store2.SaveAsync(store2.Current with { ToolShelfWidth = double.NaN });
        Assert.Equal(320.0, store2.Current.ToolShelfWidth);

        await store2.SaveAsync(store2.Current with { ToolShelfWidth = 100.0 });
        Assert.Equal(240.0, store2.Current.ToolShelfWidth);

        await store2.SaveAsync(store2.Current with { ToolShelfWidth = double.PositiveInfinity, ViewportFontSize = double.NaN });
        Assert.Equal(320.0, store2.Current.ToolShelfWidth);
        Assert.Equal(13.0, store2.Current.ViewportFontSize);
    }

    [Fact]
    public async Task AppSettingsStore_LegacySettingsWithoutToolShelfWidth_DefaultsTo320()
    {
        Directory.CreateDirectory(_paths.DataDirectory);
        await File.WriteAllTextAsync(
            _paths.SettingsFilePath,
            """
            {
              "schemaVersion": 1,
              "data": {
                "language": "en-US",
                "theme": "light",
                "viewportFontSize": 14
              }
            }
            """);

        var store = new AppSettingsStore(_paths, _jsonStore);
        await store.LoadAsync();

        Assert.Equal("en-US", store.Current.Language);
        Assert.Equal(14.0, store.Current.ViewportFontSize);
        Assert.Equal(320.0, store.Current.ToolShelfWidth);
    }

    [Fact]
    public async Task DeviceProfileStore_MultiInstanceSaveMergesDistinctFingerprintsWithoutClobbering()
    {
        var windowA = new DeviceProfileStore(_paths, _jsonStore);
        var windowB = new DeviceProfileStore(_paths, _jsonStore);

        await windowA.LoadAsync();
        await windowB.LoadAsync();

        var profileA = new DeviceProfile(
            DeviceFingerprint: "vid:1a86|pid:7523|sn:AAA",
            LastPortName: "COM3",
            LastFriendlyName: "CH340",
            SerialConfig: new SerialConfig(BaudRate: 921600, InitialDtr: true),
            ViewMode: ReceiveViewMode.Hex,
            Encoding: TextEncodingKind.Gbk,
            Framing: new FramingOptions(FramingMode.IdleTimeout, IdleTimeoutMs: 35));

        var profileB = new DeviceProfile(
            DeviceFingerprint: "vid:10c4|pid:ea60|sn:BBB",
            LastPortName: "COM5",
            LastFriendlyName: "CP2102",
            SerialConfig: new SerialConfig(BaudRate: 57600, Parity: SerialParity.Even),
            ViewMode: ReceiveViewMode.HexAscii,
            Encoding: TextEncodingKind.Utf8);

        await windowA.SaveProfileAsync(profileA);
        await windowB.SaveProfileAsync(profileB);

        var reloaded = new DeviceProfileStore(_paths, _jsonStore);
        await reloaded.LoadAsync();

        var foundA = reloaded.FindByFingerprint(profileA.DeviceFingerprint);
        var foundB = reloaded.FindByFingerprint(profileB.DeviceFingerprint);

        Assert.NotNull(foundA);
        Assert.NotNull(foundB);
        Assert.Equal(921600, foundA.SerialConfig.BaudRate);
        Assert.Equal(ReceiveViewMode.Hex, foundA.ViewMode);
        Assert.Equal(TextEncodingKind.Gbk, foundA.Encoding);
        Assert.Equal(57600, foundB.SerialConfig.BaudRate);
        Assert.Equal(SerialParity.Even, foundB.SerialConfig.Parity);
        Assert.Equal(2, reloaded.GetAll().Count);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
