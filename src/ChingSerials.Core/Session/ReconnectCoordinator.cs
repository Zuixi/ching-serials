using System.Diagnostics;
using ChingSerials.Core.Discovery;

namespace ChingSerials.Core.Session;

internal sealed record ReconnectContext(
    PortDescriptor TargetPort,
    SerialConfig Config,
    bool ActiveDtr,
    bool ActiveRts);

internal sealed class ReconnectCoordinator : IDisposable
{
    public static readonly TimeSpan DefaultSettleDelay = TimeSpan.FromMilliseconds(300);

    public static readonly TimeSpan[] DefaultBackoffDelays =
    [
        TimeSpan.FromMilliseconds(300),
        TimeSpan.FromMilliseconds(600),
        TimeSpan.FromMilliseconds(1200),
        TimeSpan.FromMilliseconds(2000),
    ];

    private readonly Lock _lock = new();
    private readonly IPortDiscoveryService _discovery;
    private readonly Func<PortDescriptor, ReconnectContext, int, CancellationToken, Task<bool>> _tryReconnectAsync;
    private readonly TimeSpan _settleDelay;
    private readonly TimeSpan[] _backoffDelays;
    private readonly int _maxAttempts;

    private CancellationTokenSource? _cts;
    private ReconnectContext? _context;
    private int _attemptInFlight;
    private volatile bool _disposed;

    public ReconnectCoordinator(
        IPortDiscoveryService discovery,
        Func<PortDescriptor, ReconnectContext, int, CancellationToken, Task<bool>> tryReconnectAsync,
        TimeSpan? settleDelay = null,
        TimeSpan[]? backoffDelays = null,
        int maxAttempts = 3)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(tryReconnectAsync);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxAttempts);

        _discovery = discovery;
        _tryReconnectAsync = tryReconnectAsync;
        _settleDelay = settleDelay ?? DefaultSettleDelay;
        _backoffDelays = backoffDelays is { Length: > 0 } ? backoffDelays : DefaultBackoffDelays;
        _maxAttempts = maxAttempts;
    }

    public bool IsActive
    {
        get
        {
            lock (_lock)
            {
                return _context is not null && !_disposed;
            }
        }
    }

    public void Start(ReconnectContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        CancellationTokenSource? previousCts;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            previousCts = _cts;
            _cts = new CancellationTokenSource();
            _context = context;
            Volatile.Write(ref _attemptInFlight, 0);
        }

        CancelAndDisposeCts(previousCts);

        _discovery.PortsChanged -= OnPortsChanged;
        _discovery.PortsChanged += OnPortsChanged;
        _discovery.StartWatching();
    }

    public void Stop()
    {
        CancellationTokenSource? ctsToCancel;
        lock (_lock)
        {
            _context = null;
            ctsToCancel = _cts;
            _cts = null;
            Volatile.Write(ref _attemptInFlight, 0);
        }

        _discovery.PortsChanged -= OnPortsChanged;
        CancelAndDisposeCts(ctsToCancel);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        Stop();
    }

    private void OnPortsChanged(object? sender, PortsChangedEventArgs e)
    {
        ReconnectContext? context;
        CancellationToken token;

        lock (_lock)
        {
            if (_disposed || _context is null || _cts is null || _cts.IsCancellationRequested)
            {
                return;
            }

            context = _context;
            token = _cts.Token;
        }

        var targetFingerprint = context.TargetPort.Identity.Fingerprint;
        PortDescriptor? matched = null;

        foreach (var port in e.CurrentPorts)
        {
            if (port.Identity.Fingerprint.Equals(targetFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                matched = port;
                break;
            }
        }

        if (matched is null)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _attemptInFlight, 1, 0) != 0)
        {
            return;
        }

        _ = RunReconnectAttemptsAsync(matched, context, token);
    }

    private async Task RunReconnectAttemptsAsync(
        PortDescriptor matchedPort,
        ReconnectContext context,
        CancellationToken ct)
    {
        try
        {
            if (_settleDelay > TimeSpan.Zero)
            {
                await Task.Delay(_settleDelay, ct);
            }

            for (var attempt = 1; attempt <= _maxAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();

                var reconnected = await _tryReconnectAsync(matchedPort, context, attempt, ct);
                if (reconnected)
                {
                    Stop();
                    return;
                }

                ct.ThrowIfCancellationRequested();

                if (attempt < _maxAttempts)
                {
                    var delayIndex = Math.Min(attempt - 1, _backoffDelays.Length - 1);
                    var delay = _backoffDelays[delayIndex];
                    if (delay > TimeSpan.Zero)
                    {
                        await Task.Delay(delay, ct);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when user manually disconnects or disposes the session.
        }
        catch (Exception ex)
        {
            Trace.TraceError($"[ChingSerials.Core] Unexpected error in ReconnectCoordinator: {ex}");
        }
        finally
        {
            Volatile.Write(ref _attemptInFlight, 0);
        }
    }

    private static void CancelAndDisposeCts(CancellationTokenSource? cts)
    {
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
            // Ignore concurrent disposal.
        }
        finally
        {
            cts.Dispose();
        }
    }
}
