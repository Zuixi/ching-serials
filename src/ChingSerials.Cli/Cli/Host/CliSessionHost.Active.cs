using System.Buffers;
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

internal sealed partial class CliSessionHost
{
    private async Task<ExitCode> RunActiveSessionAsync(
        TargetSpec target,
        PortDescriptor resolvedPort,
        MergedConfig config,
        CancellationToken ct)
    {
        _outputPump = new OutputPump(
            _console,
            _gate!,
            _rxTap!,
            _notices!,
            EffectiveVtPolicy(),
            config.Encoding,
            _options.Hex,
            _console.StdoutKind == ConsoleHandleKind.Console,
            _timeProvider);
        _outputPump.Start();

        _txPump = new TxPump(
            _session!,
            streamMode: !_isInteractive,
            _notices!,
            OnTransientWriteFailureAsync,
            OnFatalWriteFailureAsync);
        _txPump.Start();

        _reconnectController = new ReconnectController(
            _session!,
            _discovery,
            target,
            resolvedPort,
            _options,
            config,
            _pinState,
            _notices!,
            _timeProvider,
            EffectiveReconnectTimeoutMs(),
            code =>
            {
                RequestShutdown(code);
                return Task.CompletedTask;
            },
            () => _txPump?.NotifyConnected(),
            ct);
        _reconnectController.Start();

        _session!.ErrorOccurred += OnSessionError;
        _session.StateChanged += OnSessionStateChanged;

        if (!_options.NoReconnect)
        {
            _discovery.StartWatching();
        }

        if (_isInteractive)
        {
            if (!_options.Dtr && resolvedPort.IsUsb)
            {
                _dtrHintTimer = _timeProvider.CreateTimer(
                    OnDtrHintTimer,
                    null,
                    _dtrHintDelay,
                    Timeout.InfiniteTimeSpan);
            }

            ActivateInteractiveInput(config, ct);
        }
        else
        {
            StartStreamReader(ct);
            StartDurationTimer();
            StartIdleTimer();
        }

        return await _completion!.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Starts the single interactive console reader thread once per session. Before the active
    /// session attaches its router, only the escape key is honoured (cancelling <c>--wait</c> with
    /// exit <c>3</c>) and all other input is discarded (C7). Keeping one reader avoids cancelling
    /// <see cref="IConsoleDriver"/> mid-session, which permanently closes <c>Win32ConsoleDriver</c>.
    /// </summary>
    private void EnsureInteractiveReaderStarted(CancellationToken ct)
    {
        if (_readerThread is not null)
        {
            return;
        }

        _waitRouter = new InputRouter((char)_options.Escape.Value, commandKey: null, _timeProvider);
        _readerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var buffer = new char[1_024];
        _readerThread = new Thread(() =>
        {
            while (!_readerCts.IsCancellationRequested)
            {
                int read;
                try
                {
                    read = _console.ReadConsoleChars(buffer);
                }
                catch (Exception)
                {
                    return;
                }

                if (read <= 0)
                {
                    return;
                }

                var activeRouter = Volatile.Read(ref _router);
                if (activeRouter is null)
                {
                    lock (_waitRouter.SyncRoot)
                    {
                        activeRouter = Volatile.Read(ref _router);
                        if (activeRouter is null)
                        {
                            var actions = _waitRouter.ProcessChunk(buffer.AsSpan(0, read));
                            foreach (var action in actions)
                            {
                                if (action.Kind == InputActionKind.Exit)
                                {
                                    RequestShutdown(ExitCode.PortNotFound);
                                    return;
                                }
                            }

                            continue;
                        }
                    }
                }

                lock (activeRouter.SyncRoot)
                {
                    DispatchInput(activeRouter.ProcessChunk(buffer.AsSpan(0, read)));
                }
            }
        })
        {
            IsBackground = true,
            Name = "cserial-reader",
        };
        _readerThread.Start();
    }

    private void ActivateInteractiveInput(MergedConfig config, CancellationToken ct)
    {
        _activeEncoding = config.Encoding;
        _txEncoder = new TxEncoder(config.Encoding, _options.Enter, _options.Backspace);
        _chordHandler = new ChordHandler(
            _session!,
            _pinState,
            cancellationToken => _reconnectController!.TriggerManualReconnectAsync(cancellationToken),
            message => _notices!.WriteNotice(message));

        // Input-side report filtering depends only on whether the user explicitly opted into
        // --vt raw (not on implicit disk-redirection Raw, which is an output-only policy).
        var filterNonKeyboardReports = _options.Hex || _options.Vt != VtPolicy.Raw;
        var router = new InputRouter(
            (char)_options.Escape.Value,
            _options.CommandKey is { } commandKey ? (char)commandKey.Value : null,
            _timeProvider,
            filterNonKeyboardReports,
            filterNonKeyboardReports ? null : () => _outputPump?.DeviceBracketedPasteActive == true);

        if (_waitRouter is { } waitRouter)
        {
            lock (waitRouter.SyncRoot)
            {
                Volatile.Write(ref _router, router);
            }
        }
        else
        {
            Volatile.Write(ref _router, router);
        }

        EnsureInteractiveReaderStarted(ct);

        _flushTimer = _timeProvider.CreateTimer(
            OnFlushTimer,
            null,
            _readerFlushInterval,
            _readerFlushInterval);
    }

    private void StartStreamReader(CancellationToken ct)
    {
        var stdin = _stdinStream ?? _processStandardInput.Value;
        _streamTask = Task.Run(() => ReadStreamAsync(stdin, ct), CancellationToken.None);
    }

    private async Task ReadStreamAsync(Stream stdin, CancellationToken ct)
    {
        var buffer = new byte[8_192];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int read;
                try
                {
                    read = await stdin.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    break;
                }

                if (read <= 0)
                {
                    break;
                }

                var chunk = buffer.AsMemory(0, read).ToArray();
                try
                {
                    await _txPump!.WriteAsync(chunk, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Add(ref _unsubmittedStdinBytes, read);
                    throw;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }

        _txPump!.SignalInputComplete();
        try
        {
            await _txPump.WaitForDrainAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        _idleArmedAtUtc = _timeProvider.GetUtcNow();
        Volatile.Write(ref _idleArmed, 1);
    }

    private void StartDurationTimer()
    {
        if (_options.DurationMs is not > 0)
        {
            return;
        }

        _durationTimer = _timeProvider.CreateTimer(
            static state => ((CliSessionHost)state!).RequestShutdown(ExitCode.Success),
            this,
            TimeSpan.FromMilliseconds(_options.DurationMs.Value),
            Timeout.InfiniteTimeSpan);
    }

    private void StartIdleTimer() =>
        _idleTimer = _timeProvider.CreateTimer(
            OnIdleTimer,
            null,
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(100));

    private void OnIdleTimer(object? state)
    {
        if (Volatile.Read(ref _idleArmed) == 0 || Volatile.Read(ref _shutdownRequested) != 0)
        {
            return;
        }

        if (_reconnectController?.IsAwaitingReconnect == true
            || _reconnectController?.IsManualReconnectInFlight == true
            || _session?.State != SessionState.Connected)
        {
            return;
        }

        var idleFor = TimeSpan.FromMilliseconds(_options.IdleExitMs ?? 1_000);
        var lastRx = _outputPump?.LastRxTimestampUtc ?? default;
        var reference = lastRx > _idleArmedAtUtc ? lastRx : _idleArmedAtUtc;
        if (_timeProvider.GetUtcNow() - reference >= idleFor)
        {
            RequestShutdown(ExitCode.Success);
        }
    }

    private void OnDtrHintTimer(object? state)
    {
        if (Volatile.Read(ref _shutdownRequested) != 0 || _outputPump is null)
        {
            return;
        }

        if (_outputPump.TotalRxBytes == 0 && !_pinState.ActiveDtr)
        {
            _notices!.WriteNotice(CliMessages.DtrHint());
        }
    }

    private void OnFlushTimer(object? state)
    {
        if (Volatile.Read(ref _shutdownRequested) != 0)
        {
            return;
        }

        var router = Volatile.Read(ref _router);
        if (router is null)
        {
            return;
        }

        lock (router.SyncRoot)
        {
            if (!router.HasPendingPrefix && !router.IsChordArmed)
            {
                return;
            }

            DispatchInput(router.FlushPending());
        }
    }

    private void DispatchInput(IReadOnlyList<InputAction> actions)
    {
        foreach (var action in actions)
        {
            switch (action.Kind)
            {
                case InputActionKind.Forward:
                    ForwardInput(action.Text ?? string.Empty);
                    break;

                case InputActionKind.Exit:
                    RequestShutdown(ExitCode.Success);
                    return;

                case InputActionKind.Chord:
                    _ = HandleChordAsync(action.Key!.Value);
                    break;

                case InputActionKind.ChordCancelled:
                    _notices!.WriteNotice(CliMessages.Notice("chord cancelled"));
                    break;

                case InputActionKind.ShowHelp:
                    _notices!.WriteNotice(CliMessages.KeyHelp);
                    break;
            }
        }
    }

    private void ForwardInput(string text)
    {
        if (text.Length == 0)
        {
            return;
        }

        if (_session!.State != SessionState.Connected)
        {
            _notices!.WriteThrottled("input-discarded", CliMessages.InputDiscarded(), _inputNoticeThrottle);
            return;
        }

        var writer = new ArrayBufferWriter<byte>(text.Length + 4);
        var unmappable = _txEncoder!.Encode(text, writer);
        if (unmappable > 0)
        {
            _notices!.WriteThrottled(
                "tx-unmappable",
                CliMessages.UnmappableCharacters(unmappable, EncodingName(_activeEncoding)),
                _inputNoticeThrottle);
        }

        if (_txPump!.TryEnqueue(writer.WrittenSpan.ToArray()) && _options.Echo && !_options.Hex)
        {
            _outputPump!.EnqueueLocalEcho(text);
        }
    }

    private async Task HandleChordAsync(char key)
    {
        try
        {
            var result = await _chordHandler!.HandleAsync(key, _shutdownCts!.Token).ConfigureAwait(false);
            if (result.ShouldExit)
            {
                RequestShutdown(ExitCode.Success);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }
        catch (Exception ex)
        {
            _notices!.WriteError(CliMessages.Generic(ex.Message));
            RequestShutdown(ExitCode.Error);
        }
    }

    private Task OnTransientWriteFailureAsync(SerialTransportException ex)
    {
        var portName = _session?.CurrentPort?.PortName;
        return ex.Kind == SerialErrorKind.DeviceRemoved
            ? _reconnectController!.NotifyDeviceRemovedAsync(portName)
            : _reconnectController!.NotifyPortNotFoundAsync(portName);
    }

    private Task OnFatalWriteFailureAsync(SerialTransportException ex)
    {
        if (Interlocked.Exchange(ref _fatalErrorReported, 1) == 0)
        {
            _notices!.WriteError(CliMessages.Generic(ex.Message));
        }

        RequestShutdown(ExitCode.Error);
        return Task.CompletedTask;
    }

    private void OnSessionError(object? sender, SessionErrorEventArgs e)
    {
        if (Volatile.Read(ref _shutdownRequested) != 0)
        {
            return;
        }

        switch (e.Kind)
        {
            case SerialErrorKind.DeviceRemoved:
                _ = _reconnectController!.NotifyDeviceRemovedAsync(_session?.CurrentPort?.PortName);
                break;

            case SerialErrorKind.PortNotFound:
                _ = _reconnectController!.NotifyPortNotFoundAsync(_session?.CurrentPort?.PortName);
                break;

            case SerialErrorKind.ReadFailed:
            case SerialErrorKind.Timeout:
            case SerialErrorKind.Unknown:
            case SerialErrorKind.WriteFailed:
                if (_reconnectController?.IsExempt == true)
                {
                    return;
                }

                if (Interlocked.Exchange(ref _fatalErrorReported, 1) == 0)
                {
                    _notices!.WriteError(CliMessages.Generic(e.Detail ?? "serial session failed"));
                }

                RequestShutdown(ExitCode.Error);
                break;

            case SerialErrorKind.InvalidConfig:
                if (_reconnectController?.IsExempt == true)
                {
                    return;
                }

                _notices!.WriteError(CliMessages.InvalidSerialConfig(e.Detail ?? "invalid configuration"));
                RequestShutdown(ExitCode.InvalidConfig);
                break;
        }
    }

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e)
    {
        if (e.NewState != SessionState.Disconnected
            || Volatile.Read(ref _shutdownRequested) != 0
            || _reconnectController?.IsExempt == true)
        {
            return;
        }

        if (Interlocked.Exchange(ref _fatalErrorReported, 1) == 0)
        {
            _notices!.WriteError(CliMessages.Generic("serial port disconnected"));
        }

        RequestShutdown(ExitCode.Error);
    }

    private void OnRecorderError(object? sender, FileRecorderErrorEventArgs e) =>
        _notices!.WriteCriticalNotice(CliMessages.LoggingStopped(e.Detail));


    private int EffectiveReconnectTimeoutMs() =>
        _options.ReconnectTimeoutMs ?? (_isInteractive ? 0 : 30_000);

    private VtPolicy EffectiveVtPolicy() =>
        _options.Vt ?? (_console.StdoutKind == ConsoleHandleKind.Disk ? VtPolicy.Raw : VtPolicy.Safe);


    private static string EncodingName(TextEncodingKind encoding) => encoding switch
    {
        TextEncodingKind.Gbk => "gbk",
        TextEncodingKind.Gb18030 => "gb18030",
        TextEncodingKind.Ascii => "ascii",
        _ => "utf8",
    };

    private static RecordingFormat MapLogFormat(CliLogFormat? format) => format switch
    {
        CliLogFormat.Hex => RecordingFormat.TimestampedHexLog,
        CliLogFormat.Raw => RecordingFormat.RawBinary,
        _ => RecordingFormat.TimestampedTextLog,
    };
}
