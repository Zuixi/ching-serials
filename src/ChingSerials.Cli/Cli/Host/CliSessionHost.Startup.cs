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

    private async Task<StartupOutcome> ResolveStartupAsync(DateTimeOffset? waitDeadline, CancellationToken ct)
    {
        var initialPorts = _discovery.GetPorts();
        var target = PortTargetResolver.Classify(_options.Target, initialPorts);
        if (target.Kind == TargetKind.Empty)
        {
            _notices!.WriteError(CliMessages.PortNotFound(DisplayTarget()));
            return StartupOutcome.Failure(ExitCode.PortNotFound);
        }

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
            var resolution = PortTargetResolver.Resolve(target, initialPorts, lastFingerprint);

            if (resolution.Status == TargetResolutionStatus.NotFound && wait)
            {
                if (!EnsureConsoleModeEntered())
                {
                    return StartupOutcome.Failure(ExitCode.Error);
                }

                if (_isInteractive)
                {
                    EnsureInteractiveReaderStarted(ct);
                }

                resolution = await WaitForTargetAsync(target, lastFingerprint, waitDeadline, ct).ConfigureAwait(false);
                if (Volatile.Read(ref _shutdownRequested) != 0 || ct.IsCancellationRequested)
                {
                    var cancelCode = Volatile.Read(ref _requestedExit) >= 0
                        ? CurrentExitCode()
                        : ExitCode.Interrupted;
                    return StartupOutcome.Failure(cancelCode);
                }
            }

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
        DateTimeOffset? deadline,
        CancellationToken ct)
    {
        _discovery.StartWatching();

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
            catch (ObjectDisposedException)
            {
                // Wait already ended.
            }
        }

        _discovery.PortsChanged += Handler;
        try
        {
            while (true)
            {
                if (ct.IsCancellationRequested || Volatile.Read(ref _shutdownRequested) != 0)
                {
                    return new TargetResolution(TargetResolutionStatus.NotFound, null, Array.Empty<PortDescriptor>());
                }

                var resolution = PortTargetResolver.Resolve(target, _discovery.GetPorts(), lastFingerprint);
                if (resolution.Status is TargetResolutionStatus.Ambiguous or TargetResolutionStatus.NoLastDevice)
                {
                    return resolution;
                }

                if (resolution.Status == TargetResolutionStatus.Resolved)
                {
                    // Spec 13 §3.6: wait the 300 ms driver settle delay and re-resolve after arrival.
                    await Task.Delay(_driverSettleDelay, _timeProvider, ct).ConfigureAwait(false);
                    var settled = PortTargetResolver.Resolve(target, _discovery.GetPorts(), lastFingerprint);
                    if (settled.Status != TargetResolutionStatus.NotFound)
                    {
                        return settled;
                    }
                }

                if (deadline is { } expiresAt && _timeProvider.GetUtcNow() >= expiresAt)
                {
                    return new TargetResolution(TargetResolutionStatus.NotFound, null, Array.Empty<PortDescriptor>());
                }

                await WaitForNextTickAsync(signal, deadline, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return new TargetResolution(TargetResolutionStatus.NotFound, null, Array.Empty<PortDescriptor>());
        }
        finally
        {
            _discovery.PortsChanged -= Handler;
        }
    }

    private async Task WaitForNextTickAsync(
        SemaphoreSlim signal,
        DateTimeOffset? deadline,
        CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(1);
        if (deadline is { } expiresAt)
        {
            var remaining = expiresAt - _timeProvider.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            if (remaining < delay)
            {
                delay = remaining;
            }
        }

        using var iterationCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var signalTask = signal.WaitAsync(iterationCts.Token);
        var delayTask = Task.Delay(delay, _timeProvider, iterationCts.Token);
        await Task.WhenAny(signalTask, delayTask).ConfigureAwait(false);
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

    /// <summary>
    /// Fast, side-effect-free validation of <c>--log</c> before discovery or <c>--wait</c>:
    /// rejects an existing directory or existing file without <c>--log-overwrite</c> immediately (C1).
    /// </summary>
    private bool ValidateLogPathPreconditions()
    {
        if (_options.LogPath is null)
        {
            return true;
        }

        _logPath = Path.GetFullPath(_options.LogPath);
        if (Directory.Exists(_logPath))
        {
            _notices!.WriteError(CliMessages.LogPathIsDirectory(_logPath));
            return false;
        }

        if (!_options.LogOverwrite && File.Exists(_logPath))
        {
            _notices!.WriteError(CliMessages.LogFileExists(_logPath));
            return false;
        }

        return true;
    }

    /// <summary>
    /// Creates any missing parent directory (C3) and atomically reserves the target file when
    /// <c>--log-overwrite</c> is not set, closing the TOCTOU window before <c>FileRecorderTap</c> opens it.
    /// </summary>
    private bool ReserveLogPath(out ExitCode exitCode)
    {
        exitCode = ExitCode.Success;
        if (_logPath is null)
        {
            return true;
        }

        if (Directory.Exists(_logPath))
        {
            _notices!.WriteError(CliMessages.LogPathIsDirectory(_logPath));
            exitCode = ExitCode.Usage;
            return false;
        }

        if (_options.LogOverwrite)
        {
            _createdLogFile = !File.Exists(_logPath);
            return true;
        }

        try
        {
            var directory = Path.GetDirectoryName(_logPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            using var reservation = File.OpenHandle(
                _logPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None);
            _createdLogFile = true;
            return true;
        }
        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException)
                                   && (File.Exists(_logPath) || Directory.Exists(_logPath)))
        {
            _notices!.WriteError(Directory.Exists(_logPath)
                ? CliMessages.LogPathIsDirectory(_logPath)
                : CliMessages.LogFileExists(_logPath));
            exitCode = ExitCode.Usage;
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _notices!.WriteError(CliMessages.LogOpenFailed(_logPath, ex.Message));
            exitCode = ExitCode.Error;
            return false;
        }
    }

    private bool EnsureConsoleModeEntered()
    {
        if (_consoleModeEntered)
        {
            return true;
        }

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

            _consoleModeEntered = true;
            return true;
        }

        if (_console.StdoutKind == ConsoleHandleKind.Console)
        {
            _console.EnableConsoleVtOutput();
        }

        _consoleModeEntered = true;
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
            if (_createdLogFile)
            {
                CleanupCreatedLogFile();
            }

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
        DateTimeOffset? deadline,
        CancellationToken ct)
    {
        var wait = _options.Wait || _options.WaitTimeoutMs.HasValue;

        while (true)
        {
            if (ct.IsCancellationRequested || Volatile.Read(ref _shutdownRequested) != 0)
            {
                return Volatile.Read(ref _requestedExit) >= 0 ? CurrentExitCode() : ExitCode.Interrupted;
            }

            try
            {
                await _session!.ConnectAsync(port, config, ct).ConfigureAwait(false);
                return ExitCode.Success;
            }
            catch (OperationCanceledException)
            {
                return Volatile.Read(ref _requestedExit) >= 0 ? CurrentExitCode() : ExitCode.Interrupted;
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

                        var delay = TimeSpan.FromSeconds(1);
                        if (deadline is { } expiresAt)
                        {
                            var remaining = expiresAt - _timeProvider.GetUtcNow();
                            if (remaining <= TimeSpan.Zero)
                            {
                                _notices!.WriteError(CliMessages.PortBusy(port.PortName));
                                return ExitCode.PortBusy;
                            }

                            if (remaining < delay)
                            {
                                delay = remaining;
                            }
                        }

                        try
                        {
                            await Task.Delay(delay, _timeProvider, ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            return Volatile.Read(ref _requestedExit) >= 0 ? CurrentExitCode() : ExitCode.Interrupted;
                        }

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
        _options.Target is null
            ? "(only port)"
            : string.IsNullOrWhiteSpace(_options.Target)
                ? "(empty target)"
                : _options.Target;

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
