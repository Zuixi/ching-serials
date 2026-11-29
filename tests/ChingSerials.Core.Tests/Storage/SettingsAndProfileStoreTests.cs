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
            MainWindowBounds: new WindowBounds(120, 80, 1440, 900, IsMaximized: true)));

        Assert.Equal(24.0, store1.Current.ViewportFontSize);
        Assert.Equal(500, store1.Current.MaxBufferedFrames);
        Assert.False(store1.Current.ShowTxFrames);
        Assert.Equal(new WindowBounds(120, 80, 1440, 900, IsMaximized: true), store1.Current.MainWindowBounds);

        var store2 = new AppSettingsStore(_paths, _jsonStore);
        await store2.LoadAsync();
        Assert.Equal("zh-CN", store2.Current.Language);
        Assert.Equal("dark", store2.Current.Theme);
        Assert.Equal(24.0, store2.Current.ViewportFontSize);
        Assert.Equal(500, store2.Current.MaxBufferedFrames);
        Assert.False(store2.Current.ShowTxFrames);
        Assert.Equal(new WindowBounds(120, 80, 1440, 900, IsMaximized: true), store2.Current.MainWindowBounds);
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
