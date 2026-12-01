using ChingSerials.Core.Automation;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Shell;

/// <summary>
/// M10.2 complete TX and automation mutual exclusion. Starting the interactive sequence runner
/// disarms every other automated TX source; starting any automated TX source (or arming
/// Auto-Reply) stops the interactive runner. Manual TX is locked while the runner is not idle.
/// </summary>
public sealed partial class SessionWorkspace
{
    private readonly SemaphoreSlim _sequenceArbitrationLock = new(1, 1);

    private int _manualTxBlocked;
    private int _sequenceArbitrationDisposed;

    public bool IsManualTxBlocked => Volatile.Read(ref _manualTxBlocked) != 0;

    public event EventHandler<bool>? ManualTxBlockedChanged;

    /// <summary>
    /// Workspace-coordinated forward exclusion: stops periodic/group TX and disarms Auto-Reply
    /// before publishing the interactive runner's first expectation gate.
    /// </summary>
    public async Task StartInteractiveSequenceAsync(SequenceDefinition sequence, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sequence);

        await StopConflictingTxAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await InteractiveSequenceRunner.StartAsync(Session, sequence).ConfigureAwait(false);
    }

    /// <summary>
    /// Workspace-coordinated single-step forward exclusion (same guarantees as
    /// <see cref="StartInteractiveSequenceAsync"/>).
    /// </summary>
    public async Task StepInteractiveSequenceAsync(SequenceDefinition sequence, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sequence);

        await StopConflictingTxAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await InteractiveSequenceRunner.StepNextAsync(Session, sequence, ct).ConfigureAwait(false);
    }

    public Task StopInteractiveSequenceAsync() => InteractiveSequenceRunner.StopAsync();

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

    private void DisposeSequenceArbitration()
    {
        if (Interlocked.Exchange(ref _sequenceArbitrationDisposed, 1) != 0)
        {
            return;
        }

        InteractiveSequenceRunner.StatusChanged -= OnInteractiveSequenceStatusChanged;
        PeriodicSender.StatusChanged -= OnPeriodicSenderStatusChanged;
        SequenceRunner.StatusChanged -= OnQuickCommandSequenceStatusChanged;
        AutoReply.StatusChanged -= OnAutoReplyStatusChanged;
        _sequenceArbitrationLock.Dispose();
    }

    private void OnInteractiveSequenceStatusChanged(object? sender, InteractiveSequenceStatus status)
    {
        var blocked = status.Mode != SequenceRunMode.Idle ? 1 : 0;
        if (Interlocked.Exchange(ref _manualTxBlocked, blocked) == blocked)
        {
            return;
        }

        ManualTxBlockedChanged?.Invoke(this, blocked != 0);

        if (blocked != 0)
        {
            // Safety net for callers that invoke the runner directly instead of the coordinated
            // workspace methods: the exclusion is idempotent and cheap when already applied.
            _ = StopConflictingTxAsync();
        }
    }

    private void OnPeriodicSenderStatusChanged(object? sender, PeriodicSendStatus status)
    {
        if (status.IsRunning)
        {
            _ = StopInteractiveForReverseExclusionAsync();
        }
    }

    private void OnQuickCommandSequenceStatusChanged(object? sender, SequenceRunStatus status)
    {
        if (status.IsRunning)
        {
            _ = StopInteractiveForReverseExclusionAsync();
        }
    }

    private void OnAutoReplyStatusChanged(object? sender, AutoReplyStatus status)
    {
        if (status.IsEnabled)
        {
            _ = StopInteractiveForReverseExclusionAsync();
        }
    }

    private async Task StopInteractiveForReverseExclusionAsync()
    {
        try
        {
            if (InteractiveSequenceRunner.Status.Mode != SequenceRunMode.Idle)
            {
                await InteractiveSequenceRunner.StopAsync().ConfigureAwait(false);
            }
        }
        catch (ObjectDisposedException)
        {
            // Workspace is tearing down.
        }
    }

    private async Task StopConflictingTxAsync()
    {
        try
        {
            await _sequenceArbitrationLock.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Workspace teardown disposed the gate while this call was queued.
            return;
        }

        try
        {
            if (Volatile.Read(ref _sequenceArbitrationDisposed) != 0)
            {
                return;
            }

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
        catch (ObjectDisposedException)
        {
            // A component was disposed concurrently during workspace teardown.
        }
        finally
        {
            try
            {
                _sequenceArbitrationLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // Workspace teardown disposed the gate while this call held it.
            }
        }
    }
}
