using ChingSerials.Core.Automation;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Modbus;
using ChingSerials.Core.Session;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Shell;

/// <summary>
/// M10.2 complete TX and automation mutual exclusion serialized through a single async gate.
/// Starting the interactive sequence runner disarms every other automated TX source; starting
/// periodic/group TX or arming Auto-Reply stops the interactive runner before any TX can occur.
/// Manual TX is locked while the interactive runner is not idle.
/// </summary>
public sealed partial class SessionWorkspace
{
    // Late callers (e.g. fire-and-forget Auto-Reply arming during tab close) get a clean no-op
    // instead of ObjectDisposedException: the gate reports disposal as a null lease.
    private readonly TxArbitrationGate _txGate = new();
    private readonly Lock _modbusTxLock = new();
    private readonly List<InFlightModbusTx> _activeModbusTxs = [];

    private int _manualTxBlocked;
    private int _modbusTransactionsInFlight;
    private int _wasModbusActive;

    public bool IsManualTxBlocked => Volatile.Read(ref _manualTxBlocked) != 0;

    internal bool IsModbusActive =>
        Modbus.Status.IsPolling
        || Modbus.Status.IsBusy
        || Volatile.Read(ref _modbusTransactionsInFlight) > 0;

    public event EventHandler<bool>? ManualTxBlockedChanged;

    /// <summary>
    /// Workspace-coordinated forward exclusion: stops periodic/group TX and disarms Auto-Reply
    /// before launching the interactive runner's first expectation gate.
    /// </summary>
    public async Task StartInteractiveSequenceAsync(SequenceDefinition sequence, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sequence);

        using var lease = await _txGate.TryEnterAsync(ct).ConfigureAwait(false);
        if (lease is null)
        {
            return;
        }

