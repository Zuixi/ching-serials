using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Session;

namespace ChingSerials.App.Shell;

public interface ISessionWorkspace : ITabWorkspaceBase
{
    IPortSession Session { get; }

    IPeriodicSender PeriodicSender { get; }

    IQuickCommandSequenceRunner SequenceRunner { get; }

    IAutoReplyEngine AutoReply { get; }

    // --- Added in M10.2 (Interactive Sequence Runner) ---
    IInteractiveSequenceRunner InteractiveSequenceRunner { get; }

    /// <summary>True while <see cref="InteractiveSequenceRunner"/> is not idle; locks manual TX.</summary>
    bool IsManualTxBlocked { get; }

    event EventHandler<bool>? ManualTxBlockedChanged;

    /// <summary>
    /// Starts the interactive runner after stopping periodic/group TX and disarming Auto-Reply.
    /// </summary>
    Task StartInteractiveSequenceAsync(SequenceDefinition sequence, CancellationToken ct = default);

    /// <summary>
    /// Executes a single interactive sequence step after applying the same forward exclusion.
    /// </summary>
    Task StepInteractiveSequenceAsync(SequenceDefinition sequence, CancellationToken ct = default);

    Task StopInteractiveSequenceAsync();

    /// <summary>
    /// Workspace-coordinated reverse exclusion: stops any active interactive sequence before
    /// starting periodic TX so the two TX sources never overlap on the wire.
    /// </summary>
    Task StartPeriodicSendAsync(PeriodicSendOptions options, CancellationToken ct = default);

    /// <summary>
    /// Workspace-coordinated reverse exclusion: stops any active interactive sequence before
    /// starting a Quick Command group run.
    /// </summary>
    Task StartQuickSequenceAsync(IReadOnlyList<QuickCommand> commands, int delayMs, CancellationToken ct = default);

    /// <summary>
    /// Workspace-coordinated reverse exclusion: stops any active interactive sequence before
    /// arming Auto-Reply; disarming is immediate.
    /// </summary>
    Task SetAutoReplyEnabledAsync(bool enabled, CancellationToken ct = default);

    bool EnterSends { get; set; }

    bool IsDemoMode { get; set; }

    bool IsLoopbackFloodRunning { get; }

    PortDescriptor? SelectedPort { get; set; }

    SerialConfig PendingConfig { get; set; }

    event EventHandler<bool>? DemoModeChanged;

    event EventHandler<bool>? LoopbackFloodChanged;

    Task ConnectSelectedAsync(CancellationToken ct = default);

    Task DisconnectAsync(CancellationToken ct = default);

    Task ToggleLoopbackFloodAsync();

    Task StopLoopbackFloodAsync();

    Task PersistActiveProfileAsync(CancellationToken ct = default);
}
