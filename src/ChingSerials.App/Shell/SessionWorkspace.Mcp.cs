using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;

namespace ChingSerials.App.Shell;

/// <summary>
/// M11.4 per-tab MCP ownership: a lazily created <c>mcp-interactive-sequence</c> runner, the
/// <c>_mcpWriteLock → _txGate</c> arbitration envelope, the <c>ReleasedForFlash</c> state machine and
/// the device-bound per-tab grant. All decision logic is delegated to <see cref="McpTabArbiter"/>.
/// </summary>
public sealed partial class SessionWorkspace
{
    private const string McpRunnerTapId = "mcp-interactive-sequence";

    private readonly McpOperationCoordinator _mcpOperationCoordinator;
    private readonly IPortDiscoveryService _portDiscovery;
    private readonly IMcpSettingsStore _mcpSettingsStore;
    private readonly Lock _mcpStateLock = new();
    private readonly SemaphoreSlim _mcpWriteLock = new(1, 1);

    private InteractiveSequenceRunner? _mcpSequenceRunner;
    private int _mcpWriteActive;
    private int _mcpOperationsInFlight;
    private int _manualTxLockSource;
    private bool _isMcpAuthorized;
    private string? _authorizedDeviceFingerprint;
    private ReleasedForFlashSnapshot? _releasedSnapshot;
    private bool _mcpDisposed;

    public bool IsMcpAuthorized
    {
        get
        {
            lock (_mcpStateLock)
            {
                return _isMcpAuthorized;
            }
        }
    }

    public string? AuthorizedDeviceFingerprint
    {
        get
        {
            lock (_mcpStateLock)
            {
                return _authorizedDeviceFingerprint;
            }
        }
    }

    public event EventHandler? McpStateChanged;

    public bool IsMcpOperationActive =>
        Volatile.Read(ref _mcpOperationsInFlight) != 0
        || (_mcpSequenceRunner?.Status.Mode ?? SequenceRunMode.Idle) != SequenceRunMode.Idle;

    public bool IsManualTxBlockedByMcp =>
        Volatile.Read(ref _mcpWriteActive) != 0
        || (_mcpSequenceRunner?.Status.Mode ?? SequenceRunMode.Idle) != SequenceRunMode.Idle;

    public bool IsReleasedForFlash => Volatile.Read(ref _releasedSnapshot) is not null;

    public string? ReleasedForFlashPortName => Volatile.Read(ref _releasedSnapshot)?.Port.PortName;