        await StopConflictingTxCoreLockedAsync().ConfigureAwait(false);
        await CancelActiveMcpOperationForUserAsync("user_sequence").ConfigureAwait(false);
        lease.Token.ThrowIfCancellationRequested();
        await InteractiveSequenceRunner.StartAsync(Session, sequence).ConfigureAwait(false);
    }

    /// <summary>
    /// Workspace-coordinated single-step forward exclusion. Releases the arbitration gate before
    /// awaiting the step's RX expectation so Stop or reverse exclusion can never deadlock.
    /// </summary>
    public async Task StepInteractiveSequenceAsync(SequenceDefinition sequence, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sequence);

        // Linked to gate disposal, so teardown cancels an in-flight step even after the gate is released.
        using var stepCts = _txGate.TryCreateLinkedSource(ct);
        if (stepCts is null)
        {
            return;
        }

        using (var lease = await _txGate.TryEnterAsync(ct).ConfigureAwait(false))
        {
            if (lease is null)
            {
                return;
            }

            await StopConflictingTxCoreLockedAsync().ConfigureAwait(false);
            await CancelActiveMcpOperationForUserAsync("user_sequence").ConfigureAwait(false);
        }

        stepCts.Token.ThrowIfCancellationRequested();
        await InteractiveSequenceRunner.StepNextAsync(Session, sequence, stepCts.Token).ConfigureAwait(false);
    }

    public Task StopInteractiveSequenceAsync() => InteractiveSequenceRunner.StopAsync();

    public async Task StartPeriodicSendAsync(PeriodicSendOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        using var lease = await _txGate.TryEnterAsync(ct).ConfigureAwait(false);
        if (lease is null)
        {
            return;
        }

        await InteractiveSequenceRunner.StopAsync().ConfigureAwait(false);
        await StopModbusAndDrainInFlightAsync().ConfigureAwait(false);
        await CancelActiveMcpOperationForUserAsync("user_periodic").ConfigureAwait(false);
        lease.Token.ThrowIfCancellationRequested();
        PeriodicSender.Start(Session, options);
    }

    public async Task StartModbusPollingAsync(
        byte slaveId,
        ModbusFunctionCode functionCode,
        ushort startAddress,
        ushort quantity,
        int intervalMs,
        int timeoutMs,
        CancellationToken ct = default)
    {
        using var lease = await _txGate.TryEnterAsync(ct).ConfigureAwait(false);
        if (lease is null)
        {
            return;
        }

        await InteractiveSequenceRunner.StopAsync().ConfigureAwait(false);
        await PeriodicSender.StopAsync().ConfigureAwait(false);
        await SequenceRunner.StopAsync().ConfigureAwait(false);
        await CancelActiveMcpOperationForUserAsync("user_modbus").ConfigureAwait(false);
        lease.Token.ThrowIfCancellationRequested();
        Modbus.StartPolling(Session, slaveId, functionCode, startAddress, quantity, intervalMs, timeoutMs);
        UpdateForwarderInboundBlock();
    }

    public async Task<ModbusTransactionResult?> ExecuteModbusTransactionAsync(
        Func<IPortSession, CancellationToken, Task<ModbusTransactionResult>> operation,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        using var opCts = _txGate.TryCreateLinkedSource(ct);
        if (opCts is null)
        {
            return null;
        }

        InFlightModbusTx? entry = null;
        try
        {
            using (var lease = await _txGate.TryEnterAsync(ct).ConfigureAwait(false))
            {
                if (lease is null)
                {
                    return null;
                }

                await InteractiveSequenceRunner.StopAsync().ConfigureAwait(false);
                await PeriodicSender.StopAsync().ConfigureAwait(false);
                await SequenceRunner.StopAsync().ConfigureAwait(false);
                await CancelActiveMcpOperationForUserAsync("user_modbus").ConfigureAwait(false);
                lease.Token.ThrowIfCancellationRequested();

                // Register occupancy & cancellable handle BEFORE releasing _txGate so MCP,
                // network forwarding, and reverse-exclusion automation callers observe the
                // transaction for its entire wire duration without holding _txGate across I/O.
#pragma warning disable CA2000 // Ownership transfers to InFlightModbusTx and is disposed in finally.
                var txCts = CancellationTokenSource.CreateLinkedTokenSource(opCts.Token);
#pragma warning restore CA2000
                entry = new InFlightModbusTx(txCts);
                lock (_modbusTxLock)
                {
                    _activeModbusTxs.Add(entry);
                }

                Interlocked.Increment(ref _modbusTransactionsInFlight);
                Interlocked.Exchange(ref _wasModbusActive, 1);
                UpdateForwarderInboundBlock();
            }

            entry.Token.ThrowIfCancellationRequested();
            return await operation(Session, entry.Token).ConfigureAwait(false);
        }
        finally
        {
            if (entry is not null)
            {
                lock (_modbusTxLock)
                {
                    _activeModbusTxs.Remove(entry);
                }

                Interlocked.Decrement(ref _modbusTransactionsInFlight);
                if (!IsModbusActive)
                {
                    Interlocked.Exchange(ref _wasModbusActive, 0);
                }

                UpdateForwarderInboundBlock();
                entry.CompleteAndDispose();
            }
        }
    }

    public async Task StartQuickSequenceAsync(
        IReadOnlyList<QuickCommand> commands,
        int delayMs,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(commands);

        using var lease = await _txGate.TryEnterAsync(ct).ConfigureAwait(false);
        if (lease is null)
        {
            return;
        }

        await InteractiveSequenceRunner.StopAsync().ConfigureAwait(false);
        await StopModbusAndDrainInFlightAsync().ConfigureAwait(false);
        await CancelActiveMcpOperationForUserAsync("user_quick_sequence").ConfigureAwait(false);
        lease.Token.ThrowIfCancellationRequested();
        SequenceRunner.Start(Session, commands, delayMs);
    }

    public async Task SetAutoReplyEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        if (!enabled)
        {
            // Disarming is always safe and immediate without waiting for arbitration.
            AutoReply.IsEnabled = false;
            return;
        }

        using var lease = await _txGate.TryEnterAsync(ct).ConfigureAwait(false);
        if (lease is null)
        {
            return;
        }

        await InteractiveSequenceRunner.StopAsync().ConfigureAwait(false);
        await StopModbusAndDrainInFlightAsync().ConfigureAwait(false);
        await CancelActiveMcpOperationForUserAsync("user_auto_reply").ConfigureAwait(false);
        lease.Token.ThrowIfCancellationRequested();
        AutoReply.IsEnabled = true;
    }

    private void InitializeSequenceArbitration()
    {
        InteractiveSequenceRunner.StatusChanged += OnInteractiveSequenceStatusChanged;
        PeriodicSender.StatusChanged += OnPeriodicSenderStatusChanged;
        SequenceRunner.StatusChanged += OnQuickCommandSequenceStatusChanged;
        AutoReply.StatusChanged += OnAutoReplyStatusChanged;
        Modbus.StatusChanged += OnModbusStatusChanged;

        Interlocked.Exchange(
            ref _manualTxBlocked,
            McpTabArbiter.ComputeManualTxBlocked(
                InteractiveSequenceRunner.Status.Mode,
                SequenceRunMode.Idle,
                isMcpWriteActive: false)
                ? 1
                : 0);
    }

    private async Task DisposeSequenceArbitrationAsync()
    {
        if (_txGate.IsDisposed)
        {
            return;
        }

        InteractiveSequenceRunner.StatusChanged -= OnInteractiveSequenceStatusChanged;
        PeriodicSender.StatusChanged -= OnPeriodicSenderStatusChanged;
        SequenceRunner.StatusChanged -= OnQuickCommandSequenceStatusChanged;
        AutoReply.StatusChanged -= OnAutoReplyStatusChanged;
        Modbus.StatusChanged -= OnModbusStatusChanged;

        // Cancels waiters and drains any in-flight transition so no background caller touches
        // PeriodicSender, SequenceRunner, InteractiveSequenceRunner, or AutoReply afterwards.
        await _txGate.DisposeAsync().ConfigureAwait(false);
    }
    private void OnInteractiveSequenceStatusChanged(object? sender, InteractiveSequenceStatus status)
    {
        RecomputeManualTxBlocked();

        if (status.Mode != SequenceRunMode.Idle
            && (PeriodicSender.Status.IsRunning || SequenceRunner.Status.IsRunning || AutoReply.Status.IsEnabled || Modbus.Status.IsPolling))
        {
            // Safety net only when a direct caller bypassed StartInteractiveSequenceAsync /
            // StepInteractiveSequenceAsync while another TX source was still active.
            StopConflictingTxAsync().Forget();
        }
    }

    private void OnPeriodicSenderStatusChanged(object? sender, PeriodicSendStatus status)
    {
        if (status.IsRunning)
        {
            CancelActiveMcpOperationForUser("user_periodic");
            if (InteractiveSequenceRunner.Status.Mode != SequenceRunMode.Idle)
            {
                StopInteractiveForReverseExclusionAsync().Forget();
            }
        }
    }

    private void OnQuickCommandSequenceStatusChanged(object? sender, SequenceRunStatus status)
    {
        if (status.IsRunning)
        {
            CancelActiveMcpOperationForUser("user_quick_sequence");
            if (InteractiveSequenceRunner.Status.Mode != SequenceRunMode.Idle)
            {
                StopInteractiveForReverseExclusionAsync().Forget();
            }
        }
    }

    private void OnAutoReplyStatusChanged(object? sender, AutoReplyStatus status)
    {
        if (status.IsEnabled)
        {
            CancelActiveMcpOperationForUser("user_auto_reply");
            if (InteractiveSequenceRunner.Status.Mode != SequenceRunMode.Idle)
            {
                StopInteractiveForReverseExclusionAsync().Forget();
            }
        }
    }

    private void OnModbusStatusChanged(object? sender, ModbusMasterStatus status)
    {
        var isActive = status.IsPolling || status.IsBusy || Volatile.Read(ref _modbusTransactionsInFlight) > 0;
        var prev = Interlocked.Exchange(ref _wasModbusActive, isActive ? 1 : 0);
        if (prev != (isActive ? 1 : 0))
        {
            UpdateForwarderInboundBlock();
        }

        // Edge-trigger safety net only when Modbus transitions into active state (not on every poll tick).
        if (isActive && prev == 0)
        {
            CancelActiveMcpOperationForUser("user_modbus");
            if (InteractiveSequenceRunner.Status.Mode != SequenceRunMode.Idle)
            {
                StopInteractiveForReverseExclusionAsync().Forget();
            }
        }
    }

    private async Task StopInteractiveForReverseExclusionAsync()
    {
        if (_txGate.IsDisposed)
        {
            return;
        }

        try
        {
            if (InteractiveSequenceRunner.Status.Mode != SequenceRunMode.Idle)
            {
                await InteractiveSequenceRunner.StopAsync().ConfigureAwait(false);
            }
        }
        catch (ObjectDisposedException)
        {
            // Runner was disposed during teardown.
        }
    }

    private async Task StopConflictingTxAsync()
    {
        try
        {
            using var lease = await _txGate.TryEnterAsync().ConfigureAwait(false);
            if (lease is null)
            {
                return;
            }

            await StopConflictingTxCoreLockedAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Teardown raced the safety net.
        }
    }
    private async Task StopConflictingTxCoreLockedAsync()
    {
        var autoReplyWasArmed = AutoReply.Status.IsEnabled;

        await PeriodicSender.StopAsync().ConfigureAwait(false);
        await SequenceRunner.StopAsync().ConfigureAwait(false);
        await StopModbusAndDrainInFlightAsync().ConfigureAwait(false);

        // Binding safety rule: Auto-Reply always ends up disarmed and is NEVER re-armed by the
        // sequence runner. The info notice is shown only when we actually changed state.
        if (autoReplyWasArmed)
        {
            AutoReply.IsEnabled = false;
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_InfoTitle"),
                _localization.GetString("SequenceRunner_AutoReplyDisarmedNotice"),
                InfoBarSeverity.Informational));
        }
    }

    private static readonly TimeSpan _modbusDrainTimeout = TimeSpan.FromSeconds(2);

    private async Task StopModbusAndDrainInFlightAsync()
    {
        await Modbus.StopPollingAsync().ConfigureAwait(false);

        InFlightModbusTx[] snapshot;
        lock (_modbusTxLock)
        {
            snapshot = _activeModbusTxs.Count == 0 ? [] : [.. _activeModbusTxs];
        }

        if (snapshot.Length == 0)
        {
            return;
        }

        var doneTasks = new Task[snapshot.Length];
        for (var i = 0; i < snapshot.Length; i++)
        {
            snapshot[i].RequestCancel();
            doneTasks[i] = snapshot[i].DoneTask;
        }

        // Bounded drain prevents _txGate from ever hanging indefinitely if a transport driver
        // stalls or a custom operation ignores cooperative cancellation (N2).
        try
        {
            await Task.WhenAll(doneTasks).WaitAsync(_modbusDrainTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    private sealed class InFlightModbusTx(CancellationTokenSource cts)
    {
        private readonly Lock _ctsLock = new();
        private readonly CancellationTokenSource _cts = cts;
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _disposed;

        public CancellationToken Token => _cts.Token;

        public Task DoneTask => _done.Task;

        public void RequestCancel()
        {
            lock (_ctsLock)
            {
                if (!_disposed)
                {
                    _cts.Cancel();
                }
            }
        }

        public void CompleteAndDispose()
        {
            lock (_ctsLock)
            {
                if (!_disposed)
                {
                    _disposed = true;
                    _cts.Dispose();
                }
            }

            _done.TrySetResult();
        }
    }
}
