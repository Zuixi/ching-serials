using ChingSerials.Core.Automation;

namespace ChingSerials.Core.Mcp;

/// <summary>MCP-owned mutation requesting the per-tab TX arbitration decision.</summary>
public enum McpTabOperationKind : byte
{
    PlainSend = 0,
    SendAndExpect = 1,
    RunSequence = 2,
    ConnectionOpen = 3,
    ConnectionClose = 4,
    ConnectionReleaseForFlash = 5,
    ConnectionReconnect = 6,
    LineControl = 7,
    AppendNote = 8,
}

/// <summary>UI-free snapshot of every state input the arbiter needs.</summary>
public sealed record McpTabArbitrationState(
    SessionState ConnectionState,
    bool IsReleasedForFlash,
    SequenceRunMode UserSequenceMode,
    SequenceRunMode McpSequenceMode,
    bool IsPeriodicActive,
    bool IsQuickSequenceActive,
    bool IsAutoReplyArmed,
    bool IsMcpWriteActive,
    bool IsMcpOperationActive = false,
    bool IsModbusActive = false);

/// <summary>
/// Optional arbiter inputs. <see cref="ForceStopAutomation"/> applies only to
/// <see cref="McpTabOperationKind.ConnectionReleaseForFlash"/>; all other operations always deny when
/// automation is active.
/// </summary>
public sealed record McpTabArbitrationOptions(
    bool ForceStopAutomation = false,
    bool CancelActiveMcpOperation = false);

/// <summary>Deterministic arbiter output consumed by <c>SessionWorkspace</c>.</summary>
public sealed record McpTabArbitrationDecision(
    bool Allowed,
    string ErrorCode,
    string? ConflictSource,
    bool RequiresMcpLock,
    int McpLockWaitMs,
    bool MustCancelActiveMcpFirst,
    bool MustStopNonInteractiveAutomation,
    bool SetsMcpWriteActive);

/// <summary>
/// Pure state machine for per-tab MCP/user TX arbitration (ADR-0011 §3.1). Holds no UI, locks, or I/O
/// so the full state-pair matrix is unit-testable without WinUI.
/// </summary>
public static class McpTabArbiter
{
    public const string ConflictUserSequence = "user_sequence";
    public const string ConflictPeriodic = "periodic";
    public const string ConflictQuickSequence = "quick_sequence";
    public const string ConflictAutoReply = "auto_reply";
    public const string ConflictModbus = "modbus";
    public const string ConflictMcpOperation = "mcp_operation";

    public static McpTabArbitrationDecision Evaluate(
        McpTabArbitrationState state,
        McpTabOperationKind operation,
        McpTabArbitrationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        options ??= new McpTabArbitrationOptions();

        var mcpWriteActive = state.McpSequenceMode != SequenceRunMode.Idle || state.IsMcpWriteActive;
        var mcpAnyActive = mcpWriteActive || state.IsMcpOperationActive;

        return operation switch
        {
            McpTabOperationKind.PlainSend => EvaluatePlainSend(state, mcpWriteActive),
            McpTabOperationKind.SendAndExpect or McpTabOperationKind.RunSequence =>
                EvaluateExpectOrSequence(state, operation, mcpWriteActive),
            McpTabOperationKind.LineControl => EvaluateLineControl(state, mcpAnyActive, options),
            McpTabOperationKind.ConnectionOpen or McpTabOperationKind.ConnectionClose =>
                EvaluateConnection(state, operation, mcpAnyActive, options),
            McpTabOperationKind.ConnectionReconnect => EvaluateReconnect(state, mcpAnyActive, options),
            McpTabOperationKind.ConnectionReleaseForFlash => EvaluateReleaseForFlash(state, mcpAnyActive, options),
            McpTabOperationKind.AppendNote => AllowAppendNote(),
            _ => Deny(McpErrorCodes.InvalidArgument, null),
        };
    }

    /// <summary>
    /// Single lockout source of truth. With MCP inactive (disabled), this reduces exactly to
    /// <c>userSequenceMode != Idle</c>, preserving v2.0 behavior (<c>Z8</c>).
    /// </summary>
    public static bool ComputeManualTxBlocked(
        SequenceRunMode userSequenceMode,
        SequenceRunMode mcpSequenceMode,
        bool isMcpWriteActive) =>
        userSequenceMode != SequenceRunMode.Idle
        || mcpSequenceMode != SequenceRunMode.Idle
        || isMcpWriteActive;

