using System.Globalization;
using System.Text;
using System.Threading.Channels;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Processing;

namespace ChingSerials.Core.Storage;

public sealed class FileRecorderTap : IFileRecorder
{
    public const string TapId = "file-recorder";
    private const int StreamBufferSize = 65_536;
    private const int PeriodicFlushIntervalMs = 1000;

    private static readonly Encoding _utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly Lock _stateLock = new();
    private readonly string _tapId;
    private readonly Func<string, Stream>? _streamFactory;

    private Channel<DataFrame>? _channel;
    private Task? _writerTask;
    private string? _activeFilePath;
    private bool _isRecording;
    private bool _isEnabled = true;
    private bool _disposed;
    private long _writtenBytes;
    private long _writtenFrames;

    public FileRecorderTap()
        : this(TapId, streamFactory: null)
    {
    }

    /// <summary>
    /// Creates a recorder with a distinct tap id so an MCP-owned capture recorder can coexist with
    /// the user's default <c>"file-recorder"</c> on the same session.
    /// </summary>
    public FileRecorderTap(string tapId)
        : this(tapId, streamFactory: null)
    {
    }

    internal FileRecorderTap(Func<string, Stream>? streamFactory)
        : this(TapId, streamFactory)
    {
    }

    internal FileRecorderTap(string tapId, Func<string, Stream>? streamFactory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tapId);
        _tapId = tapId;
        _streamFactory = streamFactory;
    }

    public string Id => _tapId;

    public bool IsEnabled
    {
        get
        {
            lock (_stateLock)
            {
                return _isEnabled;
            }
        }

        set
        {
            lock (_stateLock)
            {
                _isEnabled = value;
            }
        }
    }

    public bool IsRecording
    {
        get
        {
            lock (_stateLock)
            {
                return _isRecording;
            }
        }
    }

    public string? ActiveFilePath
    {
        get
        {
            lock (_stateLock)
            {
                return _activeFilePath;
            }
        }
    }

    public long WrittenBytes => Interlocked.Read(ref _writtenBytes);

    public long WrittenFrames => Interlocked.Read(ref _writtenFrames);

    public event EventHandler<FileRecorderErrorEventArgs>? ErrorOccurred;

    public event EventHandler? StateChanged;

    public Task StartAsync(
        string filePath,
        RecordingFormat format,
        TextEncodingKind encoding = TextEncodingKind.Utf8,
        CancellationToken ct = default) =>
        StartAsync(filePath, format, encoding, channelAAlias: null, channelBAlias: null, ct);

    /// <summary>
    /// Opens a new recording. <paramref name="createNew"/> makes the open atomic and fail-closed
    /// (<see cref="FileMode.CreateNew"/>) and applies the current-user-only DACL before the first
    /// byte is written; it is used by MCP captures. The default UI path keeps <see cref="FileMode.Create"/>.
    /// </summary>
    public Task StartAsync(
        string filePath,
        RecordingFormat format,
        TextEncodingKind encoding,
        bool createNew,
        CancellationToken ct = default) =>
        StartCoreAsync(filePath, format, encoding, channelAAlias: null, channelBAlias: null, createNew, ct);

    public Task StartAsync(
        string filePath,
        RecordingFormat format,
        TextEncodingKind encoding,
        string? channelAAlias,
        string? channelBAlias,
        bool createNew,
        CancellationToken ct = default) =>
        StartCoreAsync(filePath, format, encoding, channelAAlias, channelBAlias, createNew, ct);

    public Task StartAsync(
        string filePath,
        RecordingFormat format,
        TextEncodingKind encoding,
        string? channelAAlias,
        string? channelBAlias,
        CancellationToken ct = default) =>
        StartCoreAsync(filePath, format, encoding, channelAAlias, channelBAlias, createNew: false, ct);

    private async Task StartCoreAsync(
        string filePath,
        RecordingFormat format,
        TextEncodingKind encoding,
        string? channelAAlias,
        string? channelBAlias,
        bool createNew,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var aliasA = NormalizeAlias(channelAAlias);
        var aliasB = NormalizeAlias(channelBAlias);
        if (format == RecordingFormat.RawBinary && (aliasA is not null || aliasB is not null))
        {
            throw new ArgumentException(
                "Raw binary recording cannot represent dual-channel bus traffic; choose a timestamped log format.",
                nameof(format));
        }

        await _lifecycleLock.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            await StopLockedAsync();

            var directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            Stream? stream = null;
            try
            {
                stream = CreateRecordingStream(filePath, createNew);
                if (createNew && _streamFactory is null)
                {
                    // Fail-closed: tighten the DACL on the freshly created file before the writer
                    // loop can emit a single byte.
                    McpFileSecurity.ApplyCurrentUserOnlyDacl(filePath);
                }

                var channel = Channel.CreateUnbounded<DataFrame>(new UnboundedChannelOptions
                {
                    SingleReader = true,
                    SingleWriter = false,
                });

                Interlocked.Exchange(ref _writtenBytes, 0);
                Interlocked.Exchange(ref _writtenFrames, 0);

                lock (_stateLock)
                {
                    _channel = channel;
                    _activeFilePath = filePath;
                    _isRecording = true;
                    _isEnabled = true;
                }

                var ownedStream = stream;
                stream = null;
                _writerTask = Task.Run(
                    () => RunWriterLoopAsync(channel, ownedStream, filePath, format, encoding, aliasA, aliasB),
                    CancellationToken.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (stream is not null)
                {
                    await stream.DisposeAsync();
                }

                var kind = AtomicJsonStore.ClassifyIoException(ex);
                var detail = createNew && File.Exists(filePath)
                    ? $"Recording file '{filePath}' already exists."
                    : $"Unable to open recording file '{filePath}': {ex.Message}";
                var error = new StorageException(kind, detail, filePath, ex);
                ErrorOccurred?.Invoke(this, new FileRecorderErrorEventArgs(kind, error.Message, filePath));
                throw error;
            }
            catch
            {
                if (stream is not null)
                {
                    await stream.DisposeAsync();
                }

                throw;
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync();
        bool wasRecording;
        try
        {
            wasRecording = IsRecording;
            await StopLockedAsync();
        }
        finally
        {
            _lifecycleLock.Release();
        }

        if (wasRecording)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void OnFrame(in DataFrame frame)
    {
        Channel<DataFrame>? channel;
        lock (_stateLock)
        {
            if (!_isRecording || !_isEnabled || _channel is null)
            {
                return;
            }

            channel = _channel;
        }

        // Strict O(1) non-blocking enqueue on the hot RX pipeline thread.
        channel.Writer.TryWrite(frame);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        await StopAsync();
    }

    private Stream CreateRecordingStream(string filePath, bool createNew)
    {
        if (_streamFactory is not null)
        {
            return _streamFactory(filePath);
        }

        // Ownership transfers to RunWriterLoopAsync (disposed via 'await using (stream)' or StartAsync catch blocks).
#pragma warning disable CA2000
        return new FileStream(
            filePath,
            createNew ? FileMode.CreateNew : FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: StreamBufferSize,
            useAsync: true);
#pragma warning restore CA2000
    }

    private async Task StopLockedAsync()
    {
        Channel<DataFrame>? channel;
        Task? writerTask;

        lock (_stateLock)
        {
            _isRecording = false;
            channel = _channel;
            _channel = null;
            writerTask = _writerTask;
            _writerTask = null;
            _activeFilePath = null;
        }

        channel?.Writer.TryComplete();

        if (writerTask is not null)
        {
            await writerTask;
        }
    }

    private async Task RunWriterLoopAsync(
        Channel<DataFrame> channel,
        Stream stream,
        string filePath,
        RecordingFormat format,
        TextEncodingKind encoding,
        string? channelAAlias,
        string? channelBAlias)
    {
        var lastFlushTick = Environment.TickCount64;
        var failed = false;

        try
        {
            await using (stream)
            {
                var reader = channel.Reader;
                while (await reader.WaitToReadAsync())
                {
                    while (reader.TryRead(out var frame))
                    {
                        var written = await WriteFrameAsync(
                            stream,
                            frame,
                            format,
                            encoding,
                            channelAAlias,
                            channelBAlias);
                        if (written > 0)
                        {
                            Interlocked.Add(ref _writtenBytes, written);
                            Interlocked.Increment(ref _writtenFrames);
                        }

                        var now = Environment.TickCount64;
                        if (now - lastFlushTick >= PeriodicFlushIntervalMs)
                        {
                            await stream.FlushAsync();
                            lastFlushTick = now;
                        }
                    }

                    var tick = Environment.TickCount64;
                    if (tick - lastFlushTick >= PeriodicFlushIntervalMs)
                    {
                        await stream.FlushAsync();
                        lastFlushTick = tick;
                    }
                }

                await stream.FlushAsync();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            failed = true;
            var kind = AtomicJsonStore.ClassifyIoException(ex);
            var detail = $"Recording stopped due to disk error: {ex.Message}";

            lock (_stateLock)
            {
                if (ReferenceEquals(_channel, channel))
                {
                    _isRecording = false;
                    _channel = null;
                    _activeFilePath = null;
                }
            }

            channel.Writer.TryComplete();
            ErrorOccurred?.Invoke(this, new FileRecorderErrorEventArgs(kind, detail, filePath));
        }

        if (failed)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private static async Task<long> WriteFrameAsync(
        Stream stream,
        DataFrame frame,
        RecordingFormat format,
        TextEncodingKind encoding,
        string? channelAAlias,
        string? channelBAlias)
    {
        if (format == RecordingFormat.RawBinary)
        {
            // Raw binary recording captures wire RX bytes verbatim.
            if (frame.Direction != FrameDirection.Rx || frame.Payload.IsEmpty)
            {
                return 0;
            }

            await stream.WriteAsync(frame.Payload);
            return frame.Payload.Length;
        }

        var timestamp = frame.Timestamp.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture);
        var dir = frame.Direction switch
        {
            FrameDirection.Rx => "RX",
            FrameDirection.Tx => "TX",
            FrameDirection.Marker => "SYS",
            _ => "UNK",
        };

        var payloadText = frame.Direction == FrameDirection.Marker
            ? Encoding.UTF8.GetString(frame.Payload.Span)
            : format == RecordingFormat.TimestampedHexLog
                ? HexCodec.FormatHex(frame.Payload.Span)
                : AnsiSgrParser.Strip(EncodingRegistry.DecodeWithHexEscape(frame.Payload.Span, encoding, out _));

        var channelLabel = GetChannelLabel(frame.ChannelId, channelAAlias, channelBAlias);
        var channelTag = channelLabel is null ? string.Empty : $"[{channelLabel}] ";
        var line = $"[{timestamp}] [{dir}] {channelTag}{payloadText}\n";
        var bytes = _utf8NoBom.GetBytes(line);
        await stream.WriteAsync(bytes);
        return bytes.Length;
    }

    private static string? GetChannelLabel(byte channelId, string? channelAAlias, string? channelBAlias)
    {
        if (channelAAlias is null && channelBAlias is null)
        {
            return null;
        }

        return channelId switch
        {
            BusChannelIds.ChannelA => channelAAlias ?? "CH-A",
            BusChannelIds.ChannelB => channelBAlias ?? "CH-B",
            _ => null,
        };
    }

    private static string? NormalizeAlias(string? alias) =>
        string.IsNullOrWhiteSpace(alias) ? null : alias.Trim();
}
