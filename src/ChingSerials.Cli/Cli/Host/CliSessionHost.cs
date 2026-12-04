using ChingSerials.Cli.Cli.Args;
using ChingSerials.Cli.Cli.Targets;
using ChingSerials.Cli.Cli.Terminal;
using ChingSerials.Cli.Cli.Text;
using ChingSerials.Core;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;

namespace ChingSerials.Cli.Cli.Host;

/// <summary>
/// Owns one <c>connect</c> session: startup ordering (zero port opens before every precondition
/// passes), console modes, the RX/TX pumps, the single-flight reconnect controller, stream-mode
/// termination, and the strict bounded teardown order (Spec 13 §4/§6/§7/§8/§9).
/// </summary>
internal sealed partial class CliSessionHost : IDisposable
{
    private const int RawDisconnectTimeoutMs = 2_000;
    private const int RawRecorderTimeoutMs = 2_000;
    private const int RawSessionDisposeTimeoutMs = 2_000;
    private const int RawOutputDrainMs = 500;
    private const int ReaderJoinBudgetMs = 200;
    private const int DeferredDrainTimeoutMs = 500;

    private static readonly TimeSpan _inputNoticeThrottle = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _dtrHintDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan _readerFlushInterval = TimeSpan.FromMilliseconds(30);
    private static readonly TimeSpan _driverSettleDelay = TimeSpan.FromMilliseconds(300);
    private static readonly Lazy<Stream> _processStandardInput = new(Console.OpenStandardInput);

    private readonly ConnectOptions _options;
    private readonly IStoragePaths _storagePaths;
    private readonly IConsoleDriver _console;
    private readonly IPortDiscoveryService _discovery;
    private readonly ISerialTransportFactory _transportFactory;
    private readonly Func<IFileRecorder> _recorderFactory;
    private readonly TimeProvider _timeProvider;
    private readonly Stream? _stdinStream;

    private readonly ManualResetEventSlim _portClosedSignal = new(false);
    private readonly ExplicitPinState _pinState = new();

    private CancellationTokenSource? _shutdownCts;
    private TaskCompletionSource<ExitCode>? _completion;
    private ConsoleWriteGate? _gate;
    private NoticeWriter? _notices;
    private PortSession? _session;
    private CliRxTap? _rxTap;
    private OutputPump? _outputPump;
    private TxPump? _txPump;
    private ReconnectController? _reconnectController;
    private IFileRecorder? _recorder;
    private InputRouter? _waitRouter;
    private InputRouter? _router;
    private TxEncoder? _txEncoder;
    private ChordHandler? _chordHandler;
    private IDisposable? _ctrlRegistration;
    private Thread? _readerThread;
    private CancellationTokenSource? _readerCts;
    private ITimer? _flushTimer;
    private ITimer? _idleTimer;
    private ITimer? _durationTimer;
    private ITimer? _dtrHintTimer;
    private Task? _streamTask;

    private string? _logPath;
    private bool _createdLogFile;
    private bool _recorderStarted;
    private bool _consoleModeEntered;
    private bool _isInteractive;
    private bool _teardownStarted;
    private TextEncodingKind _activeEncoding = TextEncodingKind.Utf8;
    private int _requestedExit = -1;
    private int _fatalErrorReported;
    private int _idleArmed;
    private int _shutdownRequested;
    private DateTimeOffset _idleArmedAtUtc;
    private long _unsubmittedStdinBytes;

    public CliSessionHost(
        ConnectOptions options,
        IStoragePaths storagePaths,
        IConsoleDriver console,
        IPortDiscoveryService discovery,
        ISerialTransportFactory transportFactory,
        Func<IFileRecorder>? recorderFactory,
        TimeProvider? timeProvider,
        Stream? stdinStream)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(storagePaths);
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(transportFactory);

