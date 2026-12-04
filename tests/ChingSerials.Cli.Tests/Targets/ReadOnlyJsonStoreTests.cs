using ChingSerials.Cli.Cli.Targets;
using ChingSerials.Core;
using ChingSerials.Core.Storage;
using Xunit;

namespace ChingSerials.Cli.Tests.Targets;

public sealed class ReadOnlyJsonStoreTests : IDisposable
{
    private readonly string _rootDirectory = Path.Combine(
        Path.GetTempPath(),
        "ChingSerialsCliTests",
        Guid.NewGuid().ToString("N"));

    private readonly ReadOnlyJsonStore _store = new();

    public ReadOnlyJsonStoreTests()
    {
        Directory.CreateDirectory(_rootDirectory);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_rootDirectory))
            {
                Directory.Delete(_rootDirectory, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort temp cleanup.
        }
    }

    // ---- write is forbidden --------------------------------------------------------------------

    [Fact]
    public void WriteAsync_AlwaysThrowsNotSupported()
    {
        var path = Path.Combine(_rootDirectory, "settings.json");

        Assert.Throws<NotSupportedException>(() =>
        {
            _ = _store.WriteAsync(path, new AppSettings());
        });
        Assert.False(File.Exists(path));
    }

    // ---- envelope handling ---------------------------------------------------------------------

    [Fact]
    public async Task EnvelopeWithSchemaAndData_UnwrapsData()
    {
        var path = WriteFile("settings.json", """{"schemaVersion":1,"data":{"language":"en-GB","theme":"dark"}}""");

        var settings = await _store.ReadOrDefaultAsync(path, static () => new AppSettings());

        Assert.Equal("en-GB", settings.Language);
        Assert.Equal("dark", settings.Theme);
    }

    [Fact]
    public async Task PlainObjectWithoutEnvelope_DeserializesDirectly()
    {
        var path = WriteFile("settings.json", """{"language":"en-US"}""");

        var settings = await _store.ReadOrDefaultAsync(path, static () => new AppSettings());

        Assert.Equal("en-US", settings.Language);
    }

    [Fact]
    public async Task PlainObject_IsCaseInsensitive()
    {
        var path = WriteFile("settings.json", """{"LANGUAGE":"fr-FR"}""");

        var settings = await _store.ReadOrDefaultAsync(path, static () => new AppSettings());

        Assert.Equal("fr-FR", settings.Language);
    }

    [Fact]
    public async Task BareTopLevelArray_DeserializesProfileList()
    {
        var path = WriteFile(
            "device-profiles.json",
            """
            [
              {
                "deviceFingerprint": "usb:0403:6001:sn:ABC123",
                "lastPortName": "COM5",
                "lastFriendlyName": "USB Serial Port (COM5)",
                "serialConfig": {
                  "baudRate": 9600,
                  "dataBits": 7,
                  "parity": "Even",
                  "stopBits": "OnePointFive",
                  "flowControl": "RtsCts",
                  "initialDtr": false,
                  "initialRts": false
                },
                "encoding": "Gbk"
              }
            ]
            """);

        var profiles = await _store.ReadOrDefaultAsync(path, static () => new List<DeviceProfile>());

        var profile = Assert.Single(profiles);
        Assert.Equal("usb:0403:6001:sn:ABC123", profile.DeviceFingerprint);
        Assert.Equal(9600, profile.SerialConfig.BaudRate);
        Assert.Equal(7, profile.SerialConfig.DataBits);
        Assert.Equal(SerialParity.Even, profile.SerialConfig.Parity);
        Assert.Equal(SerialStopBits.OnePointFive, profile.SerialConfig.StopBits);
        Assert.Equal(SerialFlowControl.RtsCts, profile.SerialConfig.FlowControl);
        Assert.Equal(TextEncodingKind.Gbk, profile.Encoding);
    }

    [Fact]
    public async Task PartialEnvelope_WithOnlySchemaVersion_ReturnsDefault()
    {
        var path = WriteFile("settings.json", """{"schemaVersion":1}""");

        var settings = await _store.ReadOrDefaultAsync(path, static () => new AppSettings());

        Assert.Equal("system", settings.Language);
    }

    [Fact]
    public async Task PartialEnvelope_WithOnlyData_ReturnsDefault()
    {
        var path = WriteFile("settings.json", """{"data":{"language":"en-US"}}""");

        var settings = await _store.ReadOrDefaultAsync(path, static () => new AppSettings());

        Assert.Equal("system", settings.Language);
    }

    [Fact]
    public async Task NullJson_ReturnsDefault()
    {
        var path = WriteFile("device-profiles.json", "null");

        var profiles = await _store.ReadOrDefaultAsync(path, static () => new List<DeviceProfile>());

        Assert.Empty(profiles);
    }

    // ---- missing / empty / corrupt files -------------------------------------------------------

    [Fact]
    public async Task MissingFile_ReturnsDefault_AndCreatesNothing()
    {
        var missingDirectory = Path.Combine(_rootDirectory, "missing");
        var path = Path.Combine(missingDirectory, "settings.json");

        var settings = await _store.ReadOrDefaultAsync(path, static () => new AppSettings());

        Assert.Equal("system", settings.Language);
        Assert.False(Directory.Exists(missingDirectory));
        Assert.Empty(SnapshotDirectory());
    }

    [Fact]
    public async Task ZeroLengthFile_ReturnsDefault_AndLeavesFileByteIdentical()
    {
        var path = Path.Combine(_rootDirectory, "settings.json");
        File.WriteAllBytes(path, Array.Empty<byte>());
        var bytesBefore = File.ReadAllBytes(path);
        var entriesBefore = SnapshotDirectory();

        var settings = await _store.ReadOrDefaultAsync(path, static () => new AppSettings());

        Assert.Equal("system", settings.Language);
        Assert.True(File.Exists(path));
        Assert.Equal(bytesBefore, File.ReadAllBytes(path));
        Assert.Equal(entriesBefore, SnapshotDirectory());
    }

    [Fact]
    public async Task MalformedJson_ReturnsDefault_AndLeavesFileAndDirectoryUntouched()
    {
        var path = WriteFile("device-profiles.json", "{ this is not json");
        var textBefore = File.ReadAllText(path);
        var entriesBefore = SnapshotDirectory();

        var profiles = await _store.ReadOrDefaultAsync(path, static () => new List<DeviceProfile>());

        Assert.Empty(profiles);
        Assert.Equal(textBefore, File.ReadAllText(path));
        Assert.Equal(entriesBefore, SnapshotDirectory());
        Assert.Empty(Directory.GetFiles(_rootDirectory, "*.corrupt.*"));
    }

    [Fact]
    public async Task CorruptSettingsFile_IsNotRenamed()
    {
        var path = WriteFile("settings.json", "\u0000\u0001garbage");
        var bytesBefore = File.ReadAllBytes(path);

        var settings = await _store.ReadOrDefaultAsync(path, static () => new AppSettings());

        Assert.Equal("system", settings.Language);
        Assert.Equal(bytesBefore, File.ReadAllBytes(path));
        Assert.Single(SnapshotDirectory());
    }

    // ---- concurrent GUI writes (C11 / M4) ------------------------------------------------------

    [Fact]
    public async Task ReadOnlySharing_AllowsConcurrentWriterToOpen()
    {
        // The store's documented sharing contract: FileShare.ReadWrite | FileShare.Delete. A naive
        // FileShare.Read reader would make the GUI's atomic writer fail with a sharing violation.
        var path = Path.Combine(_rootDirectory, "device-profiles.json");
        await new AtomicJsonStore().WriteAsync(path, new List<DeviceProfile>());

        await using var readHandle = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);

        await using var writeHandle = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete);

        Assert.True(writeHandle.CanWrite);
    }

    [Fact]
    public async Task ShortLivedReadHandle_DoesNotPermanentlyBlockAtomicWrite()
    {
        // Windows MoveFileEx refuses MOVEFILE_REPLACE_EXISTING while any handle is open (even with
        // FILE_SHARE_DELETE), so AtomicJsonStore retries AccessDenied. A CLI read is short-lived; a
        // handle that closes within a retry delay must never make a GUI save fail.
        var path = Path.Combine(_rootDirectory, "device-profiles.json");
        var writer = new AtomicJsonStore();
        await writer.WriteAsync(path, new List<DeviceProfile>());

        var readHandle = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);

        try
        {
            var writeTask = writer.WriteAsync(path, new List<DeviceProfile> { CreateProfile() });
            await Task.Delay(10);
            readHandle.Dispose();
            await writeTask;
        }
        finally
        {
            readHandle.Dispose();
        }

        var saved = await _store.ReadOrDefaultAsync(path, static () => new List<DeviceProfile>());
        Assert.Single(saved);
    }

    [Fact]
    public async Task ConcurrentReadsAndAtomicWrites_NeverThrow()
    {
        var path = Path.Combine(_rootDirectory, "device-profiles.json");
        var writer = new AtomicJsonStore();
        await writer.WriteAsync(path, new List<DeviceProfile>());

        for (var index = 0; index < 25; index++)
        {
            var write = writer.WriteAsync(path, new List<DeviceProfile> { CreateProfile() });
            var read = _store.ReadOrDefaultAsync(path, static () => new List<DeviceProfile>());

            await Task.WhenAll(write, read);
            Assert.NotNull(await read);
        }
    }

    // ---- store integration ---------------------------------------------------------------------

    [Fact]
    public async Task DeviceProfileStore_RequiresLoadBeforeFindByFingerprint()
    {
        using var paths = new TempStoragePaths();
        var profile = CreateProfile();
        await new AtomicJsonStore().WriteAsync(paths.DeviceProfilesFilePath, new List<DeviceProfile> { profile });

        var store = new DeviceProfileStore(paths, new ReadOnlyJsonStore());

        Assert.Null(store.FindByFingerprint(profile.DeviceFingerprint));

        await store.LoadAsync();

        var loaded = store.FindByFingerprint(profile.DeviceFingerprint);
        Assert.NotNull(loaded);
        Assert.Equal(9600, loaded.SerialConfig.BaudRate);
    }

    [Fact]
    public async Task AppSettingsStore_ReadsLastDeviceFingerprintFromGuiEnvelope()
    {
        using var paths = new TempStoragePaths();
        await new AtomicJsonStore().WriteAsync(
            paths.SettingsFilePath,
            new AppSettings(LastDeviceFingerprint: "usb:0403:6001:sn:ABC123"));

        var store = new AppSettingsStore(paths, new ReadOnlyJsonStore());
        await store.LoadAsync();

        Assert.Equal("usb:0403:6001:sn:ABC123", store.Current.LastDeviceFingerprint);
    }

    private static DeviceProfile CreateProfile() =>
        new(
            DeviceFingerprint: "usb:0403:6001:sn:ABC123",
            LastPortName: "COM5",
            LastFriendlyName: "USB Serial Port (COM5)",
            SerialConfig: new SerialConfig(9600, 8, SerialParity.None, SerialStopBits.One, SerialFlowControl.None),
            LastUsedUtc: new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero));

    private string WriteFile(string name, string content)
    {
        var path = Path.Combine(_rootDirectory, name);
        File.WriteAllText(path, content);
        return path;
    }

    private string[] SnapshotDirectory() =>
        [.. Directory.GetFileSystemEntries(_rootDirectory)
            .Select(static entry => Path.GetFileName(entry) ?? string.Empty)
            .OrderBy(static name => name, StringComparer.Ordinal)];
}
