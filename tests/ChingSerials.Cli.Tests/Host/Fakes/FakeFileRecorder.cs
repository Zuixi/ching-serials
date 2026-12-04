using ChingSerials.Core;
using ChingSerials.Core.Storage;

namespace ChingSerials.Cli.Tests.Host.Fakes;

/// <summary>
/// Recording <see cref="IFileRecorder"/> double: captures every tapped frame and the call order of
/// <c>StartAsync</c>/<c>StopAsync</c>/<c>DisposeAsync</c> so the host's teardown ordering is testable.
/// </summary>
internal sealed class FakeFileRecorder : IFileRecorder
{
    private readonly Lock _lock = new();
    private readonly List<DataFrame> _frames = [];
    private readonly List<string> _calls = [];

    private bool _sawDisconnectedMarker;

    public string Id => "fake-recorder";

    public bool IsEnabled { get; set; } = true;

    public bool IsRecording { get; private set; }

    public string? ActiveFilePath { get; private set; }

    public long WrittenBytes { get; private set; }

    public long WrittenFrames { get; private set; }

    public RecordingFormat? LastFormat { get; private set; }

    public TextEncodingKind? LastEncoding { get; private set; }

    public bool StartFails { get; set; }

    public string StartFailureMessage { get; set; } = "disk unavailable";

    public bool DisconnectedMarkerBeforeStop { get; private set; }

    public event EventHandler<FileRecorderErrorEventArgs>? ErrorOccurred;

    public event EventHandler? StateChanged;

    public IReadOnlyList<DataFrame> Frames
    {
        get
        {
            lock (_lock)
            {
                return [.. _frames];
            }
        }
    }

    public IReadOnlyList<string> Calls
    {
        get
        {
            lock (_lock)
            {
                return [.. _calls];
            }
        }
    }

    public void SetWrittenBytes(long value) => WrittenBytes = value;

    public Task StartAsync(
        string filePath,
        RecordingFormat format,
        TextEncodingKind encoding = TextEncodingKind.Utf8,
        CancellationToken ct = default)
    {
        lock (_lock)
        {
            _calls.Add("start");
        }

        if (StartFails)
        {
            throw new IOException(StartFailureMessage);
        }

        ActiveFilePath = filePath;
        LastFormat = format;
        LastEncoding = encoding;
        IsRecording = true;
        StateChanged?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task StartAsync(
        string filePath,
        RecordingFormat format,
        TextEncodingKind encoding,
        string? channelAAlias,
        string? channelBAlias,
        CancellationToken ct = default) =>
        StartAsync(filePath, format, encoding, ct);

    public Task StopAsync()
    {
        lock (_lock)
        {
            _calls.Add("stop");
            DisconnectedMarkerBeforeStop = _sawDisconnectedMarker;
        }

        IsRecording = false;
        StateChanged?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public void OnFrame(in DataFrame frame)
    {
        lock (_lock)
        {
            _frames.Add(frame);
            WrittenFrames++;
            WrittenBytes += frame.Payload.Length;
            if (frame.Direction == FrameDirection.Marker
                && frame.Payload.Span.SequenceEqual("marker:disconnected"u8))
            {
                _sawDisconnectedMarker = true;
            }
        }
    }

    public int CountMarkers(string marker)
    {
        lock (_lock)
        {
            return _frames.Count(frame => frame.Direction == FrameDirection.Marker
                && frame.Payload.Span.SequenceEqual(System.Text.Encoding.UTF8.GetBytes(marker)));
        }
    }

    public int CountMarkerPrefix(string prefix)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(prefix);
        lock (_lock)
        {
            return _frames.Count(frame => frame.Direction == FrameDirection.Marker
                && frame.Payload.Span.Length >= bytes.Length
                && frame.Payload.Span[..bytes.Length].SequenceEqual(bytes));
        }
    }

    public void RaiseError(string detail) =>
        ErrorOccurred?.Invoke(
            this,
            new FileRecorderErrorEventArgs(StorageErrorKind.DiskFull, detail, ActiveFilePath));

    public ValueTask DisposeAsync()
    {
        lock (_lock)
        {
            _calls.Add("dispose");
        }

        IsRecording = false;
        return ValueTask.CompletedTask;
    }
}
