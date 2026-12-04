using ChingSerials.Cli.Cli.Args;
using ChingSerials.Cli.Cli.Targets;
using ChingSerials.Cli.Cli.Terminal;
using ChingSerials.Core;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;

namespace ChingSerials.Cli.Cli.Host;

internal sealed partial class CliSessionHost
{
    private void EmitModeNotices()
    {
        if (_console.HasMinttyHint)
        {
            _notices!.WriteNotice(CliMessages.MinttyHint());
        }

        if (!_isInteractive && _options.Echo)
        {
            _notices!.WriteNotice(CliMessages.EchoIgnoredInStream());
        }

        if (_options.Hex && _options.Echo)
        {
            _notices!.WriteNotice(CliMessages.EchoIgnoredWithHex());
        }

        if (_isInteractive && _options.IdleExitMs.HasValue)
        {
            _notices!.WriteNotice(CliMessages.IdleExitIgnored());
        }

        if (_isInteractive && _options.DurationMs.HasValue)
        {
            _notices!.WriteNotice(CliMessages.DurationIgnored());
        }
    }

    private async Task<StartupOutcome> ResolveStartupAsync(CancellationToken ct)
    {
        var target = PortTargetResolver.Classify(_options.Target, _discovery.GetPorts());
        string? lastFingerprint = null;

        ReadOnlyJsonStore? jsonStore = null;
        AppSettingsStore? settingsStore = null;
        DeviceProfileStore? profileStore = null;
        try
        {
            if (!_options.NoProfile)
            {
                jsonStore = new ReadOnlyJsonStore();
                settingsStore = new AppSettingsStore(_storagePaths, jsonStore);
                profileStore = new DeviceProfileStore(_storagePaths, jsonStore);
                await settingsStore.LoadAsync(ct).ConfigureAwait(false);
                await profileStore.LoadAsync(ct).ConfigureAwait(false);
                lastFingerprint = settingsStore.Current.LastDeviceFingerprint;
            }

            var wait = _options.Wait || _options.WaitTimeoutMs.HasValue;
            var resolution = wait
                ? await WaitForTargetAsync(target, lastFingerprint, ct).ConfigureAwait(false)
                : PortTargetResolver.Resolve(target, _discovery.GetPorts(), lastFingerprint);

            switch (resolution.Status)
            {
                case TargetResolutionStatus.NoLastDevice:
                    _notices!.WriteError(CliMessages.NoLastDevice());
                    return StartupOutcome.Failure(ExitCode.PortNotFound);

                case TargetResolutionStatus.Ambiguous:
                    _notices!.WriteError(CliMessages.Generic(
                        $"target '{DisplayTarget()}' is ambiguous; specify one of: {DescribeCandidates(resolution.Candidates)}."));
                    return StartupOutcome.Failure(ExitCode.PortNotFound);

                case TargetResolutionStatus.NotFound:
                    _notices!.WriteError(CliMessages.PortNotFound(DisplayTarget()));
                    return StartupOutcome.Failure(ExitCode.PortNotFound);
            }

            var port = resolution.Port!;
            var profile = profileStore?.FindByFingerprint(port.Identity.Fingerprint);
            return StartupOutcome.Ok(target, port, profile);
        }
        finally
        {
            profileStore?.Dispose();
            settingsStore?.Dispose();
        }
    }

