using ChingSerials.Core.Automation;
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
    // Managed-only async gate (AvailableWaitHandle is never accessed, so it holds no OS handle
    // and is never disposed concurrently with waiters — teardown cancels _arbitrationCts and
    // drains the gate deterministically instead of catching ObjectDisposedException).
    private readonly SemaphoreSlim _txArbitrationLock = new(1, 1);
    private readonly CancellationTokenSource _arbitrationCts = new();

    private int _manualTxBlocked;
    private int _sequenceArbitrationDisposed;

    public bool IsManualTxBlocked => Volatile.Read(ref _manualTxBlocked) != 0;

    public event EventHandler<bool>? ManualTxBlockedChanged;

    /// <summary>
    /// Workspace-coordinated forward exclusion: stops periodic/group TX and disarms Auto-Reply
    /// before launching the interactive runner's first expectation gate.
    /// </summary>
    public async Task StartInteractiveSequenceAsync(SequenceDefinition sequence, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sequence);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _arbitrationCts.Token);
        await _txArbitrationLock.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _sequenceArbitrationDisposed) != 0)
            {
                return;
            }

            await StopConflictingTxCoreLockedAsync().ConfigureAwait(false);
            linkedCts.Token.ThrowIfCancellationRequested();
            await InteractiveSequenceRunner.StartAsync(Session, sequence).ConfigureAwait(false);
        }
        finally
        {
            _txArbitrationLock.Release();
        }
    }

    /// <summary>
    /// Workspace-coordinated single-step forward exclusion. Releases the arbitration gate before
    /// awaiting the step's RX expectation so Stop or reverse exclusion can never deadlock.
    /// </summary>
    public async Task StepInteractiveSequenceAsync(SequenceDefinition sequence, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sequence);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _arbitrationCts.Token);
        await _txArbitrationLock.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _sequenceArbitrationDisposed) != 0)
            {
                return;
            }

            await StopConflictingTxCoreLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _txArbitrationLock.Release();
        }

        linkedCts.Token.ThrowIfCancellationRequested();
        await InteractiveSequenceRunner.StepNextAsync(Session, sequence, linkedCts.Token).ConfigureAwait(false);
    }

    public Task StopInteractiveSequenceAsync() => InteractiveSequenceRunner.StopAsync();

    public async Task StartPeriodicSendAsync(PeriodicSendOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _arbitrationCts.Token);
        await _txArbitrationLock.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _sequenceArbitrationDisposed) != 0)
            {
                return;
            }

            await InteractiveSequenceRunner.StopAsync().ConfigureAwait(false);
            linkedCts.Token.ThrowIfCancellationRequested();
            PeriodicSender.Start(Session, options);
        }
        finally
        {
            _txArbitrationLock.Release();
        }
    }

    public async Task StartQuickSequenceAsync(
        IReadOnlyList<QuickCommand> commands,
        int delayMs,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(commands);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _arbitrationCts.Token);
        await _txArbitrationLock.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _sequenceArbitrationDisposed) != 0)
            {
                return;
            }

            await InteractiveSequenceRunner.StopAsync().ConfigureAwait(false);
            linkedCts.Token.ThrowIfCancellationRequested();
            SequenceRunner.Start(Session, commands, delayMs);
        }
        finally
        {
            _txArbitrationLock.Release();
        }
    }

    public async Task SetAutoReplyEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        if (!enabled)
        {
            // Disarming is always safe and immediate without waiting for arbitration.
            AutoReply.IsEnabled = false;
            return;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _arbitrationCts.Token);
        await _txArbitrationLock.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _sequenceArbitrationDisposed) != 0)
            {
                return;
            }

            await InteractiveSequenceRunner.StopAsync().ConfigureAwait(false);
            linkedCts.Token.ThrowIfCancellationRequested();
            AutoReply.IsEnabled = true;
        }
        finally
        {
            _txArbitrationLock.Release();
        }
    }

    private void InitializeSequenceArbitration()
    {
        InteractiveSequenceRunner.StatusChanged += OnInteractiveSequenceStatusChanged;
        PeriodicSender.StatusChanged += OnPeriodicSenderStatusChanged;
        SequenceRunner.StatusChanged += OnQuickCommandSequenceStatusChanged;
        AutoReply.StatusChanged += OnAutoReplyStatusChanged;

        Interlocked.Exchange(
            ref _manualTxBlocked,
            InteractiveSequenceRunner.Status.Mode != SequenceRunMode.Idle ? 1 : 0);
    }

    private async Task DisposeSequenceArbitrationAsync()
    {
        if (Interlocked.Exchange(ref _sequenceArbitrationDisposed, 1) != 0)
        {
            return;
        }

        InteractiveSequenceRunner.StatusChanged -= OnInteractiveSequenceStatusChanged;
        PeriodicSender.StatusChanged -= OnPeriodicSenderStatusChanged;
        SequenceRunner.StatusChanged -= OnQuickCommandSequenceStatusChanged;
        AutoReply.StatusChanged -= OnAutoReplyStatusChanged;

        _arbitrationCts.Cancel();

        // Drain any in-flight arbitration transition so no background caller touches
        // PeriodicSender, SequenceRunner, InteractiveSequenceRunner, or AutoReply after this point.
        await _txArbitrationLock.WaitAsync().ConfigureAwait(false);
        _txArbitrationLock.Release();

        _arbitrationCts.Dispose();
    }

    private void OnInteractiveSequenceStatusChanged(object? sender, InteractiveSequenceStatus status)
    {
        var blocked = status.Mode != SequenceRunMode.Idle ? 1 : 0;
        if (Interlocked.Exchange(ref _manualTxBlocked, blocked) == blocked)
        {
            return;
        }

        ManualTxBlockedChanged?.Invoke(this, blocked != 0);

        if (blocked != 0
            && (PeriodicSender.Status.IsRunning || SequenceRunner.Status.IsRunning || AutoReply.Status.IsEnabled))
        {
            // Safety net only when a direct caller bypassed StartInteractiveSequenceAsync /
            // StepInteractiveSequenceAsync while another TX source was still active.
            _ = StopConflictingTxAsync();
        }
    }

    private void OnPeriodicSenderStatusChanged(object? sender, PeriodicSendStatus status)
    {
        if (status.IsRunning && InteractiveSequenceRunner.Status.Mode != SequenceRunMode.Idle)
        {
            _ = StopInteractiveForReverseExclusionAsync();
        }
    }

    private void OnQuickCommandSequenceStatusChanged(object? sender, SequenceRunStatus status)
    {
        if (status.IsRunning && InteractiveSequenceRunner.Status.Mode != SequenceRunMode.Idle)
        {
            _ = StopInteractiveForReverseExclusionAsync();
        }
    }

    private void OnAutoReplyStatusChanged(object? sender, AutoReplyStatus status)
    {
        if (status.IsEnabled && InteractiveSequenceRunner.Status.Mode != SequenceRunMode.Idle)
        {
            _ = StopInteractiveForReverseExclusionAsync();
        }
    }

    private async Task StopInteractiveForReverseExclusionAsync()
    {
        if (Volatile.Read(ref _sequenceArbitrationDisposed) != 0)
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
            await _txArbitrationLock.WaitAsync(_arbitrationCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (Volatile.Read(ref _sequenceArbitrationDisposed) != 0)
            {
                return;
            }

            await StopConflictingTxCoreLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _txArbitrationLock.Release();
        }
    }

    private async Task StopConflictingTxCoreLockedAsync()
    {
        var autoReplyWasArmed = AutoReply.Status.IsEnabled;

        await PeriodicSender.StopAsync().ConfigureAwait(false);
        await SequenceRunner.StopAsync().ConfigureAwait(false);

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