    public void SetMcpAuthorized(bool enabled, string? deviceFingerprint = null)
    {
        if (enabled && string.IsNullOrWhiteSpace(deviceFingerprint))
        {
            // A per-tab grant must always be bound to a concrete device; an unbound badge would
            // authorize whatever device happens to be connected later (Spec 12 §3.2).
            enabled = false;
        }

        bool changed;
        lock (_mcpStateLock)
        {
            var normalized = enabled ? deviceFingerprint : null;
            changed = _isMcpAuthorized != enabled
                || !string.Equals(_authorizedDeviceFingerprint, normalized, StringComparison.OrdinalIgnoreCase);
            _isMcpAuthorized = enabled;
            _authorizedDeviceFingerprint = normalized;
        }

        if (!changed)
        {
            return;
        }

        if (!enabled)
        {
            _mcpOperationCoordinator.CancelTabOperation(TabId, "revoked");
            StopMcpRunnerForRevocation();
        }

        McpStateChanged?.Invoke(this, EventArgs.Empty);
        TabMetadataChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task<AgentResult<long>> AppendMcpNoteAsync(string text, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var normalized = (text ?? string.Empty).Trim();
        if (normalized.Length == 0)
        {
            return Task.FromResult(
                AgentResult<long>.Fail(McpErrorCodes.InvalidArgument, "The note text must not be empty."));
        }

        Session.AppendMarker($"marker:agent_note:{normalized}", FrameOrigin.Mcp);
        return Task.FromResult(AgentResult<long>.Ok(Session.Frames.LatestSequenceId));
    }

    public async Task<AgentResult<SendOutcome>> SendFromMcpAsync(
        SendRequest request,
        int? wireByteCount = null,
        McpRequestContext? mcpContext = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var begin = await BeginMcpOperationAsync(McpTabOperationKind.PlainSend, null, mcpContext, ct)
            .ConfigureAwait(false);
        if (!begin.Allowed)
        {
            return AgentResult<SendOutcome>.Fail(
                begin.ErrorCode,
                begin.Message ?? begin.ErrorCode,
                begin.ConflictSource);
        }

        await using var op = begin.Entry!;
        try
        {
            var config = Session.CurrentConfig;
            var byteCount = wireByteCount ?? EstimateWireBytes(request);
            var timeoutMs = WireTimeEstimator.ComputeWriteTimeoutMs(byteCount, config);
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(op.Token);
            writeCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(timeoutMs, int.MaxValue)));

            var outcome = await Session
                .SendWithResultAsync(request with { Origin = FrameOrigin.Mcp }, writeCts.Token)
                .ConfigureAwait(false);

            return AgentResult<SendOutcome>.Ok(outcome);
        }
        catch (OperationCanceledException) when (op.Token.IsCancellationRequested)
        {
            return McpCancelled<SendOutcome>("The MCP operation was cancelled.");
        }
        catch (OperationCanceledException)
        {
            return AgentResult<SendOutcome>.FailWithValue(
                McpErrorCodes.SendTimeout,
                "The serial write timed out; the bytes may have been transmitted.",
                new SendOutcome(0, 0));
        }
        catch (SerialTransportException ex)
        {
            return AgentResult<SendOutcome>.Fail(MapTransportError(ex), ex.Message);
        }
    }

    public async Task<AgentResult<SequenceStepResult>> SendAndExpectFromMcpAsync(
        SequenceStep sequenceStep,
        McpRequestContext? mcpContext = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sequenceStep);

        var begin = await BeginMcpOperationAsync(McpTabOperationKind.SendAndExpect, null, mcpContext, ct)
            .ConfigureAwait(false);
        if (!begin.Allowed)
        {
            return AgentResult<SequenceStepResult>.Fail(
                begin.ErrorCode,
                begin.Message ?? begin.ErrorCode,
                begin.ConflictSource);
        }

        await using var op = begin.Entry!;
        var runner = EnsureMcpRunner();
        if (runner is null)
        {
            return AgentResult<SequenceStepResult>.Fail(
                McpErrorCodes.Cancelled,
                "The tab is shutting down.");
        }

        try
        {
            var result = await runner
                .ExecuteStepAsync(Session, sequenceStep, FrameOrigin.Mcp, op.Token)
                .ConfigureAwait(false);

            return MapStepResult(result);
        }
        catch (OperationCanceledException)
        {
            return McpCancelled<SequenceStepResult>("The MCP operation was cancelled.");
        }
        catch (SerialTransportException ex)
        {
            return AgentResult<SequenceStepResult>.Fail(MapTransportError(ex), ex.Message);
        }
    }

    public async Task<AgentResult<SequenceRunCompletion>> RunSequenceFromMcpAsync(
        SequenceDefinition sequence,
        IProgress<InteractiveSequenceStatus>? progress = null,
        McpRequestContext? mcpContext = null,
        int? totalTimeoutMs = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sequence);

        var begin = await BeginMcpOperationAsync(McpTabOperationKind.RunSequence, null, mcpContext, ct)
            .ConfigureAwait(false);
        if (!begin.Allowed)
        {
            return AgentResult<SequenceRunCompletion>.Fail(
                begin.ErrorCode,
                begin.Message ?? begin.ErrorCode,
                begin.ConflictSource);
        }

        await using var op = begin.Entry!;
        var runner = EnsureMcpRunner();
        if (runner is null)
        {
            return AgentResult<SequenceRunCompletion>.Fail(
                McpErrorCodes.Cancelled,
                "The tab is shutting down.");
        }

        void OnStatusChanged(object? sender, InteractiveSequenceStatus status) => progress?.Report(status);

        using var timeoutCts = totalTimeoutMs is int ms ? new CancellationTokenSource(ms) : null;
        using var runCts = timeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(op.Token, timeoutCts.Token)
            : null;
        var runToken = runCts?.Token ?? op.Token;

        runner.StatusChanged += OnStatusChanged;
        try
        {
            var handle = await runner
                .StartTrackedAsync(Session, sequence, FrameOrigin.Mcp, runToken)
                .ConfigureAwait(false);

            var completion = await handle.Completion.WaitAsync(runToken).ConfigureAwait(false);
            return AgentResult<SequenceRunCompletion>.Ok(completion);
        }
        catch (OperationCanceledException) when (timeoutCts is { IsCancellationRequested: true }
            && !op.Token.IsCancellationRequested)
        {
            var partialStatus = runner.Status;
            await SafeStopMcpRunnerAsync().ConfigureAwait(false);
            return AgentResult<SequenceRunCompletion>.FailWithValue(
                McpErrorCodes.Cancelled,
                "The MCP sequence reached total_timeout_ms.",
                new SequenceRunCompletion(partialStatus, WasStoppedExternally: false, WasDisconnected: false),
                conflictSource: "total_timeout");
        }
        catch (OperationCanceledException)
        {
            await SafeStopMcpRunnerAsync().ConfigureAwait(false);
            return McpCancelled<SequenceRunCompletion>("The MCP sequence was cancelled.");
        }
        catch (SerialTransportException ex)
        {
            return AgentResult<SequenceRunCompletion>.Fail(MapTransportError(ex), ex.Message);
        }
        finally
        {
            runner.StatusChanged -= OnStatusChanged;
        }
    }

    public async Task<AgentResult<ConnectionOperationResult>> ReconnectFromFlashBannerAsync(
        CancellationToken ct = default)
    {
        // User-initiated banner reconnect always wins and must not be blocked by Emergency Pause or MCP locks.
        await CancelActiveMcpOperationForUserAsync("user_connect").ConfigureAwait(false);
        try
        {
            return await ReconnectFromMcpAsync(
                new McpConnectionRequest(McpConnectionAction.Reconnect, TabId: TabId, WaitForPortMs: 10_000),
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return AgentResult<ConnectionOperationResult>.Fail(
                McpErrorCodes.Cancelled,
                "Reconnect was cancelled.");
        }
        catch (SerialTransportException ex)
        {
            return AgentResult<ConnectionOperationResult>.Fail(MapTransportError(ex), ex.Message);
        }
    }

    private async Task<McpOperationBeginResult> BeginMcpOperationAsync(
        McpTabOperationKind kind,
        McpTabArbitrationOptions? options,
        McpRequestContext? mcpContext,
        CancellationToken ct)
    {
        var decision = McpTabArbiter.Evaluate(CreateArbiterState(), kind, options);
        if (!decision.Allowed)
        {
            return McpOperationBeginResult.Failure(decision.ErrorCode, null, decision.ConflictSource);
        }

        if (decision.MustCancelActiveMcpFirst)
        {
            await CancelActiveMcpOperationForUserAsync(McpTabArbiter.ConflictMcpOperation).ConfigureAwait(false);
        }

        var waitMs = decision.McpLockWaitMs;
        bool lockAcquired;
        try
        {
            lockAcquired = await _mcpWriteLock
                .WaitAsync(TimeSpan.FromMilliseconds(Math.Max(0, waitMs)), ct)
                .ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return McpOperationBeginResult.Failure(McpErrorCodes.Cancelled, "The tab is closing.", null);
        }

        if (!lockAcquired)
        {
            return McpOperationBeginResult.Failure(
                McpErrorCodes.TabBusy,
                "Another MCP operation is already in progress on this tab.",
                McpTabArbiter.ConflictMcpOperation);
        }

#pragma warning disable CA2000 // Ownership transfers to the caller via McpOperationBeginResult.
        var entry = new McpOperationEntry(this, decision.SetsMcpWriteActive);
#pragma warning restore CA2000
        TxArbitrationLease? gateLease = null;
        try
        {
            gateLease = await TryEnterTxGateAsync(waitMs, ct).ConfigureAwait(false);
            if (gateLease is null)
            {
                entry.AbortBeforeActivation();
                return McpOperationBeginResult.Failure(
                    McpErrorCodes.TabBusy,
                    "A user transmit operation is in progress on this tab.",
                    ActiveConflictSource() ?? McpTabArbiter.ConflictUserSequence);
            }

            var fresh = McpTabArbiter.Evaluate(CreateArbiterState(), kind, options);
            if (!fresh.Allowed)
            {
                entry.AbortBeforeActivation();
                return McpOperationBeginResult.Failure(fresh.ErrorCode, null, fresh.ConflictSource);
            }

            if (fresh.MustStopNonInteractiveAutomation)
            {
                await PeriodicSender.StopAsync().ConfigureAwait(false);
                await SequenceRunner.StopAsync().ConfigureAwait(false);
                await StopModbusAndDrainInFlightAsync().ConfigureAwait(false);
                AutoReply.IsEnabled = false;
            }

            entry.Activate(
                mcpContext?.ConnectionId ?? $"tab-{TabId:N}",
                (mcpContext?.IsHttp ?? false) || mcpContext?.Transport == McpTransportKind.StreamableHttp,
                ct);
            return McpOperationBeginResult.Success(entry);
        }
        catch
        {
            entry.AbortBeforeActivation();
            throw;
        }
        finally
        {
            gateLease?.Dispose();
        }
    }

    private McpTabArbitrationState CreateArbiterState() =>
        new(
            Session.State,
            IsReleasedForFlash,
            InteractiveSequenceRunner.Status.Mode,
            _mcpSequenceRunner?.Status.Mode ?? SequenceRunMode.Idle,
            PeriodicSender.Status.IsRunning,
            SequenceRunner.Status.IsRunning,
            AutoReply.Status.IsEnabled,
            Volatile.Read(ref _mcpWriteActive) != 0,
            IsMcpOperationActive,
            IsModbusActive);

    private string? ActiveConflictSource()
    {
        if (InteractiveSequenceRunner.Status.Mode != SequenceRunMode.Idle)
        {
            return McpTabArbiter.ConflictUserSequence;
        }

        if (IsModbusActive)
        {
            return McpTabArbiter.ConflictModbus;
        }

        if (PeriodicSender.Status.IsRunning)
        {
            return McpTabArbiter.ConflictPeriodic;
        }

        if (SequenceRunner.Status.IsRunning)
        {
            return McpTabArbiter.ConflictQuickSequence;
        }

        return AutoReply.Status.IsEnabled ? McpTabArbiter.ConflictAutoReply : null;
    }

    private async Task<TxArbitrationLease?> TryEnterTxGateAsync(int waitMs, CancellationToken ct)
    {
        if (_txGate.IsDisposed)
        {
            return null;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // _txGate is only ever held for a short in-memory transition (never across I/O); avoid a
        // 1 ms timer that can expire before the uncontended wait even starts under scheduler load.
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(250, waitMs)));
        try
        {
            return await _txGate.TryEnterAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private InteractiveSequenceRunner? EnsureMcpRunner()
    {
        lock (_mcpStateLock)
        {
            if (_mcpDisposed)
            {
                return null;
            }

            if (_mcpSequenceRunner is not null)
            {
                return _mcpSequenceRunner;
            }

            var runner = new InteractiveSequenceRunner(McpRunnerTapId);
            runner.StatusChanged += OnMcpRunnerStatusChanged;
            _mcpSequenceRunner = runner;
            Session.AttachTap(runner);
            return runner;
        }
    }

    private void OnMcpRunnerStatusChanged(object? sender, InteractiveSequenceStatus status) =>
        RecomputeManualTxBlocked();

    private void RecomputeManualTxBlocked()
    {
        var userActive = InteractiveSequenceRunner.Status.Mode != SequenceRunMode.Idle;
        var mcpActive = (_mcpSequenceRunner?.Status.Mode ?? SequenceRunMode.Idle) != SequenceRunMode.Idle
            || Volatile.Read(ref _mcpWriteActive) != 0;
        var blocked = McpTabArbiter.ComputeManualTxBlocked(
            InteractiveSequenceRunner.Status.Mode,
            _mcpSequenceRunner?.Status.Mode ?? SequenceRunMode.Idle,
            Volatile.Read(ref _mcpWriteActive) != 0);

        var next = blocked ? 1 : 0;
        var nextSource = mcpActive ? 2 : (userActive ? 1 : 0);
        var prevBlocked = Interlocked.Exchange(ref _manualTxBlocked, next);
        var prevSource = Interlocked.Exchange(ref _manualTxLockSource, nextSource);
        if (prevBlocked == next && prevSource == nextSource)
        {
            return;
        }

        ManualTxBlockedChanged?.Invoke(this, blocked);
    }

    private void CancelActiveMcpOperationForUser(string conflictSource)
    {
        if (!IsMcpOperationActive && !_mcpSettingsStore.Current.IsEnabled)
        {
            return;
        }

        _mcpOperationCoordinator.CancelTabOperation(TabId, conflictSource);
        if (_mcpSequenceRunner is { } runner)
        {
            runner.StopAsync().Forget();
        }
    }

    private async Task CancelActiveMcpOperationForUserAsync(string conflictSource)
    {
        CancelActiveMcpOperationForUser(conflictSource);
        await SafeStopMcpRunnerAsync().ConfigureAwait(false);
    }

    private async Task SafeStopMcpRunnerAsync()
    {
        var runner = _mcpSequenceRunner;
        if (runner is null)
        {
            return;
        }

        try
        {
            await runner.StopAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Disposed during teardown.
        }
    }

    private void StopMcpRunnerForRevocation()
    {
        if (_mcpSequenceRunner is { } runner)
        {
            runner.StopAsync().Forget();
        }
    }

    private void BeginManualConnect()
    {
        CancelActiveMcpOperationForUser("user_connect");
        if (IsReleasedForFlash)
        {
            ClearReleasedForFlashState(releaseLease: true);
        }
    }

    private void OnManualConnectSucceeded()
    {
        var fingerprint = Session.CurrentPort?.Identity.Fingerprint;
        if (!IsMcpAuthorized)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(AuthorizedDeviceFingerprint))
        {
            // Defensive bind-or-revoke: older badges or races may leave an enabled grant with no
            // fingerprint. Bind it to the live device, or revoke when nothing is connected.
            SetMcpAuthorized(!string.IsNullOrWhiteSpace(fingerprint), fingerprint);
            return;
        }

        if (!string.Equals(AuthorizedDeviceFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            // The badged tab now hosts a different physical device: the user must re-authorize.
            SetMcpAuthorized(false);
        }
    }

    private void ClearReleasedForFlashState(bool releaseLease)
    {
        var snapshot = Interlocked.Exchange(ref _releasedSnapshot, null);
        if (snapshot is null)
        {
            return;
        }

        Session.AutoReconnectEnabled = snapshot.PreviousAutoReconnect;

        if (releaseLease)
        {
            string? leased;
            lock (_stateLock)
            {
                leased = _leasedPort;
                _leasedPort = null;
                _pendingReconnectLeasePort = null;
            }

            if (!string.IsNullOrWhiteSpace(leased))
            {
                _leaseRegistry.Release(leased, TabId);
            }

            _leaseRegistry.ReleaseAllForTab(TabId);
        }

        TabMetadataChanged?.Invoke(this, EventArgs.Empty);
    }

    private static void InitializeMcpIntegration()
    {
    }

    private async Task DisposeMcpIntegrationAsync()
    {
        InteractiveSequenceRunner? runner;
        lock (_mcpStateLock)
        {
            if (_mcpDisposed)
            {
                return;
            }

            _mcpDisposed = true;
            runner = _mcpSequenceRunner;
            _mcpSequenceRunner = null;
        }

        _mcpOperationCoordinator.RemoveTab(TabId);

        if (runner is not null)
        {
            runner.StatusChanged -= OnMcpRunnerStatusChanged;
            try
            {
                await runner.StopAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }

            Session.DetachTap(runner.Id);
            await runner.DisposeAsync().ConfigureAwait(false);
        }

        Interlocked.Exchange(ref _releasedSnapshot, null);

        // Drain any unwinding MCP operation before disposing the lock.
        var drained = false;
        try
        {
            drained = await _mcpWriteLock.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        if (drained)
        {
            _mcpWriteLock.Release();
        }

        _mcpWriteLock.Dispose();
    }

    private AgentResult<SequenceStepResult> MapStepResult(SequenceStepResult result) =>
        result.State switch
        {
            SequenceStepState.FailedTimeout => AgentResult<SequenceStepResult>.FailWithValue(
                McpErrorCodes.ExpectTimeout,
                "The expected response was not received before the timeout.",
                result),
            SequenceStepState.FailedQueueOverflow => AgentResult<SequenceStepResult>.Fail(
                McpErrorCodes.WaitOverflow,
                "Frames were lost before the expected response was observed."),
            SequenceStepState.FailedTransport => AgentResult<SequenceStepResult>.Fail(
                McpErrorCodes.TransportError,
                "The serial transport failed while running the step."),
            SequenceStepState.Cancelled => McpCancelled<SequenceStepResult>(
                "The MCP operation was cancelled."),
            _ => AgentResult<SequenceStepResult>.Ok(result),
        };

    /// <summary>
    /// Spec 12 §3.3/§4: a pause surfaces <c>PAUSED</c>; any other cancellation carries the recorded
    /// user-wins conflict source so the agent can see why it was preempted.
    /// </summary>
    private AgentResult<T> McpCancelled<T>(string message) =>
        _mcpOperationCoordinator.IsEmergencyPaused
            ? AgentResult<T>.Fail(McpErrorCodes.Paused, "MCP is paused.")
            : AgentResult<T>.Fail(
                McpErrorCodes.Cancelled,
                message,
                _mcpOperationCoordinator.GetTabConflictSource(TabId));

    private static string MapTransportError(SerialTransportException exception) =>
        exception.Kind switch
        {
            SerialErrorKind.PortBusy or SerialErrorKind.AccessDenied => McpErrorCodes.PortBusy,
            SerialErrorKind.PortNotFound or SerialErrorKind.DeviceRemoved => McpErrorCodes.PortNotFound,
            SerialErrorKind.Timeout => McpErrorCodes.SendTimeout,
            SerialErrorKind.InvalidConfig => McpErrorCodes.InvalidArgument,
            _ => McpErrorCodes.TransportError,
        };

    private static int EstimateWireBytes(SendRequest request) =>
        request.RawInput?.Length ?? 0;

    private sealed record ReleasedForFlashSnapshot(
        PortDescriptor Port,
        DeviceIdentity Identity,
        SerialConfig Config,
        PinSignals Pins,
        bool PreviousAutoReconnect,
        DateTimeOffset ReleasedAtUtc);

    private sealed record McpOperationBeginResult(
        McpOperationEntry? Entry,
        string ErrorCode,
        string? Message,
        string? ConflictSource)
    {
        public bool Allowed => Entry is not null;

        public static McpOperationBeginResult Success(McpOperationEntry entry) =>
            new(entry, McpErrorCodes.None, null, null);

        public static McpOperationBeginResult Failure(
            string errorCode,
            string? message,
            string? conflictSource) =>
            new(null, errorCode, message ?? errorCode, conflictSource);
    }

    private sealed class McpOperationEntry : IAsyncDisposable
    {
        private readonly SessionWorkspace _owner;
        private readonly bool _setsWriteActive;
        private CancellationTokenSource? _operationCts;
        private int _releaseLock = 1;
        private int _active;

        internal McpOperationEntry(SessionWorkspace owner, bool setsWriteActive)
        {
            _owner = owner;
            _setsWriteActive = setsWriteActive;
        }

        public CancellationToken Token => _operationCts?.Token ?? CancellationToken.None;

        internal void Activate(string connectionId, bool isHttp, CancellationToken requestToken)
        {
            _operationCts = _owner._mcpOperationCoordinator.CreateLinkedOperationCts(
                connectionId,
                _owner.TabId,
                isHttp,
                requestToken);

            if (_setsWriteActive)
            {
                Interlocked.Exchange(ref _owner._mcpWriteActive, 1);
            }

            Interlocked.Increment(ref _owner._mcpOperationsInFlight);
            Volatile.Write(ref _active, 1);
            _owner.RecomputeManualTxBlocked();
        }

        internal void AbortBeforeActivation()
        {
            if (Interlocked.Exchange(ref _releaseLock, 0) == 1)
            {
                ReleaseWriteLockSafe();
            }
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _active, 0) == 1)
            {
                if (_setsWriteActive)
                {
                    Interlocked.Exchange(ref _owner._mcpWriteActive, 0);
                }

                Interlocked.Decrement(ref _owner._mcpOperationsInFlight);
                _operationCts?.Dispose();
                _operationCts = null;
                _owner.RecomputeManualTxBlocked();
            }

            if (Interlocked.Exchange(ref _releaseLock, 0) == 1)
            {
                ReleaseWriteLockSafe();
            }

            return ValueTask.CompletedTask;
        }

        private void ReleaseWriteLockSafe()
        {
            try
            {
                _owner._mcpWriteLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // Tab disposed concurrently.
            }
        }
    }
}