        _options = options;
        _storagePaths = storagePaths;
        _console = console;
        _discovery = discovery;
        _transportFactory = transportFactory;
        _recorderFactory = recorderFactory ?? (static () => new FileRecorderTap());
        _timeProvider = timeProvider ?? TimeProvider.System;
        _stdinStream = stdinStream;
    }

    /// <summary>Backstop disposal; normal operation always runs <see cref="TeardownAsync"/>.</summary>
    public void Dispose()
    {
        if (_teardownStarted)
        {
            return;
        }

        TeardownAsync().GetAwaiter().GetResult();
    }

    public async Task<ExitCode> RunAsync(CancellationToken ct = default)
    {
        _isInteractive = _console.StdinKind == ConsoleHandleKind.Console;
        _gate = new ConsoleWriteGate(_console);
        _notices = new NoticeWriter(_console, _gate, _timeProvider, _options.Quiet);

        _shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _completion = new TaskCompletionSource<ExitCode>(TaskCreationOptions.RunContinuationsAsynchronously);
        _shutdownCts.Token.Register(static state =>
        {
            var host = (CliSessionHost)state!;
            host._completion?.TrySetResult(host.CurrentExitCode());
        }, this);

        ExitCode result;
        try
        {
            result = await RunCoreAsync(_shutdownCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            result = CurrentExitCode();
        }
        catch (Exception ex)
        {
            _notices.WriteError(CliMessages.Generic(ex.Message));
            result = ExitCode.Error;
        }
        finally
        {
            await TeardownAsync().ConfigureAwait(false);
        }

        return AdjustResult(result);
    }

    private async Task<ExitCode> RunCoreAsync(CancellationToken ct)
    {
        _ctrlRegistration = _console.RegisterCtrlHandler(OnCtrlSignal);
        EmitModeNotices();

        if (!ValidateLogPathPreconditions())
        {
            return ExitCode.Usage;
        }

        var waitDeadline = _options.WaitTimeoutMs is > 0
            ? _timeProvider.GetUtcNow() + TimeSpan.FromMilliseconds(_options.WaitTimeoutMs.Value)
            : (DateTimeOffset?)null;

        var startup = await ResolveStartupAsync(waitDeadline, ct).ConfigureAwait(false);
        if (!startup.Success)
        {
            return startup.ExitCode;
        }

        var target = startup.Target!;
        var resolvedPort = startup.Port!;
        var merged = ConfigMerger.Merge(_options, startup.Profile);
        if (!merged.IsValid)
        {
            _notices!.WriteError(merged.ErrorMessage!);
            return merged.ExitCode;
        }

        var config = merged.Merged!;

        if (!ReserveLogPath(out var logExitCode))
        {
            return logExitCode;
        }

        if (!EnsureConsoleModeEntered())
        {
            CleanupCreatedLogFile();
            return ExitCode.Error;
        }

        if (_isInteractive && (_options.Wait || _options.WaitTimeoutMs.HasValue))
        {
            EnsureInteractiveReaderStarted(ct);
        }

        CreateSession(config);
        if (!await StartRecorderAsync(config, ct).ConfigureAwait(false))
        {
            return ExitCode.Error;
        }

        var connectCode = await ConnectWithWaitAsync(resolvedPort, config.SerialConfig, waitDeadline, ct).ConfigureAwait(false);
        if (connectCode != ExitCode.Success)
        {
            if (_recorderStarted)
            {
                await StopRecorderBoundedAsync(emitNotice: false).ConfigureAwait(false);
            }

            if (_createdLogFile)
            {
                CleanupCreatedLogFile();
            }

            return connectCode;
        }

        if (_isInteractive && !_options.Quiet)
        {
            _notices!.WriteNotice(CliMessages.ConnectBanner(
                resolvedPort.PortName,
                config.SerialConfig,
                _options.Escape,
                _options.CommandKey));
        }

        return await RunActiveSessionAsync(target, resolvedPort, config, ct).ConfigureAwait(false);
    }


    private bool OnCtrlSignal(ConsoleCtrlSignal signal)
    {
        switch (signal)
        {
            case ConsoleCtrlSignal.CtrlC when _isInteractive:
                // C6: forwarded to the device, never an escape.
                return true;

            case ConsoleCtrlSignal.CtrlC:
            case ConsoleCtrlSignal.CtrlBreak:
                RequestShutdownFromHandler(ExitCode.Interrupted);
                return true;

            default:
                Interlocked.CompareExchange(ref _requestedExit, (int)ExitCode.Interrupted, -1);
                Volatile.Write(ref _shutdownRequested, 1);
                _completion?.TrySetResult(CurrentExitCode());
                try
                {
                    _console.Restore();
                }
                catch (Exception)
                {
                    // The handler must return quickly.
                }

                QueueShutdownCancel();
                _portClosedSignal.Wait(DeferredDrainTimeoutMs);
                return false;
        }
    }

    private void RequestShutdownFromHandler(ExitCode code)
    {
        Interlocked.CompareExchange(ref _requestedExit, (int)code, -1);
        Volatile.Write(ref _shutdownRequested, 1);
        _completion?.TrySetResult(CurrentExitCode());
        QueueShutdownCancel();
    }

    private void RequestShutdown(ExitCode code)
    {
        Interlocked.CompareExchange(ref _requestedExit, (int)code, -1);
        Volatile.Write(ref _shutdownRequested, 1);
        _completion?.TrySetResult(CurrentExitCode());
        QueueShutdownCancel();
    }

    private void QueueShutdownCancel()
    {
        var cts = _shutdownCts;
        if (cts is null)
        {
            return;
        }

        ThreadPool.UnsafeQueueUserWorkItem(static state =>
        {
            try
            {
                ((CancellationTokenSource)state!).Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Teardown already completed.
            }
        }, cts);
    }

    private ExitCode CurrentExitCode()
    {
        var value = Volatile.Read(ref _requestedExit);
        return value < 0 ? ExitCode.Success : (ExitCode)value;
    }

    private async Task TeardownAsync()
    {
        if (_teardownStarted)
        {
            return;
        }

        _teardownStarted = true;
        Volatile.Write(ref _shutdownRequested, 1);
        _reconnectController?.MarkShutdown();

        // 1. Bounded disconnect; unblocks the port-closed signal used by a console-close handler.
        if (_session is not null)
        {
            try
            {
                await _session.DisconnectAsync().WaitAsync(TimeSpan.FromMilliseconds(RawDisconnectTimeoutMs)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Bounded teardown never blocks exit.
            }
            catch (Exception)
            {
                // Best effort; disposal still runs.
            }
        }

        _portClosedSignal.Set();

        // 2. Complete RX and drain queued output; emits the C5 reset on a console.
        _rxTap?.Complete();
        if (_outputPump is not null)
        {
            try
            {
                await _outputPump.DrainAndResetAsync(TimeSpan.FromMilliseconds(RawOutputDrainMs)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best effort.
            }

            try
            {
                await _outputPump.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best effort.
            }
        }

        if (_txPump is not null)
        {
            try
            {
                await _txPump.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best effort.
            }
        }

        // 3. Recorder flush strictly after DisconnectAsync.
        if (_recorderStarted)
        {
            await StopRecorderBoundedAsync(emitNotice: true).ConfigureAwait(false);
        }

        // 4. Reader cancel/join bounded to <= 200 ms.
        StopReaderThread();

        _flushTimer?.Dispose();
        _idleTimer?.Dispose();
        _durationTimer?.Dispose();
        _dtrHintTimer?.Dispose();
        _ctrlRegistration?.Dispose();

        // 5. Console restore is independent of bounded session/recorder disposal.
        try
        {
            _console.Restore();
        }
        catch (Exception)
        {
            // Restore must never mask the exit path.
        }

        if (_session is not null)
        {
            try
            {
                await _session.DisposeAsync().AsTask()
                    .WaitAsync(TimeSpan.FromMilliseconds(RawSessionDisposeTimeoutMs)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Bounded.
            }
            catch (Exception)
            {
                // Best effort.
            }
        }

        if (_recorder is not null)
        {
            try
            {
                await _recorder.DisposeAsync().AsTask()
                    .WaitAsync(TimeSpan.FromMilliseconds(RawSessionDisposeTimeoutMs)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Bounded.
            }
            catch (Exception)
            {
                // Best effort.
            }
        }

        _reconnectController?.Dispose();
        _readerCts?.Dispose();
        _portClosedSignal.Dispose();
        _shutdownCts?.Dispose();
    }

    private async Task StopRecorderBoundedAsync(bool emitNotice)
    {
        if (_recorder is null)
        {
            return;
        }

        try
        {
            await _recorder.StopAsync()
                .WaitAsync(TimeSpan.FromMilliseconds(RawRecorderTimeoutMs)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Bounded.
        }
        catch (Exception)
        {
            // Best effort.
        }

        if (emitNotice && !_options.Quiet && _logPath is not null)
        {
            _notices?.WriteNotice(CliMessages.Logging(_recorder.WrittenBytes, _logPath));
        }

        _recorderStarted = false;
    }

    private void StopReaderThread()
    {
        _readerCts?.Cancel();
        var thread = _readerThread;
        if (thread is null || !thread.IsAlive)
        {
            return;
        }

        var deadline = Environment.TickCount64 + ReaderJoinBudgetMs;
        while (Environment.TickCount64 < deadline)
        {
            _console.CancelPendingRead();
            if (thread.Join(10))
            {
                return;
            }
        }
    }

    private ExitCode AdjustResult(ExitCode code)
    {
        if (_isInteractive || _txPump is null)
        {
            return code;
        }

        var unsent = _txPump.UnsentByteCount + Interlocked.Read(ref _unsubmittedStdinBytes);
        if (unsent <= 0 || code is not (ExitCode.Success or ExitCode.Disconnected))
        {
            return code;
        }

        _notices?.WriteError(CliMessages.UnsentBytes(unsent));
        return ExitCode.Disconnected;
    }

}
