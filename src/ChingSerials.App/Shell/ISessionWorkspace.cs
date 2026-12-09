using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Forwarding;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Modbus;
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

    // --- Added in M12.2 (Serial-to-Network Forwarding) ---
    /// <summary>The tab's single forwarding engine; never resolve another instance from DI.</summary>
    IPortForwarderEngine Forwarder { get; }

    /// <summary>The tab's Modbus RTU master engine and passive frame decoder tap.</summary>
    IModbusMasterEngine Modbus { get; }

    /// <summary>Workspace-coordinated start for Modbus RTU polling (stops conflicting interactive sequences).</summary>
    Task StartModbusPollingAsync(
        byte slaveId,
        ModbusFunctionCode functionCode,
        ushort startAddress,
        ushort quantity,
        int intervalMs,
        int timeoutMs,
        CancellationToken ct = default);

    /// <summary>
    /// Workspace-coordinated manual Modbus RTU transaction (enters the TX arbitration gate, stops
    /// conflicting interactive sequences / MCP ops, then runs the transaction against the session).
    /// </summary>
    Task<ModbusTransactionResult?> ExecuteModbusTransactionAsync(
        Func<IPortSession, CancellationToken, Task<ModbusTransactionResult>> operation,
        CancellationToken ct = default);

    /// <summary>Starts one forwarding rule against the attached tab session.</summary>
    Task StartForwardingAsync(ForwardRule rule, CancellationToken ct = default);

    /// <summary>Starts every supplied forwarding rule; one bind failure faults only that rule.</summary>
    Task StartAllForwardingAsync(IReadOnlyList<ForwardRule> rules, CancellationToken ct = default);

    /// <summary>Stops one rule, or every rule when <paramref name="ruleId"/> is null.</summary>
    Task StopForwardingAsync(string? ruleId = null, CancellationToken ct = default);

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

    LineEndingKind SendLineEnding { get; }

    event EventHandler<LineEndingKind>? SendLineEndingChanged;

    /// <summary>
    /// Sets the active tab's send line ending from an explicit user action (composer dropdown or
    /// viewport hint), pinning it for the current device and persisting via the workspace's single
    /// profile-persistence owner.
    /// </summary>
    void SetUserSendLineEnding(LineEndingKind lineEnding, bool persistImmediately = false);

    /// <summary>
    /// Applies a saved <see cref="Core.Storage.DeviceProfile.SendLineEnding"/> (or resets to
    /// <c>AppSettings.DefaultSendLineEnding</c> when <paramref name="profileLineEnding"/> is null)
    /// without persisting or locking the tab out of future global default updates.
    /// </summary>
    void ApplyProfileSendLineEnding(LineEndingKind? profileLineEnding);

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

    // --- Added in M11.4 (Spec 12 §3.2 workspace MCP arbitration) ---

    /// <summary>True while an MCP operation that blocks manual TX is active on this tab.</summary>
    bool IsMcpOperationActive { get; }

    /// <summary>
    /// MCP-specific manual-TX lockout (distinct from the v2.0 user sequence-runner lockout so the UI
    /// can show "Stop AI operation").
    /// </summary>
    bool IsManualTxBlockedByMcp { get; }

    /// <summary>True while the tab is released to an external flasher and keeps its port lease.</summary>
    bool IsReleasedForFlash { get; }

    /// <summary>The port name snapshot when the tab was released for flashing, for the UI banner.</summary>
    string? ReleasedForFlashPortName { get; }

    Task<AgentResult<SendOutcome>> SendFromMcpAsync(
        SendRequest request,
        int? wireByteCount = null,
        McpRequestContext? mcpContext = null,
        CancellationToken ct = default);

    Task<AgentResult<SequenceStepResult>> SendAndExpectFromMcpAsync(
        SequenceStep sequenceStep,
        McpRequestContext? mcpContext = null,
        CancellationToken ct = default);

    Task<AgentResult<SequenceRunCompletion>> RunSequenceFromMcpAsync(
        SequenceDefinition sequence,
        IProgress<InteractiveSequenceStatus>? progress = null,
        McpRequestContext? mcpContext = null,
        int? totalTimeoutMs = null,
        CancellationToken ct = default);

    Task<AgentResult<ConnectionOperationResult>> ExecuteConnectionFromMcpAsync(
        McpConnectionRequest request,
        McpRequestContext? mcpContext = null,
        CancellationToken ct = default);

    Task<AgentResult<PinControlResult>> ControlLineFromMcpAsync(
        McpLineControlRequest request,
        McpRequestContext? mcpContext = null,
        CancellationToken ct = default);

    Task<AgentResult<long>> AppendMcpNoteAsync(string text, CancellationToken ct = default);

    /// <summary>Reconnects a <see cref="IsReleasedForFlash"/> tab from the UI banner.</summary>
    Task<AgentResult<ConnectionOperationResult>> ReconnectFromFlashBannerAsync(CancellationToken ct = default);
}