    private static McpTabArbitrationDecision EvaluatePlainSend(McpTabArbitrationState state, bool mcpActive)
    {
        if (state.IsReleasedForFlash)
        {
            return Deny(McpErrorCodes.ReleasedForFlash, null);
        }

        if (state.ConnectionState != SessionState.Connected)
        {
            return Deny(McpErrorCodes.NotConnected, null);
        }

        if (state.UserSequenceMode != SequenceRunMode.Idle)
        {
            return Deny(McpErrorCodes.TabBusy, ConflictUserSequence);
        }

        if (state.IsModbusActive)
        {
            return Deny(McpErrorCodes.TabBusy, ConflictModbus);
        }

        if (mcpActive)
        {
            return Deny(McpErrorCodes.TabBusy, ConflictMcpOperation);
        }

        return Allow(McpTabOperationKind.PlainSend);
    }

    private static McpTabArbitrationDecision EvaluateExpectOrSequence(
        McpTabArbitrationState state,
        McpTabOperationKind operation,
        bool mcpActive)
    {
        if (state.IsReleasedForFlash)
        {
            return Deny(McpErrorCodes.ReleasedForFlash, null);
        }

        if (state.ConnectionState != SessionState.Connected)
        {
            return Deny(McpErrorCodes.NotConnected, null);
        }

        if (state.UserSequenceMode != SequenceRunMode.Idle)
        {
            return Deny(McpErrorCodes.TabBusy, ConflictUserSequence);
        }

        var automationConflict = FirstAutomationConflict(state);
        if (automationConflict is not null)
        {
            return Deny(McpErrorCodes.TabBusy, automationConflict);
        }

        if (mcpActive)
        {
            return Deny(McpErrorCodes.TabBusy, ConflictMcpOperation);
        }

        return Allow(operation);
    }

    private static McpTabArbitrationDecision EvaluateLineControl(
        McpTabArbitrationState state,
        bool mcpActive,
        McpTabArbitrationOptions options)
    {
        if (state.IsReleasedForFlash)
        {
            return Deny(McpErrorCodes.ReleasedForFlash, null);
        }

        if (state.ConnectionState != SessionState.Connected)
        {
            return Deny(McpErrorCodes.NotConnected, null);
        }

        var conflict = EvaluateAutomationConflict(state);
        if (conflict is not null)
        {
            return conflict;
        }

        if (mcpActive)
        {
            return options.CancelActiveMcpOperation
                ? Allow(McpTabOperationKind.LineControl, mustCancelActiveMcp: true)
                : Deny(McpErrorCodes.TabBusy, ConflictMcpOperation);
        }

        return Allow(McpTabOperationKind.LineControl);
    }

    private static McpTabArbitrationDecision EvaluateConnection(
        McpTabArbitrationState state,
        McpTabOperationKind operation,
        bool mcpActive,
        McpTabArbitrationOptions options)
    {
        if (operation == McpTabOperationKind.ConnectionOpen && state.IsReleasedForFlash)
        {
            return Deny(McpErrorCodes.ReleasedForFlash, null);
        }

        var conflict = EvaluateAutomationConflict(state);
        if (conflict is not null)
        {
            return conflict;
        }

        if (mcpActive)
        {
            return options.CancelActiveMcpOperation
                ? Allow(operation, mustCancelActiveMcp: true)
                : Deny(McpErrorCodes.TabBusy, ConflictMcpOperation);
        }

        return Allow(operation);
    }

    private static McpTabArbitrationDecision EvaluateReconnect(
        McpTabArbitrationState state,
        bool mcpActive,
        McpTabArbitrationOptions options)
    {
        if (state.ConnectionState == SessionState.Connected && !state.IsReleasedForFlash)
        {
            return Deny(McpErrorCodes.AlreadyConnected, null);
        }

        var conflict = EvaluateAutomationConflict(state);
        if (conflict is not null)
        {
            return conflict;
        }

        if (mcpActive)
        {
            return options.CancelActiveMcpOperation
                ? Allow(McpTabOperationKind.ConnectionReconnect, mustCancelActiveMcp: true)
                : Deny(McpErrorCodes.TabBusy, ConflictMcpOperation);
        }

        return Allow(McpTabOperationKind.ConnectionReconnect);
    }

