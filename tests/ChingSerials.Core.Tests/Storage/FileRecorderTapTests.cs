using System.Text;
using ChingSerials.Core.Storage;
using Xunit;

namespace ChingSerials.Core.Tests.Storage;

public sealed class FileRecorderTapTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "ChingSerialsTests", Guid.NewGuid().ToString("N"));

    public FileRecorderTapTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task StreamsTenThousandRawBinaryFrames_Flushes100PercentWithZeroLoss()
    {
        var filePath = Path.Combine(_tempRoot, "capture.bin");
        await using var recorder = new FileRecorderTap();

        await recorder.StartAsync(filePath, RecordingFormat.RawBinary);
        Assert.True(recorder.IsRecording);
        Assert.Equal(filePath, recorder.ActiveFilePath);

        var expectedTotalBytes = 0;
        var baseTime = DateTimeOffset.UtcNow;
        for (var i = 0; i < 10_000; i++)
        {
            var payload = new byte[] { (byte)(i & 0xFF), (byte)((i >> 8) & 0xFF), 0xAA, 0x55 };
            expectedTotalBytes += payload.Length;
            var frame = new DataFrame(i + 1, baseTime.AddMicroseconds(i), FrameDirection.Rx, payload);
            recorder.OnFrame(in frame);
        }

        // TX and Marker frames are excluded from RawBinary wire capture.
        var txFrame = new DataFrame(10_001, baseTime, FrameDirection.Tx, new byte[] { 0xFF });
        recorder.OnFrame(in txFrame);

        await recorder.StopAsync();

        Assert.False(recorder.IsRecording);
        Assert.Equal(expectedTotalBytes, recorder.WrittenBytes);
        Assert.Equal(10_000, recorder.WrittenFrames);

        var written = await File.ReadAllBytesAsync(filePath);
        Assert.Equal(expectedTotalBytes, written.Length);
        Assert.Equal(0x00, written[0]);
        Assert.Equal(0x55, written[^1]);
    }

    [Fact]
    public async Task TimestampedHexAndTextRecording_FormatsFramesAndFlushesOnDispose()
    {
        var textPath = Path.Combine(_tempRoot, "capture.log");
        await using (var recorder = new FileRecorderTap())
        {
            await recorder.StartAsync(textPath, RecordingFormat.TimestampedTextLog);
            var rx = new DataFrame(1, DateTimeOffset.UtcNow, FrameDirection.Rx, Encoding.UTF8.GetBytes("hello"));
            var tx = new DataFrame(2, DateTimeOffset.UtcNow, FrameDirection.Tx, Encoding.UTF8.GetBytes("AT"));
            recorder.OnFrame(in rx);
            recorder.OnFrame(in tx);
        }

        var lines = await File.ReadAllLinesAsync(textPath);
        Assert.Equal(2, lines.Length);
        Assert.Contains("[RX] hello", lines[0], StringComparison.Ordinal);
        Assert.Contains("[TX] AT", lines[1], StringComparison.Ordinal);

        var hexPath = Path.Combine(_tempRoot, "capture-hex.log");
        await using (var hexRecorder = new FileRecorderTap())
        {
            await hexRecorder.StartAsync(hexPath, RecordingFormat.TimestampedHexLog);
            var rx = new DataFrame(1, DateTimeOffset.UtcNow, FrameDirection.Rx, new byte[] { 0x0A, 0xFF });
            hexRecorder.OnFrame(in rx);
        }

        var hexLines = await File.ReadAllLinesAsync(hexPath);
        Assert.Single(hexLines);
        Assert.Contains("[RX] 0A FF", hexLines[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task DiskWriteError_StopsRecordingCleanlyAndRaisesErrorEvent()
    {
        var targetPath = Path.Combine(_tempRoot, "fail.bin");
        var errorTcs = new TaskCompletionSource<FileRecorderErrorEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var recorder = new FileRecorderTap(_ => new FailingWriteStream());
        recorder.ErrorOccurred += (_, args) => errorTcs.TrySetResult(args);

        await recorder.StartAsync(targetPath, RecordingFormat.RawBinary);
        var frame = new DataFrame(1, DateTimeOffset.UtcNow, FrameDirection.Rx, new byte[] { 0x01, 0x02 });
        recorder.OnFrame(in frame);

        var error = await errorTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(StorageErrorKind.DiskFull, error.Kind);
        Assert.Equal(targetPath, error.FilePath);
        Assert.False(recorder.IsRecording);
    }

    [Fact]
    public async Task CreateNewRecording_RefusesAnExistingFile_AndLeavesItsContentsUntouched()
    {
        var targetPath = Path.Combine(_tempRoot, "sentinel.log");
        const string sentinel = "DO_NOT_TRUNCATE";
        await File.WriteAllTextAsync(targetPath, sentinel);

        await using var recorder = new FileRecorderTap();
        var ex = await Assert.ThrowsAsync<StorageException>(
            () => recorder.StartAsync(
                targetPath,
                RecordingFormat.TimestampedTextLog,
                TextEncodingKind.Utf8,
                createNew: true));

        Assert.Equal(StorageErrorKind.IoFailure, ex.Kind);
        Assert.Contains("already exists", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(recorder.IsRecording);
        Assert.Equal(sentinel, await File.ReadAllTextAsync(targetPath));
    }

    [Fact]
    public async Task StartAsync_AccessDenied_IncludesFilePathInExceptionAndEvent()
    {
        var targetPath = Path.Combine(_tempRoot, "readonly.log");
        FileRecorderErrorEventArgs? captured = null;
        await using var recorder = new FileRecorderTap(_ => throw new UnauthorizedAccessException("Read-only directory."));
        recorder.ErrorOccurred += (_, args) => captured = args;

        var ex = await Assert.ThrowsAsync<StorageException>(
            () => recorder.StartAsync(targetPath, RecordingFormat.TimestampedTextLog));

        Assert.Equal(StorageErrorKind.AccessDenied, ex.Kind);
        Assert.Equal(targetPath, ex.FilePath);
        Assert.NotNull(captured);
        Assert.Equal(StorageErrorKind.AccessDenied, captured.Kind);
        Assert.Equal(targetPath, captured.FilePath);
    }

    [Fact]
    public async Task SlowDiskBurstExceeding16384Frames_Records100PercentWithZeroLoss()
    {
        const int frameCount = 20_000;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sink = new MemoryStream();
        await using var recorder = new FileRecorderTap(_ => new GatedStream(sink, gate.Task));

        await recorder.StartAsync(Path.Combine(_tempRoot, "stalled.bin"), RecordingFormat.RawBinary);

        var baseTime = DateTimeOffset.UtcNow;
        var payload = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        for (var i = 0; i < frameCount; i++)
        {
            var frame = new DataFrame(i + 1, baseTime.AddMicroseconds(i), FrameDirection.Rx, payload);
            recorder.OnFrame(in frame);
        }

        // Release slow disk after all 20,000 frames have been enqueued while writer was stalled.
        gate.TrySetResult();
        await recorder.StopAsync();

        Assert.Equal(frameCount, recorder.WrittenFrames);
        Assert.Equal(frameCount * payload.Length, recorder.WrittenBytes);
        Assert.Equal(frameCount * payload.Length, sink.Length);
    }

    [Fact]
    public async Task DualChannelAliases_SerializeChannelLabelsInTimestampedLogs()
    {
        var textPath = Path.Combine(_tempRoot, "bus.log");
        await using (var recorder = new FileRecorderTap())
        {
            await recorder.StartAsync(
                textPath,
                RecordingFormat.TimestampedTextLog,
                TextEncodingKind.Utf8,
                "Host",
                "MCU");

            var shapeA = new DataFrame(
                1,
                DateTimeOffset.UtcNow,
                FrameDirection.Rx,
                Encoding.UTF8.GetBytes("hello"),
                BusChannelIds.ChannelA);
            var shapeB = new DataFrame(
                2,
                DateTimeOffset.UtcNow,
                FrameDirection.Rx,
                Encoding.UTF8.GetBytes("world"),
                BusChannelIds.ChannelB);
            var marker = new DataFrame(
                3,
                DateTimeOffset.UtcNow,
                FrameDirection.Marker,
                Encoding.UTF8.GetBytes("marker:device_removed:COM5"),
                BusChannelIds.ChannelA);

            recorder.OnFrame(in shapeA);
            recorder.OnFrame(in shapeB);
            recorder.OnFrame(in marker);
        }

        var lines = await File.ReadAllLinesAsync(textPath);
        Assert.Equal(3, lines.Length);
        Assert.Contains("[RX] [Host] hello", lines[0], StringComparison.Ordinal);
        Assert.Contains("[RX] [MCU] world", lines[1], StringComparison.Ordinal);
        Assert.Contains("[SYS] [Host] marker:device_removed:COM5", lines[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task SingleChannelAlias_FallsBackToDefaultLabelForOtherChannel()
    {
        var textPath = Path.Combine(_tempRoot, "single-alias.log");
        await using (var recorder = new FileRecorderTap())
        {
            await recorder.StartAsync(
                textPath,
                RecordingFormat.TimestampedTextLog,
                TextEncodingKind.Utf8,
                "Host",
                channelBAlias: null);

            var shapeA = new DataFrame(
                1,
                DateTimeOffset.UtcNow,
                FrameDirection.Rx,
                Encoding.UTF8.GetBytes("hello"),
                BusChannelIds.ChannelA);
            var shapeB = new DataFrame(
                2,
                DateTimeOffset.UtcNow,
                FrameDirection.Rx,
                Encoding.UTF8.GetBytes("world"),
                BusChannelIds.ChannelB);

            recorder.OnFrame(in shapeA);
            recorder.OnFrame(in shapeB);
        }

        var lines = await File.ReadAllLinesAsync(textPath);
        Assert.Equal(2, lines.Length);
        Assert.Contains("[RX] [Host] hello", lines[0], StringComparison.Ordinal);
        Assert.Contains("[RX] [CH-B] world", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task RawBinaryWithDualChannelAliases_ThrowsArgumentException()
    {
        var filePath = Path.Combine(_tempRoot, "bus.bin");
        await using var recorder = new FileRecorderTap();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            recorder.StartAsync(
                filePath,
                RecordingFormat.RawBinary,
                TextEncodingKind.Utf8,
                "Host",
                "MCU"));

        Assert.False(recorder.IsRecording);
        Assert.False(File.Exists(filePath));
        Assert.Equal("format", ex.ParamName);
    }

    [Fact]
    public async Task FrameOriginIsNotPersisted_RecordingBytesAreIdentical()
    {
        var ts = new DateTimeOffset(2026, 12, 3, 8, 0, 0, TimeSpan.Zero);
        var baseline = new[]
        {
            new DataFrame(1, ts, FrameDirection.Rx, Encoding.UTF8.GetBytes("hello")),
            new DataFrame(2, ts.AddMilliseconds(1), FrameDirection.Tx, Encoding.UTF8.GetBytes("AT")),
            new DataFrame(3, ts.AddMilliseconds(2), FrameDirection.Marker, Encoding.UTF8.GetBytes("marker:agent_note:flash started")),
        };
        var withOrigin = new[]
        {
            baseline[0] with { Origin = FrameOrigin.Unknown },
            baseline[1] with { Origin = FrameOrigin.Mcp },
            baseline[2] with { Origin = FrameOrigin.Automation },
        };

        foreach (var format in new[]
                 {
                     RecordingFormat.TimestampedTextLog,
                     RecordingFormat.TimestampedHexLog,
                     RecordingFormat.RawBinary,
                 })
        {
            var legacyPath = Path.Combine(_tempRoot, $"z6-legacy-{format}.log");
            var originPath = Path.Combine(_tempRoot, $"z6-origin-{format}.log");

            var legacyBytes = await RecordAsync(legacyPath, format, baseline);
            var originBytes = await RecordAsync(originPath, format, withOrigin);

            Assert.Equal(legacyBytes, originBytes);
        }
    }

    [Fact]
    public async Task McpCaptureRecorder_CoexistsWithDefaultRecorder()
    {
        var ts = new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);
        var frame = new DataFrame(1, ts, FrameDirection.Rx, Encoding.UTF8.GetBytes("data"), Origin: FrameOrigin.Mcp);
        var userPath = Path.Combine(_tempRoot, "user.log");
        var mcpPath = Path.Combine(_tempRoot, "mcp.log");

        await using var userRecorder = new FileRecorderTap();
        await using var mcpRecorder = new FileRecorderTap("mcp-capture");
        Assert.Equal("file-recorder", userRecorder.Id);
        Assert.Equal("mcp-capture", mcpRecorder.Id);

        await userRecorder.StartAsync(userPath, RecordingFormat.TimestampedTextLog);
        await mcpRecorder.StartAsync(mcpPath, RecordingFormat.TimestampedTextLog);

        userRecorder.OnFrame(in frame);
        mcpRecorder.OnFrame(in frame);

        await userRecorder.StopAsync();
        await mcpRecorder.StopAsync();

        Assert.Contains("[RX] data", await File.ReadAllTextAsync(userPath), StringComparison.Ordinal);
        Assert.Contains("[RX] data", await File.ReadAllTextAsync(mcpPath), StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private static async Task<byte[]> RecordAsync(
        string path,
        RecordingFormat format,
        IEnumerable<DataFrame> frames)
    {
        await using var recorder = new FileRecorderTap();
        await recorder.StartAsync(path, format);
        foreach (var frame in frames)
        {
            recorder.OnFrame(in frame);
        }

        await recorder.StopAsync();
        return await File.ReadAllBytesAsync(path);
    }

    private sealed class FailingWriteStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get; set; }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070));

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("There is not enough space on the disk.", unchecked((int)0x80070070)));
    }

    private sealed class GatedStream(MemoryStream inner, Task gate) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await gate.WaitAsync(cancellationToken);
            await inner.WriteAsync(buffer, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            // Keep underlying MemoryStream readable by the test after recorder closes this wrapper.
            base.Dispose(disposing);
        }
    }
}
