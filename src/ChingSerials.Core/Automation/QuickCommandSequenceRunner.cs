using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;

namespace ChingSerials.Core.Automation;

public sealed class QuickCommandSequenceRunner : IQuickCommandSequenceRunner
{
    private readonly Lock _stateLock = new();

    private IPortSession? _session;
    private EventHandler<SessionStateChangedEventArgs>? _stateHandler;
    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private SequenceRunStatus _status;
    private long _runGeneration;
    private bool _disposed;

    public SequenceRunStatus Status
    {
        get
        {
            lock (_stateLock)
            {
                return _status;
            }
        }
    }

    public event EventHandler<SequenceRunStatus>? StatusChanged;

    public void Start(
        IPortSession session,
        IReadOnlyList<QuickCommand> commands,
        int defaultDelayMs = QuickCommandStore.DefaultGroupDelayMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(commands);

        if (commands.Count == 0)
        {
            throw new ArgumentException("At least one command is required to run a sequence.", nameof(commands));
        }

        if (defaultDelayMs < QuickCommandStore.MinDelayMs || defaultDelayMs > QuickCommandStore.MaxDelayMs)
        {
            throw new ArgumentOutOfRangeException(
                nameof(defaultDelayMs),
                defaultDelayMs,
                $"Sequence delay must be between {QuickCommandStore.MinDelayMs} and {QuickCommandStore.MaxDelayMs} ms.");
        }

        if (session.State != SessionState.Connected)
        {
            throw new SerialTransportException(
                SerialErrorKind.PortNotFound,
                "Cannot run command sequence while serial session is not connected.");
        }

        var snapshot = commands.ToArray();

        CancellationTokenSource? previousCts;
        IPortSession? previousSession;
        EventHandler<SessionStateChangedEventArgs>? previousHandler;
        CancellationTokenSource nextCts;
        EventHandler<SessionStateChangedEventArgs> nextHandler;
        long generation;
        SequenceRunStatus initialStatus;

        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            previousCts = _runCts;
            previousSession = _session;
            previousHandler = _stateHandler;

            nextCts = new CancellationTokenSource();
            generation = ++_runGeneration;
            var capturedGeneration = generation;
            nextHandler = (sender, args) => OnSessionStateChanged(sender, args, capturedGeneration);
            initialStatus = new SequenceRunStatus(true, 0, snapshot.Length, null, null);

            _runCts = nextCts;
            _session = session;
            _stateHandler = nextHandler;
            _status = initialStatus;
        }

        if (previousSession is not null && previousHandler is not null)
        {
            previousSession.StateChanged -= previousHandler;
        }

        CancelSafely(previousCts);

        session.StateChanged += nextHandler;
        StatusChanged?.Invoke(this, initialStatus);

        var runTask = Task.Run(
            () => RunSequenceAsync(session, nextHandler, snapshot, defaultDelayMs, generation, nextCts),
            CancellationToken.None);