    private static McpTabArbitrationDecision EvaluateReleaseForFlash(
        McpTabArbitrationState state,
        bool mcpActive,
        McpTabArbitrationOptions options)
    {
        if (state.IsReleasedForFlash)
        {
            return Allow(McpTabOperationKind.ConnectionReleaseForFlash, mustCancelActiveMcp: mcpActive);
        }

        if (state.ConnectionState != SessionState.Connected)
        {
            return Deny(McpErrorCodes.NotConnected, null);
        }

        if (state.UserSequenceMode != SequenceRunMode.Idle)
        {
            // A user interactive run is never force-stopped.
            return Deny(McpErrorCodes.TabBusy, ConflictUserSequence);
        }

        var automationConflict = FirstAutomationConflict(state);
        if (automationConflict is not null && !options.ForceStopAutomation)
        {
            return Deny(McpErrorCodes.TabBusy, automationConflict);
        }

        var mustStopAutomation = automationConflict is not null;
        return Allow(
            McpTabOperationKind.ConnectionReleaseForFlash,
            mustCancelActiveMcp: mcpActive,
            mustStopNonInteractiveAutomation: mustStopAutomation);
    }

    /// <summary>
    /// Non-release operations are always blocked by active user or non-interactive automation.
    /// <see cref="McpTabArbitrationOptions.ForceStopAutomation"/> applies only to
    /// <see cref="McpTabOperationKind.ConnectionReleaseForFlash"/>.
    /// </summary>
    private static McpTabArbitrationDecision? EvaluateAutomationConflict(McpTabArbitrationState state)
    {
        if (state.UserSequenceMode != SequenceRunMode.Idle)
        {
            return Deny(McpErrorCodes.TabBusy, ConflictUserSequence);
        }

        var automationConflict = FirstAutomationConflict(state);
        return automationConflict is null
            ? null
            : Deny(McpErrorCodes.TabBusy, automationConflict);
    }

    private static string? FirstAutomationConflict(McpTabArbitrationState state)
    {
        if (state.IsPeriodicActive)
        {
            return ConflictPeriodic;
        }

        if (state.IsQuickSequenceActive)
        {
            return ConflictQuickSequence;
        }

        if (state.IsModbusActive)
        {
            return ConflictModbus;
        }

        return state.IsAutoReplyArmed ? ConflictAutoReply : null;
    }

    private static McpTabArbitrationDecision Allow(
        McpTabOperationKind operation,
        bool mustCancelActiveMcp = false,
        bool mustStopNonInteractiveAutomation = false)
    {
        var waitMs = operation == McpTabOperationKind.PlainSend ? 250 : 0;
        if (mustCancelActiveMcp)
        {
            waitMs = 2_000;
        }

        return new McpTabArbitrationDecision(
            Allowed: true,
            ErrorCode: McpErrorCodes.None,
            ConflictSource: null,
            RequiresMcpLock: true,
            McpLockWaitMs: waitMs,
            MustCancelActiveMcpFirst: mustCancelActiveMcp,
            MustStopNonInteractiveAutomation: mustStopNonInteractiveAutomation,
            SetsMcpWriteActive: operation != McpTabOperationKind.PlainSend);
    }

    private static McpTabArbitrationDecision AllowAppendNote() =>
        new(
            Allowed: true,
            ErrorCode: McpErrorCodes.None,
            ConflictSource: null,
            RequiresMcpLock: false,
            McpLockWaitMs: 0,
            MustCancelActiveMcpFirst: false,
            MustStopNonInteractiveAutomation: false,
            SetsMcpWriteActive: false);

    private static McpTabArbitrationDecision Deny(string errorCode, string? conflictSource) =>
        new(
            Allowed: false,
            ErrorCode: errorCode,
            ConflictSource: conflictSource,
            RequiresMcpLock: false,
            McpLockWaitMs: 0,
            MustCancelActiveMcpFirst: false,
            MustStopNonInteractiveAutomation: false,
            SetsMcpWriteActive: false);
}
