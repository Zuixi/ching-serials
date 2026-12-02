using System.Globalization;
using System.Text;
using ChingSerials.Core.Transport;

namespace ChingSerials.Core.Session;

/// <summary>Virtual, hardware-free loopback port names used by Bus Monitor demo tabs.</summary>
public static class DemoBusPorts
{
    public const string ChannelA = "DEMO-BUS-A";
    public const string ChannelB = "DEMO-BUS-B";
}

/// <summary>
/// Generates realistic interleaved Host-to-MCU request and MCU-to-Host response traffic on the
/// virtual demo bus by injecting RX bytes into the two loopback transports.
/// </summary>
public sealed class DemoBusSimulator : IAsyncDisposable
{
    private static readonly TimeSpan _defaultFrameInterval = TimeSpan.FromMilliseconds(40);

    private readonly LoopbackSerialTransport _channelATransport;
    private readonly LoopbackSerialTransport _channelBTransport;
    private readonly TimeSpan _frameInterval;
    private readonly Random _random;
    private readonly Lock _lifecycleLock = new();

    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private long _sequence;
    private bool _disposed;

    public DemoBusSimulator(
        LoopbackSerialTransport channelATransport,
        LoopbackSerialTransport channelBTransport,
        TimeSpan? frameInterval = null,
        int? seed = null)
    {
        ArgumentNullException.ThrowIfNull(channelATransport);
        ArgumentNullException.ThrowIfNull(channelBTransport);

        var resolvedInterval = frameInterval ?? _defaultFrameInterval;
        if (resolvedInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(frameInterval), "Frame interval must be positive.");
        }

        _channelATransport = channelATransport;
        _channelBTransport = channelBTransport;
        _frameInterval = resolvedInterval;
        _random = seed.HasValue ? new Random(seed.Value) : new Random();
    }

    public bool IsRunning
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _runTask is not null;
            }
        }
    }

    public Task StartAsync(CancellationToken ct = default)
    {
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_runTask is not null)
            {
                return Task.CompletedTask;
            }

            _runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _runTask = Task.Run(() => RunAsync(_runCts.Token), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        Task? task;

        lock (_lifecycleLock)
        {
            cts = _runCts;
            task = _runTask;
            _runCts = null;
            _runTask = null;
        }

        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Expected during concurrent teardown.
        }

        if (task is not null)
        {
            try
            {
                await task;
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown path.
            }
        }

        cts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        await StopAsync();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_frameInterval);
        var responseDelay = TimeSpan.FromMilliseconds(_frameInterval.TotalMilliseconds / 2);

        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                var sequence = Interlocked.Increment(ref _sequence);
                var temperature = 20.0 + (_random.NextDouble() * 15.0);

                var request = string.Create(
                    CultureInfo.InvariantCulture,
                    $"REQ {sequence:D5} READ TEMP\n");
                Inject(_channelATransport, Encoding.ASCII.GetBytes(request));

                await Task.Delay(responseDelay, ct);

                var response = string.Create(
                    CultureInfo.InvariantCulture,
                    $"RSP {sequence:D5} TEMP={temperature:F1}C\n");
                Inject(_channelBTransport, Encoding.ASCII.GetBytes(response));
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown path.
        }
    }

    private static void Inject(LoopbackSerialTransport transport, byte[] payload)
    {
        try
        {
            transport.InjectRx(payload);
        }
        catch (InvalidOperationException)
        {
            // The demo tab has not opened this virtual transport yet; skip this beat.
        }
    }
}
