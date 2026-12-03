using System.Diagnostics;

namespace ChingSerials.Core.Mcp;

/// <summary>
/// Deterministic, transport-agnostic policy gate. Every evaluation (including denials) is audited.
/// Steps run in the normative order from Spec 12 §2.4: master switch, pause, rate limit, tab/scope,
/// capability tier, and blocking-wait slots.
/// </summary>
public sealed class McpPolicyGate
{
    private readonly IMcpAuthorizationContext _authorizationContext;
    private readonly IMcpRuntimeState _runtimeState;
    private readonly IMcpAuditSink _auditSink;
    private readonly TimeProvider _timeProvider;

    private readonly Lock _rateLock = new();
    private readonly Queue<DateTimeOffset> _globalCalls = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _connectionCalls = new(StringComparer.Ordinal);

    private readonly Lock _slotLock = new();
    private readonly Dictionary<Guid, int> _tabWaits = new();
    private readonly Dictionary<string, int> _connectionWaits = new(StringComparer.Ordinal);
    private int _globalWaits;

    public McpPolicyGate(
        IMcpAuthorizationContext authorizationContext,
        IMcpRuntimeState runtimeState,
        IMcpAuditSink auditSink,
        TimeProvider? timeProvider = null)
    {
        _authorizationContext = authorizationContext
            ?? throw new ArgumentNullException(nameof(authorizationContext));
        _runtimeState = runtimeState ?? throw new ArgumentNullException(nameof(runtimeState));
        _auditSink = auditSink ?? throw new ArgumentNullException(nameof(auditSink));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public McpPolicyDecision Evaluate(McpPolicyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var start = Stopwatch.GetTimestamp();
        McpPolicyDecision Audit(McpPolicyDecision decision)
        {
            _auditSink.Record(new McpAuditEntry(
                Timestamp: _timeProvider.GetUtcNow(),
                Transport: request.Transport,
                ConnectionId: request.ConnectionId,
                ClientProcessId: request.ClientProcessId,
                OperationName: request.OperationName,
                TabId: request.TabId,
                Succeeded: decision.Allowed,
                ErrorCode: decision.ErrorCode,
                ElapsedMs: (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                BytesTransferred: null));
            return decision;
        }

        var settings = _runtimeState.CurrentSettings;
        var profile = _runtimeState.GetEffectiveProfile();

        // Step 1: master switch.
        if (!profile.BypassMasterSettingsSwitch && !settings.IsEnabled)
        {
            return Audit(McpPolicyDecision.Deny(McpErrorCodes.McpDisabled, "MCP is disabled in Settings."));
        }

        // Step 2: Emergency Pause.
        if (_runtimeState.IsEmergencyPaused)
        {
            return Audit(McpPolicyDecision.Deny(McpErrorCodes.Paused, "MCP is paused. Resume it in Ching Serials."));
        }

        // Step 3: sliding one-second rate limits (global + per connection).
        var globalCap = Math.Clamp(settings.MaxCallsPerSecond, 1, 100);
        var perConnectionCap = Math.Max(1, (int)Math.Ceiling(globalCap / 2.0));
        if (!TryPassRateLimit(request.ConnectionId, globalCap, perConnectionCap, _timeProvider.GetUtcNow()))
        {
            return Audit(McpPolicyDecision.Deny(
                McpErrorCodes.RateLimited,
                "MCP call rate limit exceeded; retry shortly."));
        }

        // Step 4: target tab and scope.
        if (EvaluateTabAndScope(request, profile) is { } denial)
        {
            return Audit(McpPolicyDecision.Deny(denial.ErrorCode, denial.Message));
        }

        // Step 5: capability tier.
        var capabilityError = EvaluateCapability(request.Capability, profile);
        if (capabilityError is not null)
        {
            return Audit(McpPolicyDecision.Deny(
                capabilityError,
                $"The '{request.Capability}' MCP capability is disabled."));
        }

        // Step 6: blocking wait slots.
        if (!request.IsBlockingWait)
        {
            return Audit(McpPolicyDecision.Allow());
        }

        var globalWaits = Math.Clamp(settings.MaxConcurrentWaits, 1, 64);
        var perTabWaits = Math.Clamp(
            settings.MaxConcurrentWaitsPerTab,
            1,
            Math.Min(16, globalWaits));
        var perConnectionWaits = Math.Max(1, (int)Math.Ceiling(globalWaits / 2.0));

        // Ownership of the lease transfers to the returned decision (released when it is disposed).
#pragma warning disable CA2000
        var lease = TryAcquireWaitSlot(request.TabId, request.ConnectionId, globalWaits, perTabWaits, perConnectionWaits);
        if (lease is null)
        {
            return Audit(McpPolicyDecision.Deny(
                McpErrorCodes.WaitLimitExceeded,
                "MCP wait-slot limit exceeded; a blocking call is already in progress."));
        }

        try
        {
            return Audit(McpPolicyDecision.Allow(lease));
        }
        catch
        {
            lease.Dispose();
            throw;
        }
#pragma warning restore CA2000
    }

    /// <summary>True when <paramref name="pinnedPortSpec"/> is null (no pin) or matches the port/fingerprint.</summary>
    public static bool IsPortAllowedByPin(string? pinnedPortSpec, string? portName, string? deviceFingerprint)
    {
        if (string.IsNullOrWhiteSpace(pinnedPortSpec))
        {
            return true;
        }

        return (!string.IsNullOrWhiteSpace(portName)
                && string.Equals(pinnedPortSpec, portName, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(deviceFingerprint)
                && string.Equals(pinnedPortSpec, deviceFingerprint, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Drops per-connection rate/wait bookkeeping when a client disconnects.</summary>
    public void ForgetConnection(string connectionId)
    {
        if (string.IsNullOrEmpty(connectionId))
        {
            return;
        }

        lock (_rateLock)
        {
            _connectionCalls.Remove(connectionId);
        }

        lock (_slotLock)
        {
            // Only remove idle wait bookkeeping; active WaitSlotLease.Dispose() cleans up its own entry
            // so a reused connectionId cannot lose track of in-flight leases.
            if (_connectionWaits.TryGetValue(connectionId, out var active) && active <= 0)
            {
                _connectionWaits.Remove(connectionId);
            }
        }
    }

    internal int ActiveWaitCount
    {
        get
        {
            lock (_slotLock)
            {
                return _globalWaits;
            }
        }
    }

    internal int GetConnectionWaitCount(string connectionId)
    {
        lock (_slotLock)
        {
            return _connectionWaits.TryGetValue(connectionId, out var count) ? count : 0;
        }
    }

    internal int GetTabWaitCount(Guid tabId)
    {
        lock (_slotLock)
        {
            return _tabWaits.TryGetValue(tabId, out var count) ? count : 0;
        }
    }

    private McpDenial? EvaluateTabAndScope(McpPolicyRequest request, McpPolicyProfile profile)
    {
        var pinnedPortSpec = profile.PinnedPortSpec;
        var hasPin = !string.IsNullOrWhiteSpace(pinnedPortSpec);

        if (request.IsCreateTab)
        {
            if (profile.EffectiveScope != McpAccessScope.AllPorts)
            {
                return new McpDenial(
                    McpErrorCodes.TabMcpNotAuthorized,
                    "create_tab requires AllPorts scope.");
            }

            if (hasPin)
            {
                return new McpDenial(
                    McpErrorCodes.TabMcpNotAuthorized,
                    "create_tab requires --all-ports and is not available with a pinned headless port.");
            }
        }
        else if (hasPin
            && request.IsConnectionOperation
            && !string.IsNullOrWhiteSpace(request.RequestedPortOrFingerprint)
            && !IsPortAllowedByPin(pinnedPortSpec, request.RequestedPortOrFingerprint, request.RequestedPortOrFingerprint))
        {
            return new McpDenial(
                McpErrorCodes.TabMcpNotAuthorized,
                "The requested port is outside the pinned headless port.");
        }

        if (request.TabId is not Guid tabId)
        {
            return null;
        }

        var tab = _authorizationContext.TryGetTab(tabId);
        if (tab is null)
        {
            return new McpDenial(
                McpErrorCodes.TabNotFound,
                "The requested tab does not exist.");
        }

        if (tab.Kind == McpTabKind.BusMonitor
            && !request.AllowOnBusMonitor
            && request.Capability is McpCapability.Write or McpCapability.HardwareControl)
        {
            return new McpDenial(
                McpErrorCodes.BusMonitorReadOnly,
                "Bus Monitor tabs are read-only for MCP.");
        }

        if (profile.EffectiveScope == McpAccessScope.PerTab && !tab.IsMcpEnabled)
        {
            return new McpDenial(
                McpErrorCodes.TabMcpNotAuthorized,
                "MCP is not authorized for this tab.");
        }

        if (request.IsConnectionOperation
            && profile.EffectiveScope == McpAccessScope.PerTab
            && request.ExpectedDeviceFingerprint is not null
            && !string.Equals(tab.DeviceFingerprint, request.ExpectedDeviceFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return new McpDenial(
                McpErrorCodes.TabMcpNotAuthorized,
                "The requested device does not match the authorized device for this tab.");
        }

        if (hasPin && request.IsConnectionOperation)
        {
            // close/release_for_flash/reconnect on an existing pinned tab may omit port_name; in that case
            // fall back to the tab identity, and only deny when a known identity contradicts the pin.
            var candidate = request.RequestedPortOrFingerprint;
            if (string.IsNullOrWhiteSpace(candidate))
            {
                candidate = request.ExpectedDeviceFingerprint;
            }

            if (string.IsNullOrWhiteSpace(candidate))
            {
                candidate = tab.DeviceFingerprint;
            }

            if (!string.IsNullOrWhiteSpace(candidate)
                && !IsPortAllowedByPin(pinnedPortSpec, candidate, candidate))
            {
                return new McpDenial(
                    McpErrorCodes.TabMcpNotAuthorized,
                    "The tab device is outside the pinned headless port.");
            }
        }

        return null;
    }

    private static string? EvaluateCapability(McpCapability capability, McpPolicyProfile profile) =>
        capability switch
        {
            McpCapability.Read when !profile.AllowRead => McpErrorCodes.ReadDisabled,
            McpCapability.Write when !profile.AllowWrite => McpErrorCodes.WriteDisabled,
            McpCapability.HardwareControl when !profile.AllowHardwareControl => McpErrorCodes.HwControlDisabled,
            McpCapability.Capture when !profile.AllowCapture => McpErrorCodes.CaptureDisabled,
            _ => null,
        };

    private bool TryPassRateLimit(string connectionId, int globalCap, int perConnectionCap, DateTimeOffset now)
    {
        lock (_rateLock)
        {
            Prune(_globalCalls, now);
            _connectionCalls.TryGetValue(connectionId, out var connectionCalls);
            if (connectionCalls is not null)
            {
                Prune(connectionCalls, now);
                if (connectionCalls.Count == 0)
                {
                    _connectionCalls.Remove(connectionId);
                    connectionCalls = null;
                }
            }

            // Periodically sweep idle connections when the map grows (e.g. stateless HTTP callers).
            if (_connectionCalls.Count > 64)
            {
                List<string>? staleIds = null;
                foreach (var entry in _connectionCalls)
                {
                    Prune(entry.Value, now);
                    if (entry.Value.Count == 0)
                    {
                        (staleIds ??= []).Add(entry.Key);
                    }
                }

                if (staleIds is not null)
                {
                    for (var i = 0; i < staleIds.Count; i++)
                    {
                        _connectionCalls.Remove(staleIds[i]);
                    }
                }
            }

            var connectionCount = connectionCalls?.Count ?? 0;
            if (_globalCalls.Count >= globalCap || connectionCount >= perConnectionCap)
            {
                // Denied calls must not consume global quota, or one spammy connection could starve
                // every other connection.
                return false;
            }

            if (connectionCalls is null)
            {
                connectionCalls = new Queue<DateTimeOffset>();
                _connectionCalls[connectionId] = connectionCalls;
            }

            _globalCalls.Enqueue(now);
            connectionCalls.Enqueue(now);
            return true;
        }
    }

    private static void Prune(Queue<DateTimeOffset> calls, DateTimeOffset now)
    {
        var cutoff = now - TimeSpan.FromSeconds(1);
        while (calls.Count > 0 && calls.Peek() <= cutoff)
        {
            calls.Dequeue();
        }
    }

    private WaitSlotLease? TryAcquireWaitSlot(
        Guid? tabId,
        string connectionId,
        int globalCap,
        int perTabCap,
        int perConnectionCap)
    {
        lock (_slotLock)
        {
            if (_globalWaits >= globalCap)
            {
                return null;
            }

            if (tabId is Guid id
                && _tabWaits.TryGetValue(id, out var tabCount)
                && tabCount >= perTabCap)
            {
                return null;
            }

            if (_connectionWaits.TryGetValue(connectionId, out var connectionCount)
                && connectionCount >= perConnectionCap)
            {
                return null;
            }

            _globalWaits++;
            if (tabId is Guid tabKey)
            {
                _tabWaits[tabKey] = (_tabWaits.TryGetValue(tabKey, out var current) ? current : 0) + 1;
            }

            _connectionWaits[connectionId] =
                (_connectionWaits.TryGetValue(connectionId, out var perConnection) ? perConnection : 0) + 1;

            return new WaitSlotLease(this, tabId, connectionId);
        }
    }

    private void ReleaseWaitSlot(Guid? tabId, string connectionId)
    {
        lock (_slotLock)
        {
            _globalWaits = Math.Max(0, _globalWaits - 1);

            if (tabId is Guid tabKey && _tabWaits.TryGetValue(tabKey, out var tabCount))
            {
                if (tabCount <= 1)
                {
                    _tabWaits.Remove(tabKey);
                }
                else
                {
                    _tabWaits[tabKey] = tabCount - 1;
                }
            }

            if (_connectionWaits.TryGetValue(connectionId, out var connectionCount))
            {
                if (connectionCount <= 1)
                {
                    _connectionWaits.Remove(connectionId);
                }
                else
                {
                    _connectionWaits[connectionId] = connectionCount - 1;
                }
            }
        }
    }

    private readonly record struct McpDenial(string ErrorCode, string Message);

    private sealed class WaitSlotLease : IDisposable
    {
        private readonly McpPolicyGate _owner;
        private readonly Guid? _tabId;
        private readonly string _connectionId;
        private int _released;

        internal WaitSlotLease(McpPolicyGate owner, Guid? tabId, string connectionId)
        {
            _owner = owner;
            _tabId = tabId;
            _connectionId = connectionId;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _owner.ReleaseWaitSlot(_tabId, _connectionId);
            }
        }
    }
}