        lock (_stateLock)
        {
            if (_runGeneration == generation)
            {
                _runTask = runTask;
            }
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        IPortSession? session;
        EventHandler<SessionStateChangedEventArgs>? handler;
        Task? runTask;
        SequenceRunStatus? stoppedStatus = null;

        lock (_stateLock)
        {
            cts = _runCts;
            session = _session;
            handler = _stateHandler;
            runTask = _runTask;

            _runCts = null;
            _session = null;
            _stateHandler = null;
            _runTask = null;
            _runGeneration++;

            if (_status.IsRunning)
            {
                _status = _status with
                {
                    IsRunning = false,
                    CurrentCommandId = null,
                    CurrentCommandName = null,
                };
                stoppedStatus = _status;
            }
        }

        if (session is not null && handler is not null)
        {
            session.StateChanged -= handler;
        }

        CancelSafely(cts);

        if (runTask is not null && runTask.Id != Task.CurrentId)
        {
            try
            {
                await runTask;
            }
            catch (OperationCanceledException)
            {
                // Expected on clean stop.
            }
        }

        if (stoppedStatus is { } status)
        {
            StatusChanged?.Invoke(this, status);
        }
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

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e, long generation)
    {
        if (e.NewState == SessionState.Connected)
        {
            return;
        }

        CancellationTokenSource? cts;
        IPortSession? session;
        EventHandler<SessionStateChangedEventArgs>? handler;
        SequenceRunStatus? stoppedStatus = null;

        lock (_stateLock)
        {
            if (_runGeneration != generation || !ReferenceEquals(_session, sender))
            {
                return;
            }

            cts = _runCts;
            session = _session;
            handler = _stateHandler;
            _runCts = null;
            _session = null;
            _stateHandler = null;
            _runGeneration++;

            if (_status.IsRunning)
            {
                _status = _status with
                {
                    IsRunning = false,
                    CurrentCommandId = null,
                    CurrentCommandName = null,
                };
                stoppedStatus = _status;
            }
        }

        if (session is not null && handler is not null)
        {
            session.StateChanged -= handler;
        }

        CancelSafely(cts);

        if (stoppedStatus is { } status)
        {
            StatusChanged?.Invoke(this, status);
        }
    }

    private async Task RunSequenceAsync(
        IPortSession session,
        EventHandler<SessionStateChangedEventArgs> stateHandler,
        QuickCommand[] commands,
        int defaultDelayMs,
        long generation,
        CancellationTokenSource runCts)
    {
        var ct = runCts.Token;

        try
        {
            for (var i = 0; i < commands.Length; i++)
            {
                if (ct.IsCancellationRequested || session.State != SessionState.Connected)
                {
                    break;
                }

                var command = commands[i];
                SequenceRunStatus stepStatus;
                lock (_stateLock)
                {
                    if (_runGeneration != generation || !_status.IsRunning)
                    {
                        break;
                    }

                    stepStatus = new SequenceRunStatus(true, i + 1, commands.Length, command.Id, command.Name);
                    _status = stepStatus;
                }

                StatusChanged?.Invoke(this, stepStatus);

                await session.SendAsync(command.ToSendRequest(FrameOrigin.Automation), ct);

                if (i < commands.Length - 1)
                {
                    var delayMs = Math.Clamp(
                        command.DelayAfterMs ?? defaultDelayMs,
                        QuickCommandStore.MinDelayMs,
                        QuickCommandStore.MaxDelayMs);
                    if (delayMs > 0)
                    {
                        await Task.Delay(delayMs, ct);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal stop or disconnect cancellation.
        }
        catch (SerialTransportException)
        {
            // Session disconnected or transport error; stop sequence cleanly.
        }
        catch (ObjectDisposedException)
        {
            // Session disposed while sequence was running.
        }
        finally
        {
            CompleteRunIfCurrent(session, stateHandler, generation, runCts);
        }
    }

    private void CompleteRunIfCurrent(
        IPortSession session,
        EventHandler<SessionStateChangedEventArgs> stateHandler,
        long generation,
        CancellationTokenSource runCts)
    {
        SequenceRunStatus? finalStatus = null;
        var shouldUnsubscribe = false;

        lock (_stateLock)
        {
            if (_runGeneration == generation)
            {
                shouldUnsubscribe = ReferenceEquals(_stateHandler, stateHandler);
                _runCts = null;
                _session = null;
                _stateHandler = null;
                _runTask = null;

                if (_status.IsRunning)
                {
                    _status = _status with
                    {
                        IsRunning = false,
                        CurrentCommandId = null,
                        CurrentCommandName = null,
                    };
                    finalStatus = _status;
                }
            }
        }

        if (shouldUnsubscribe)
        {
            session.StateChanged -= stateHandler;
        }

        runCts.Dispose();

        if (finalStatus is { } status)
        {
            StatusChanged?.Invoke(this, status);
        }
    }

    private static void CancelSafely(CancellationTokenSource? cts)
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
            // Already disposed concurrently.
        }
    }
}
