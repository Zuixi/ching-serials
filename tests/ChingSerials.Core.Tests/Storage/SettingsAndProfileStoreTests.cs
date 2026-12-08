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
        var changedNotifications = new List<AppSettings>();
        store1.Changed += (_, s) => changedNotifications.Add(s);

        await store1.SaveAsync(new AppSettings(
            Language: "zh-CN",
            Theme: "dark",
            ViewportFontSize: 99.0,
            MaxBufferedFrames: 5,
            ShowTxFrames: false,
            MainWindowBounds: new WindowBounds(120, 80, 1440, 900, IsMaximized: true),
            DefaultCenterLayout: "split",
            DefaultWaveformSplitRatio: 0.99,
            ToolShelfWidth: 999.0,
            ViewportFontFamily: "  Consolas  "));

        Assert.Equal(24.0, store1.Current.ViewportFontSize);
        Assert.Equal("Consolas", store1.Current.ViewportFontFamily);
        Assert.Equal(500, store1.Current.MaxBufferedFrames);
        Assert.False(store1.Current.ShowTxFrames);
        Assert.Equal(new WindowBounds(120, 80, 1440, 900, IsMaximized: true), store1.Current.MainWindowBounds);
        Assert.Equal("Split", store1.Current.DefaultCenterLayout);
        Assert.Equal(0.85, store1.Current.DefaultWaveformSplitRatio);
        Assert.Equal(560.0, store1.Current.ToolShelfWidth);
        Assert.Single(changedNotifications);
        Assert.Equal(store1.Current, changedNotifications[0]);

        var store2 = new AppSettingsStore(_paths, _jsonStore);
        AppSettings? loadedNotification = null;
        store2.Changed += (_, s) => loadedNotification = s;
        await store2.LoadAsync();
        Assert.Equal("zh-CN", store2.Current.Language);
        Assert.Equal("dark", store2.Current.Theme);
        Assert.Equal(24.0, store2.Current.ViewportFontSize);
        Assert.Equal(500, store2.Current.MaxBufferedFrames);
        Assert.False(store2.Current.ShowTxFrames);
        Assert.Equal(new WindowBounds(120, 80, 1440, 900, IsMaximized: true), store2.Current.MainWindowBounds);
        Assert.Equal("Split", store2.Current.DefaultCenterLayout);
        Assert.Equal(0.85, store2.Current.DefaultWaveformSplitRatio);
        Assert.Equal(560.0, store2.Current.ToolShelfWidth);
        Assert.Equal("Consolas", store2.Current.ViewportFontFamily);
        Assert.Equal(store2.Current, loadedNotification);

        await store2.SaveAsync(store2.Current with { ToolShelfWidth = double.NaN });
        Assert.Equal(320.0, store2.Current.ToolShelfWidth);

        await store2.SaveAsync(store2.Current with { ToolShelfWidth = 100.0 });
        Assert.Equal(240.0, store2.Current.ToolShelfWidth);

        await store2.SaveAsync(store2.Current with { ToolShelfWidth = double.PositiveInfinity, ViewportFontSize = double.NaN });
        Assert.Equal(320.0, store2.Current.ToolShelfWidth);
        Assert.Equal(13.0, store2.Current.ViewportFontSize);

        // Invalid layout/ratio values (including 0 and NaN) fall back safely to defaults.
        await store2.SaveAsync(store2.Current with
        {
            DefaultCenterLayout = "UnknownMode",
            DefaultWaveformSplitRatio = double.NaN,
        });
        Assert.Equal("LogOnly", store2.Current.DefaultCenterLayout);
        Assert.Equal(0.45, store2.Current.DefaultWaveformSplitRatio);

        await store2.SaveAsync(store2.Current with { DefaultWaveformSplitRatio = 0.0 });
        Assert.Equal(0.45, store2.Current.DefaultWaveformSplitRatio);

        // Invalid ViewportFontFamily values (null, control chars, > 128 chars) fall back safely to empty (default stack).
        await store2.SaveAsync(store2.Current with { ViewportFontFamily = null! });
        Assert.Equal(string.Empty, store2.Current.ViewportFontFamily);

        await store2.SaveAsync(store2.Current with { ViewportFontFamily = "Consolas\nInjected" });
        Assert.Equal(string.Empty, store2.Current.ViewportFontFamily);

        await store2.SaveAsync(store2.Current with { ViewportFontFamily = new string('A', 129) });
        Assert.Equal(string.Empty, store2.Current.ViewportFontFamily);
    }

    [Fact]
    public async Task AppSettingsStore_LegacyV11JsonWithoutV2Fields_DefaultsCleanly()
    {
        var legacyJson = """
            {
              "language": "en-US",
              "theme": "light",
              "viewportFontSize": 14.0,
              "showTimestamps": true,
              "parseAnsiColors": true,
              "enterSends": false,
              "autoReconnect": true,
              "isToolShelfOpen": false,
              "maxBufferedFrames": 8000,
              "showTxFrames": true
            }
            """;
        Directory.CreateDirectory(_paths.DataDirectory);
        await File.WriteAllTextAsync(_paths.SettingsFilePath, legacyJson);

        var store = new AppSettingsStore(_paths, _jsonStore);
        await store.LoadAsync();

        Assert.Equal("en-US", store.Current.Language);
        Assert.Equal(8000, store.Current.MaxBufferedFrames);
        Assert.False(store.Current.EnterSends);
        Assert.Equal("LogOnly", store.Current.DefaultCenterLayout);
        Assert.Equal(0.45, store.Current.DefaultWaveformSplitRatio);
        Assert.Equal(320.0, store.Current.ToolShelfWidth);
        Assert.Equal(string.Empty, store.Current.ViewportFontFamily);
        Assert.True(store.Current.AutoCheckUpdates);
        Assert.False(store.Current.IncludePreReleases);
    }

    [Fact]
    public async Task AppSettingsStore_ExplicitNullFontFamilyInJson_DefaultsToEmptyString()
    {
        var json = """
            {
              "viewportFontFamily": null
            }
            """;
        Directory.CreateDirectory(_paths.DataDirectory);
        await File.WriteAllTextAsync(_paths.SettingsFilePath, json);

        var store = new AppSettingsStore(_paths, _jsonStore);
        await store.LoadAsync();

        Assert.Equal(string.Empty, store.Current.ViewportFontFamily);
    }

    [Fact]
    public async Task AppSettingsStore_ConcurrentSavesDeliverMonotonicChangedEvents()
    {
        var store = new AppSettingsStore(_paths, _jsonStore);
        var observedBufferCapacities = new List<int>();
        var listLock = new Lock();

        store.Changed += (_, settings) =>
        {
            lock (listLock)
            {
                observedBufferCapacities.Add(settings.MaxBufferedFrames);
            }
        };

        var saveTasks = Enumerable.Range(1, 10)
            .Select(i => store.SaveAsync(new AppSettings(MaxBufferedFrames: 1000 + (i * 100))))
            .ToArray();

        await Task.WhenAll(saveTasks);

        lock (listLock)
        {
            Assert.NotEmpty(observedBufferCapacities);
            // Final delivered event MUST match the latest committed Current state (never overwritten by a stale thread).
            Assert.Equal(store.Current.MaxBufferedFrames, observedBufferCapacities[^1]);
        }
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

    [Fact]
    public async Task AppSettingsStore_UpdateAsyncMergesConcurrentInstancesWithoutClobbering()
    {
        using var windowA = new AppSettingsStore(_paths, _jsonStore);
        using var windowB = new AppSettingsStore(_paths, _jsonStore);

        await windowA.LoadAsync();
        await windowB.LoadAsync();

        await windowA.UpdateAsync(static s => s with { AutoCheckUpdates = false });
        await windowB.UpdateAsync(static s => s with { Theme = "dark", IncludePreReleases = true });

        using var reloaded = new AppSettingsStore(_paths, _jsonStore);
        await reloaded.LoadAsync();

        Assert.False(reloaded.Current.AutoCheckUpdates);
        Assert.True(reloaded.Current.IncludePreReleases);
        Assert.Equal("dark", reloaded.Current.Theme);
        Assert.Equal(LineEndingKind.Cr, reloaded.Current.DefaultSendLineEnding);
    }

    [Fact]
    public async Task AppSettingsAndDeviceProfile_PersistAndSanitizeSendLineEnding()
    {
        using var settingsStore = new AppSettingsStore(_paths, _jsonStore);
        await settingsStore.LoadAsync();
        Assert.Equal(LineEndingKind.Cr, settingsStore.Current.DefaultSendLineEnding);

        await settingsStore.SaveAsync(settingsStore.Current with { DefaultSendLineEnding = (LineEndingKind)250 });
        Assert.Equal(LineEndingKind.Cr, settingsStore.Current.DefaultSendLineEnding);

        await settingsStore.SaveAsync(settingsStore.Current with { DefaultSendLineEnding = LineEndingKind.CrLf });
        using var reloadedSettings = new AppSettingsStore(_paths, _jsonStore);
        await reloadedSettings.LoadAsync();
        Assert.Equal(LineEndingKind.CrLf, reloadedSettings.Current.DefaultSendLineEnding);

        using var profiles = new DeviceProfileStore(_paths, _jsonStore);
        var profileWithEol = new DeviceProfile(
            DeviceFingerprint: "vid:1a86|pid:7523|sn:EOL",
            LastPortName: "COM7",
            LastFriendlyName: "USB-SERIAL",
            SerialConfig: new SerialConfig(BaudRate: 115200),
            SendLineEnding: LineEndingKind.Lf);
        var legacyProfile = new DeviceProfile(
            DeviceFingerprint: "vid:10c4|pid:ea60|sn:LEGACY",
            LastPortName: "COM8",
            LastFriendlyName: "CP2102",
            SerialConfig: new SerialConfig(BaudRate: 115200));

        await profiles.SaveProfileAsync(profileWithEol);
        await profiles.SaveProfileAsync(legacyProfile);

        using var reloadedProfiles = new DeviceProfileStore(_paths, _jsonStore);
        await reloadedProfiles.LoadAsync();
        Assert.Equal(LineEndingKind.Lf, reloadedProfiles.FindByFingerprint(profileWithEol.DeviceFingerprint)?.SendLineEnding);
        Assert.Null(reloadedProfiles.FindByFingerprint(legacyProfile.DeviceFingerprint)?.SendLineEnding);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
