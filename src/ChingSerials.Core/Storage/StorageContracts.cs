using ChingSerials.Core.Session;

namespace ChingSerials.Core.Storage;

public enum StorageErrorKind : byte
{
    Unknown = 0,
    AccessDenied,
    DiskFull,
    PathNotFound,
    IoFailure,
    InvalidFormat,
}

public sealed class StorageException : Exception
{
    public StorageErrorKind Kind { get; }

    public string? FilePath { get; }

    public StorageException(
        StorageErrorKind kind,
        string message,
        string? filePath = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        FilePath = filePath;
    }
}

public interface IStoragePaths
{
    bool IsPortableMode { get; }

    string DataDirectory { get; }

    string SettingsFilePath { get; }

    string DeviceProfilesFilePath { get; }

    string QuickCommandsFilePath { get; }

    string AutoReplyRulesFilePath { get; }

    string SendHistoryFilePath { get; }

    string SequencesFilePath { get; }

    string ForwardRulesFilePath { get; }       // v2.1 (M12): "forward-rules.json"

    /// <summary><c>&lt;DataDirectory&gt;/mcp.json</c>; owned exclusively by <c>IMcpSettingsStore</c>.</summary>
    string McpSettingsFilePath { get; }

    /// <summary><c>&lt;DataDirectory&gt;/captures</c>; sandbox for MCP agent captures (created lazily).</summary>
    string CapturesDirectory { get; }

    /// <summary><c>&lt;DataDirectory&gt;/update-state.json</c>; owned exclusively by <c>IUpdateStateStore</c>.</summary>
    string UpdateStateFilePath => Path.Combine(DataDirectory, "update-state.json");

    /// <summary><c>&lt;DataDirectory&gt;/modbus-config.json</c>; owned exclusively by <c>IModbusConfigStore</c>.</summary>
    string ModbusConfigFilePath => Path.Combine(DataDirectory, "modbus-config.json");
}

public interface IAtomicJsonStore
{
    Task<T> ReadOrDefaultAsync<T>(string filePath, Func<T> defaultFactory, CancellationToken ct = default);

    Task WriteAsync<T>(string filePath, T value, CancellationToken ct = default);
}

public sealed record WindowBounds(
    int X,
    int Y,
    int Width,
    int Height,
    bool IsMaximized = false);

public sealed record AppSettings(
    string Language = "system",
    string Theme = "system",
    double ViewportFontSize = 13.0,
    bool ShowTimestamps = true,
    bool ParseAnsiColors = true,
    bool EnterSends = true,
    bool AutoReconnect = true,
    bool IsToolShelfOpen = false,
    string? ActiveToolPanelId = null,
    int MaxBufferedFrames = 10_000,
    string? LastDeviceFingerprint = null,
    int[]? RecentBaudRates = null,
    bool ShowTxFrames = true,
    WindowBounds? MainWindowBounds = null,
    string DefaultCenterLayout = "LogOnly",
    double DefaultWaveformSplitRatio = 0.45,
    double ToolShelfWidth = 320.0,
    string ViewportFontFamily = "",
    bool AutoCheckUpdates = true,
    bool IncludePreReleases = false,
    LineEndingKind DefaultSendLineEnding = LineEndingKind.Cr);

public sealed record DeviceProfile(
    string DeviceFingerprint,
    string LastPortName,
    string LastFriendlyName,
    SerialConfig SerialConfig,
    ReceiveViewMode ViewMode = ReceiveViewMode.Text,
    TextEncodingKind Encoding = TextEncodingKind.Utf8,
    FramingOptions? Framing = null,
    DateTimeOffset LastUsedUtc = default,
    LineEndingKind? SendLineEnding = null);

public interface IAppSettingsStore
{
    AppSettings Current { get; }

    event EventHandler<AppSettings>? Changed;

    Task LoadAsync(CancellationToken ct = default);

    Task SaveAsync(AppSettings settings, CancellationToken ct = default);

    Task UpdateAsync(Func<AppSettings, AppSettings> updater, CancellationToken ct = default);
}

public interface IDeviceProfileStore
{
    DeviceProfile? FindByFingerprint(string fingerprint);

    IReadOnlyList<DeviceProfile> GetAll();

    Task LoadAsync(CancellationToken ct = default);

    Task SaveProfileAsync(DeviceProfile profile, CancellationToken ct = default);
}

public enum ExportFormat : byte
{
    PlainText,
    TimestampedLog,
    Csv,
    RawBinary,
}

public sealed record ExportOptions(
    ExportFormat Format,
    ReceiveViewMode ViewMode = ReceiveViewMode.Text,
    TextEncodingKind Encoding = TextEncodingKind.Utf8,
    bool IncludeTx = true,
    bool StripAnsi = true,
    string? ChannelAAlias = null,
    string? ChannelBAlias = null);

public interface IFrameExporter
{
    Task ExportAsync(IEnumerable<DataFrame> frames, string filePath, ExportOptions options, CancellationToken ct = default);
}

public enum RecordingFormat : byte
{
    RawBinary,
    TimestampedTextLog,
    TimestampedHexLog,
}

public sealed class FileRecorderErrorEventArgs(StorageErrorKind kind, string detail, string? filePath = null) : EventArgs
{
    public StorageErrorKind Kind { get; } = kind;

    public string Detail { get; } = detail;

    public string? FilePath { get; } = filePath;
}

public interface IFileRecorder : ISessionTap, IAsyncDisposable
{
    bool IsRecording { get; }

    string? ActiveFilePath { get; }

    long WrittenBytes { get; }

    long WrittenFrames { get; }

    event EventHandler<FileRecorderErrorEventArgs>? ErrorOccurred;

    event EventHandler? StateChanged;

    Task StartAsync(
        string filePath,
        RecordingFormat format,
        TextEncodingKind encoding = TextEncodingKind.Utf8,
        CancellationToken ct = default);

    /// <summary>
    /// Dual-channel Bus Monitor overload. When <paramref name="channelAAlias"/> or
    /// <paramref name="channelBAlias"/> is supplied, <see cref="RecordingFormat.RawBinary"/> is
    /// rejected with <see cref="ArgumentException"/> because raw bytes cannot represent channel
    /// boundaries irreversibly.
    /// </summary>
    Task StartAsync(
        string filePath,
        RecordingFormat format,
        TextEncodingKind encoding,
        string? channelAAlias,
        string? channelBAlias,
        CancellationToken ct = default);

    Task StopAsync();
}