    private async Task<TargetResolution> WaitForTargetAsync(
        TargetSpec target,
        string? lastFingerprint,
        CancellationToken ct)
    {
        _discovery.StartWatching();

        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var signal = new SemaphoreSlim(0, 1_024);
        void Handler(object? sender, PortsChangedEventArgs e)
        {
            try
            {
                if (signal.CurrentCount == 0)
                {
                    signal.Release();
                }
            }
            catch (SemaphoreFullException)
            {
                // A wake is already pending.
            }
        }

        _discovery.PortsChanged += Handler;
        var exitSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var router = new InputRouter((char)_options.Escape.Value, commandKey: null, _timeProvider);
        var thread = StartWaitReader(router, waitCts, exitSource);
        var deadline = _options.WaitTimeoutMs is > 0
            ? _timeProvider.GetUtcNow() + TimeSpan.FromMilliseconds(_options.WaitTimeoutMs.Value)
            : (DateTimeOffset?)null;

        try
        {
            while (true)
            {
                if (ct.IsCancellationRequested)
                {
                    return new TargetResolution(TargetResolutionStatus.NotFound, null, Array.Empty<PortDescriptor>());
                }

                var resolution = PortTargetResolver.Resolve(target, _discovery.GetPorts(), lastFingerprint);
                if (resolution.Status != TargetResolutionStatus.NotFound)
                {
                    return resolution;
                }

                if (exitSource.Task.IsCompleted)
                {
                    return resolution;
                }

                if (deadline is { } expiresAt && _timeProvider.GetUtcNow() >= expiresAt)
                {
                    return resolution;
                }

                await WaitForNextTickAsync(signal, exitSource, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _discovery.PortsChanged -= Handler;
            waitCts.Cancel();
            _console.CancelPendingRead();
            thread.Join(ReaderJoinBudgetMs);
        }
    }

    private async Task WaitForNextTickAsync(
        SemaphoreSlim signal,
        TaskCompletionSource<bool> exitSource,
        CancellationToken ct)
    {
        using var iterationCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var signalTask = signal.WaitAsync(iterationCts.Token);
        var delayTask = Task.Delay(TimeSpan.FromSeconds(1), _timeProvider, iterationCts.Token);
        await Task.WhenAny(signalTask, delayTask, exitSource.Task).ConfigureAwait(false);
        iterationCts.Cancel();
        try
        {
            await signalTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancelled by the iteration scope.
        }

        try
        {
            await delayTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancelled by the iteration scope.
        }
    }

    private Thread StartWaitReader(
        InputRouter router,
        CancellationTokenSource waitCts,
        TaskCompletionSource<bool> exitSource)
    {
        var buffer = new char[1_024];
        var thread = new Thread(() =>
        {
            while (!waitCts.IsCancellationRequested)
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

                IReadOnlyList<InputAction> actions;
                lock (router.SyncRoot)
                {
                    actions = router.ProcessChunk(buffer.AsSpan(0, read));
                }

                foreach (var action in actions)
                {
                    if (action.Kind == InputActionKind.Exit)
                    {
                        exitSource.TrySetResult(true);
                        return;
                    }
                }
            }
        })
        {
            IsBackground = true,
            Name = "cserial-wait-reader",
        };

        thread.Start();
        return thread;
    }

    private bool CheckLogPath(CancellationToken ct)
    {
        if (_options.LogPath is null)
        {
            return true;
        }

        _logPath = Path.GetFullPath(_options.LogPath);
        if (Directory.Exists(_logPath))
        {
            _notices!.WriteError(CliMessages.LogPathIsDirectory(_logPath));
            RequestShutdown(ExitCode.Usage);
            return false;
        }

        if (_options.LogOverwrite)
        {
            _createdLogFile = !File.Exists(_logPath);
            return true;
        }

        try
        {
            using var reservation = new FileStream(
                _logPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Read);
            _createdLogFile = true;
            return true;
        }
        catch (IOException) when (File.Exists(_logPath) || Directory.Exists(_logPath))
        {
            _notices!.WriteError(CliMessages.LogFileExists(_logPath));
            RequestShutdown(ExitCode.Usage);
            return false;
        }
        catch (UnauthorizedAccessException ex)
        {
            _notices!.WriteError(CliMessages.LogOpenFailed(_logPath, ex.Message));
            RequestShutdown(ExitCode.Error);
            return false;
        }
        catch (IOException ex)
        {
            _notices!.WriteError(CliMessages.LogOpenFailed(_logPath, ex.Message));
            RequestShutdown(ExitCode.Error);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _notices!.WriteError(CliMessages.LogOpenFailed(_logPath, ex.Message));
            RequestShutdown(ExitCode.Error);
            return false;
        }
    }

    private bool EnterConsoleMode()
    {
        if (_isInteractive)
        {
            if (!_console.TryEnterRawMode(
                    enableStdoutVt: _console.StdoutKind == ConsoleHandleKind.Console,
                    enableStderrVt: _console.StderrKind == ConsoleHandleKind.Console,
                    out var error))
            {
                _notices!.WriteError(error ?? CliMessages.UnsupportedConsole());
                return false;
            }

            return true;
        }

        if (_console.StdoutKind == ConsoleHandleKind.Console)
        {
            _console.EnableConsoleVtOutput();
        }

        return true;
    }

    private void CreateSession(MergedConfig config)
    {
        _session = new PortSession(_transportFactory, _discovery, new ChecksumRegistry());
        _session.Frames.SetCapacity(256, 262_144);
        _session.UpdateFraming(new FramingOptions(FramingMode.Immediate), ReceiveViewMode.Text);
        _session.AutoReconnectEnabled = false;

        _rxTap = new CliRxTap(() => _outputPump?.SignalUpstreamLoss());
        _session.AttachTap(_rxTap);
        _pinState.ActiveDtr = config.SerialConfig.InitialDtr;
        _pinState.ActiveRts = config.SerialConfig.InitialRts;
    }

    private async Task<bool> StartRecorderAsync(MergedConfig config, CancellationToken ct)
    {
        if (_logPath is null)
        {
            return true;
        }

        _recorder = _recorderFactory();
        try
        {
            await _recorder.StartAsync(
                _logPath,
                MapLogFormat(_options.LogFormat),
                config.Encoding,
                ct).ConfigureAwait(false);
            _recorderStarted = true;
            _recorder.ErrorOccurred += OnRecorderError;
            _session!.AttachTap(_recorder);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (_createdLogFile)
            {
                CleanupCreatedLogFile();
            }

            _notices!.WriteError(CliMessages.LogOpenFailed(_logPath, ex.Message));
            return false;
        }
    }

    private async Task<ExitCode> ConnectWithWaitAsync(
        PortDescriptor port,
        SerialConfig config,
        CancellationToken ct)
    {
        var wait = _options.Wait || _options.WaitTimeoutMs.HasValue;
        var deadline = _options.WaitTimeoutMs is > 0
            ? _timeProvider.GetUtcNow() + TimeSpan.FromMilliseconds(_options.WaitTimeoutMs.Value)
            : (DateTimeOffset?)null;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await _session!.ConnectAsync(port, config, ct).ConfigureAwait(false);
                return ExitCode.Success;
            }
            catch (OperationCanceledException)
            {
                return CurrentExitCode();
            }
            catch (SerialTransportException ex)
            {
                switch (ex.Kind)
                {
                    case SerialErrorKind.InvalidConfig:
                        _notices!.WriteError(CliMessages.InvalidSerialConfig(ex.Message));
                        return ExitCode.InvalidConfig;

                    case SerialErrorKind.PortNotFound:
                        _notices!.WriteError(CliMessages.PortNotFound(port.PortName));
                        return ExitCode.PortNotFound;

                    case var kind when (kind is SerialErrorKind.PortBusy or SerialErrorKind.AccessDenied) && wait:
                        _notices!.WriteThrottled(
                            "port-busy",
                            CliMessages.PortBusyWaiting(port.PortName),
                            _inputNoticeThrottle);
                        if (deadline is { } expiresAt && _timeProvider.GetUtcNow() >= expiresAt)
                        {
                            _notices!.WriteError(CliMessages.PortBusy(port.PortName));
                            return ExitCode.PortBusy;
                        }

                        await Task.Delay(TimeSpan.FromSeconds(1), _timeProvider, ct).ConfigureAwait(false);
                        continue;

                    case var kind when kind is SerialErrorKind.PortBusy or SerialErrorKind.AccessDenied:
                        _notices!.WriteError(CliMessages.PortBusy(port.PortName));
                        return ExitCode.PortBusy;

                    default:
                        _notices!.WriteError(CliMessages.Generic(ex.Message));
                        return ExitCode.Error;
                }
            }
        }
    }


    private string DisplayTarget() =>
        string.IsNullOrWhiteSpace(_options.Target) ? "(only port)" : _options.Target;

    private static string DescribeCandidates(IReadOnlyList<PortDescriptor> candidates) =>
        string.Join(", ", candidates.Select(static port => port.PortName));


    private void CleanupCreatedLogFile()
    {
        if (!_createdLogFile || _logPath is null)
        {
            return;
        }

        try
        {
            File.Delete(_logPath);
        }
        catch (IOException)
        {
            // C3 allows the reserved file to remain on a best-effort cleanup failure.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort.
        }
    }

    private readonly record struct StartupOutcome(
        bool Success,
        ExitCode ExitCode,
        TargetSpec? Target,
        PortDescriptor? Port,
        DeviceProfile? Profile)
    {
        public static StartupOutcome Failure(ExitCode code) => new(false, code, null, null, null);

        public static StartupOutcome Ok(TargetSpec target, PortDescriptor port, DeviceProfile? profile) =>
            new(true, ExitCode.Success, target, port, profile);
    }
}
