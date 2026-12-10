using System.Threading.Channels;
using ChingSerials.Cli.Cli.Args;
using ChingSerials.Cli.Cli.Commands;
using ChingSerials.Cli.Cli.Host;
using ChingSerials.Cli.Tests.Host.Fakes;
using ChingSerials.Cli.Tests.Targets;
using ChingSerials.Cli.Tests.TestHelpers;
using ChingSerials.Core.Discovery;

namespace ChingSerials.Cli.Tests.Host;

/// <summary>
/// Composes a <see cref="CliSessionHost"/> against fully fake console, discovery, transports,
/// recorder, storage, and clock. Every test supplies only the option deltas it cares about.
/// </summary>
internal sealed class HostTestHarness : IDisposable
{
    public HostTestHarness() => Storage = new TempStoragePaths();

    public FakeConsoleDriver Console { get; } = new();

    public FakePortDiscoveryService Discovery { get; } = new();

    public FakeSerialTransportFactory Transports { get; } = new();

    public FakeFileRecorder Recorder { get; } = new();

    public FakeTimeProvider Time { get; } = new();

    public TempStoragePaths Storage { get; }

    public CliDependencies Dependencies(Stream? stdin = null) => new()
    {
        Console = Console,
        StoragePaths = Storage,
        Discovery = Discovery,
        TransportFactory = Transports,
        RecorderFactory = () => Recorder,
        TimeProvider = Time,
        StdinStream = stdin,
    };

    public CliSessionHost CreateHost(ConnectOptions options, Stream? stdin = null) => new(
        options,
        Storage,
        Console,
        Discovery,
        Transports,
        () => Recorder,
        Time,
        stdin);

    public Task<ExitCode> RunConnectAsync(ConnectOptions options, Stream? stdin = null) =>
        ConnectCommand.RunAsync(options, Dependencies(stdin));

    public static ConnectOptions Options(string target = "COM5") => new()
    {
        Target = target,
        NoProfile = true,
    };

    public static PortDescriptor VirtualPort(string name) => Ports.Virtual(name);

    public static PortDescriptor UsbPort(string name, string vid, string pid, string serial) =>
        Ports.Usb(name, vid, pid, serial);

    public void Dispose() => Storage.Dispose();
}

/// <summary>Deterministic waits for background host threads and fake-clock-driven timers.</summary>
internal static class TestWait
{
    public const int DefaultTimeoutMs = 5_000;

    public static async Task UntilAsync(Func<bool> predicate, string message, int timeoutMs = DefaultTimeoutMs)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(5).ConfigureAwait(false);
        }

        Xunit.Assert.True(predicate(), message);
    }

    public static async Task<ExitCode> RunToExitAsync(Task<ExitCode> run, int timeoutMs = DefaultTimeoutMs) =>
        await run.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).ConfigureAwait(false);

    /// <summary>
    /// Advances fake time in small steps until <paramref name="predicate"/> is true. The small steps
    /// let timers scheduled by the host between steps (settle delay, 1 s poll, idle ticks) fire.
    /// </summary>
    public static async Task AdvanceUntilAsync(
        FakeTimeProvider time,
        Func<bool> predicate,
        string message,
        int steps = 300,
        int stepMs = 100)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(predicate);

        for (var index = 0; index < steps; index++)
        {
            if (predicate())
            {
                return;
            }

            time.Advance(TimeSpan.FromMilliseconds(stepMs));
            await Task.Delay(15).ConfigureAwait(false);
        }

        Xunit.Assert.True(predicate(), message);
    }
}

/// <summary>Shared multi-step host scenarios (connect wait, escape-to-exit).</summary>
internal static class HostScenario
{
    public static async Task<FakeSerialTransport> WaitForOpenAsync(
        HostTestHarness harness,
        int timeoutMs = TestWait.DefaultTimeoutMs)
    {
        await TestWait.UntilAsync(
            () => harness.Transports.Last is { IsOpen: true },
            "the host must open the serial transport",
            timeoutMs);
        return harness.Transports.Last
            ?? throw new InvalidOperationException("no transport was created");
    }

    public static async Task<ExitCode> ExitWithEscapeAsync(Task<ExitCode> run, FakeConsoleDriver console)
    {
        console.EnqueueInput("");
        return await TestWait.RunToExitAsync(run);
    }
}

/// <summary>Pipe-stdin double whose data is released explicitly and whose EOF is signalled on demand.</summary>
internal sealed class ChannelStdinStream : Stream
{
    private readonly Channel<byte[]> _channel = Channel.CreateUnbounded<byte[]>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly ChannelReader<byte[]> _reader;
    private readonly ChannelWriter<byte[]> _writer;
    private byte[]? _current;
    private int _offset;

    public ChannelStdinStream()
    {
        _reader = _channel.Reader;
        _writer = _channel.Writer;
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public void Enqueue(ReadOnlySpan<byte> data)
    {
        if (!data.IsEmpty)
        {
            _writer.TryWrite(data.ToArray());
        }
    }

    public void Complete() => _writer.TryComplete();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_current is not null)
            {
                var available = _current.Length - _offset;
                var count = Math.Min(buffer.Length, available);
                _current.AsSpan(_offset, count).CopyTo(buffer.Span);
                _offset += count;
                if (_offset >= _current.Length)
                {
                    _current = null;
                    _offset = 0;
                }

                return count;
            }

            byte[] chunk;
            try
            {
                chunk = await _reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                return 0;
            }

            _current = chunk;
            _offset = 0;
        }
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
