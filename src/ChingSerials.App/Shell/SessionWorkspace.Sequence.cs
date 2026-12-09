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

    private int _manualTxBlocked;

    public bool IsManualTxBlocked => Volatile.Read(ref _manualTxBlocked) != 0;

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
        await CancelActiveMcpOperationForUserAsync("user_modbus").ConfigureAwait(false);
        lease.Token.ThrowIfCancellationRequested();
        Modbus.StartPolling(Session, slaveId, functionCode, startAddress, quantity, intervalMs, timeoutMs);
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

        using (var lease = await _txGate.TryEnterAsync(ct).ConfigureAwait(false))
        {
            if (lease is null)
            {
                return null;
            }

            await InteractiveSequenceRunner.StopAsync().ConfigureAwait(false);
            await CancelActiveMcpOperationForUserAsync("user_modbus").ConfigureAwait(false);
        }

        opCts.Token.ThrowIfCancellationRequested();
        return await operation(Session, opCts.Token).ConfigureAwait(false);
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
        if (status.IsPolling)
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
        await Modbus.StopPollingAsync().ConfigureAwait(false);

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
}
