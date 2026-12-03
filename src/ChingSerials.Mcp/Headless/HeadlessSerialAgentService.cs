using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;
using ChingSerials.Mcp.Protocol;

namespace ChingSerials.Mcp.Headless;

/// <summary>Authorization inputs for one <c>--headless</c> process (Spec 12 §7.5).</summary>
internal sealed record HeadlessOptions(
    string? PortSpec,
    int BaudRate,
    bool AllowWrite,
    bool AllowHardwareControl,
    bool AllowCapture,
    bool AllPorts);

/// <summary>
/// Self-contained <see cref="ISerialAgentService"/> for <c>--headless</c>. It reads no settings files,
/// creates a separate authorization boundary, pins optionally to one port, and opens ports with
/// <c>8N1</c> and DTR/RTS held low (Spec 12 §7.5, ADR-0011 §2.2).
/// </summary>
internal sealed partial class HeadlessSerialAgentService :
    ISerialAgentService,
    IMcpAuthorizationContext,
    IMcpRuntimeState,
    IAsyncDisposable
{
    private const string HostRole = "headless";
    private const string RunnerTapId = "mcp-interactive-sequence";
    private const string CaptureTapId = "mcp-capture";

    private readonly HeadlessOptions _options;
    private readonly ISerialTransportFactory _transportFactory;
    private readonly IPortDiscoveryService _discovery;
    private readonly IStoragePaths _storagePaths;
    private readonly IChecksumRegistry _checksumRegistry;
    private readonly McpOperationCoordinator _coordinator;
    private readonly FrameReadQueryEngine _readEngine;
    private readonly McpAuditLog _auditLog = new();
    private readonly McpPolicyGate _policyGate;
    private readonly McpSettings _settings;
    private readonly Lock _tabsLock = new();
    private readonly Dictionary<Guid, HeadlessTab> _tabs = new();
    private readonly bool _ownsCoordinator;
    private bool _disposed;

    public HeadlessSerialAgentService(
        HeadlessOptions options,
        ISerialTransportFactory transportFactory,
        IPortDiscoveryService discovery,
        IStoragePaths storagePaths,
        IChecksumRegistry? checksumRegistry = null,
        McpOperationCoordinator? coordinator = null,
        FrameReadQueryEngine? readEngine = null,
        McpAuditLog? auditLog = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(transportFactory);
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(storagePaths);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.BaudRate);

        _options = options;
        _transportFactory = transportFactory;
        _discovery = discovery;
        _storagePaths = storagePaths;
        _checksumRegistry = checksumRegistry ?? new ChecksumRegistry();
        _ownsCoordinator = coordinator is null;
        _coordinator = coordinator ?? new McpOperationCoordinator();
        _readEngine = readEngine ?? new FrameReadQueryEngine();
        if (auditLog is not null)
        {
            _auditLog = auditLog;
        }

        _settings = new McpSettings(
            IsEnabled: true,
            Scope: McpAccessScope.AllPorts,
            AllowRead: true,
            AllowWrite: options.AllowWrite,
            AllowHardwareControl: options.AllowHardwareControl,
            AllowCapture: options.AllowCapture,
            MaxCallsPerSecond: 50,
            MaxConcurrentWaits: 16,
            MaxConcurrentWaitsPerTab: 4);

        _policyGate = new McpPolicyGate(this, this, _auditLog, timeProvider);
    }

    public McpSettings CurrentSettings => _settings;

    public McpPolicyProfile GetEffectiveProfile() => new(
        BypassMasterSettingsSwitch: true,
        EffectiveScope: McpAccessScope.AllPorts,
        AllowRead: true,
        AllowWrite: _options.AllowWrite,
        AllowHardwareControl: _options.AllowHardwareControl,
        AllowCapture: _options.AllowCapture,
        PinnedPortSpec: _options.PortSpec);

    public bool IsEmergencyPaused => false;

    public event EventHandler? PolicyOrPauseChanged
    {
        add { }
        remove { }
    }

    /// <summary>Synthetic tab id derived from SHA-256 of <c>headless:&lt;NORMALIZED_PORT&gt;</c>.</summary>
    public static Guid ComputeSyntheticTabId(string portName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);
        var normalized = NormalizePortName(portName);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes("headless:" + normalized));
        return new Guid(digest.AsSpan(0, 16));
    }

    internal static string NormalizePortName(string portName) =>
        DeviceIdentityParser.NormalizePortName(portName);

    /// <summary>
    /// Resolves and opens the pinned port (if any) with <c>8N1</c> and DTR/RTS low.
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_options.PortSpec is not { } spec)
        {
            return;
        }

        var descriptor = ResolvePort(spec)
            ?? throw new McpRelayUpstreamException(
                McpErrorCodes.PortNotFound,
                $"The pinned port or fingerprint '{spec}' was not found.");

        await OpenNewTabAsync(descriptor, HeadlessConfig(_options.BaudRate), cancellationToken).ConfigureAwait(false);
    }

    public Task<AgentResult<McpDiscoverResult>> DiscoverAsync(
        McpRequestContext context,
        CancellationToken cancellationToken = default)
    {
        using var decision = Evaluate(context, "serial_discover", McpCapability.Read);
        if (!decision.Allowed)
        {
            return Task.FromResult(Deny<McpDiscoverResult>(decision));
        }

        return Task.FromResult(AgentResult<McpDiscoverResult>.Ok(BuildDiscoverResult()));
    }

    public async Task<AgentResult<ConnectionOperationResult>> ExecuteConnectionAsync(
        McpRequestContext context,
        McpConnectionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var tab = request.TabId is Guid tabId ? FindTab(tabId) : null;

        // Pinned-port and --all-ports rules are enforced before the generic gate so the agent gets a
        // precise, headless-specific diagnostic (ADR-0011 §2.2).
        if (_options.PortSpec is { } pin)
        {
            if (request.CreateTab)
            {
                return AgentResult<ConnectionOperationResult>.Fail(
                    McpErrorCodes.TabMcpNotAuthorized,
                    "create_tab is not available with a pinned headless port.");
            }

            if (request.Action == McpConnectionAction.Open)
            {
                var requested = request.PortName ?? request.DeviceFingerprint;
                if (!string.IsNullOrWhiteSpace(requested) && !MatchesPin(pin, requested))
                {
                    return AgentResult<ConnectionOperationResult>.Fail(
                        McpErrorCodes.TabMcpNotAuthorized,
                        "The requested port is outside the pinned headless port.");
                }
            }
        }

        if (request.CreateTab && !_options.AllPorts)
        {
            return AgentResult<ConnectionOperationResult>.Fail(
                McpErrorCodes.TabMcpNotAuthorized,
                "create_tab requires --all-ports.");
        }

        if (request.CreateTab && request.Action != McpConnectionAction.Open)
        {
            return AgentResult<ConnectionOperationResult>.Fail(
                McpErrorCodes.InvalidArgument,
                "create_tab is only valid for action='open'.");
        }

        var gateCandidate = ComputeGateCandidate(request, tab);
        using var decision = Evaluate(
            context,
            "serial_connection",
            McpCapability.HardwareControl,
            request.TabId,
            connectionOperation: true,
            requestedPortOrFingerprint: gateCandidate,
            expectedDeviceFingerprint: request.ExpectedDeviceFingerprint,
            isCreateTab: request.CreateTab);

        if (!decision.Allowed)
        {
            return Deny<ConnectionOperationResult>(decision);
        }

        using var linked = _coordinator.CreateLinkedOperationCts(
            context.ConnectionId,
            request.TabId,
            context.IsHttp,
            cancellationToken);

        try
        {
            return request.Action switch
            {
                McpConnectionAction.Open => await OpenAsync(tab, request, linked.Token).ConfigureAwait(false),
                McpConnectionAction.Close => await CloseAsync(tab, request, linked.Token).ConfigureAwait(false),
                McpConnectionAction.Reconnect => await ReconnectAsync(tab, request, linked.Token).ConfigureAwait(false),
                McpConnectionAction.ReleaseForFlash => await ReleaseForFlashAsync(tab, request, linked.Token)
                    .ConfigureAwait(false),
                _ => AgentResult<ConnectionOperationResult>.Fail(
                    McpErrorCodes.InvalidArgument,
                    "Unknown connection action."),
            };
        }
        catch (OperationCanceledException)
        {
            return AgentResult<ConnectionOperationResult>.Fail(
                McpErrorCodes.Cancelled,
                "The connection operation was cancelled.");
        }
    }

    public async Task<AgentResult<McpReadResult>> ReadFramesAsync(
        McpRequestContext context,
        McpReadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var decision = Evaluate(
            context,
            "serial_read",
            McpCapability.Read,
            request.TabId,
            isBlockingWait: request.WaitTimeoutMs > 0);

        if (!decision.Allowed)
        {
            return Deny<McpReadResult>(decision);
        }

        var tab = FindTab(request.TabId);
        if (tab is null)
        {
            return AgentResult<McpReadResult>.Fail(
                McpErrorCodes.TabNotFound,
                "The requested tab does not exist.");
        }

        using var linked = _coordinator.CreateLinkedOperationCts(
            context.ConnectionId,
            request.TabId,
            context.IsHttp,
            cancellationToken);

        return await _readEngine
            .ReadAsync(McpReadableSession.ForPortSession(tab.Session, tab.TabId), request, linked.Token)
            .ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _coordinator.CancelServer();

        HeadlessTab[] tabs;
        lock (_tabsLock)
        {
            tabs = _tabs.Values.ToArray();
            _tabs.Clear();
        }

        foreach (var tab in tabs)
        {
            await tab.DisposeAsync().ConfigureAwait(false);
        }

        if (_ownsCoordinator)
        {
            _coordinator.Dispose();
        }
    }

    private static AgentResult<T> Deny<T>(McpPolicyDecision decision) =>
        AgentResult<T>.Fail(decision.ErrorCode, decision.Message ?? decision.ErrorCode);

    private McpPolicyDecision Evaluate(
        McpRequestContext context,
        string operationName,
        McpCapability capability,
        Guid? tabId = null,
        bool isBlockingWait = false,
        bool connectionOperation = false,
        string? requestedPortOrFingerprint = null,
        string? expectedDeviceFingerprint = null,
        bool isCreateTab = false) =>
        _policyGate.Evaluate(
            new McpPolicyRequest(
                operationName,
                capability,
                context.Transport,
                context.ConnectionId,
                context.ClientProcessId,
                tabId,
                isCreateTab,
                isBlockingWait,
                connectionOperation,
                requestedPortOrFingerprint,
                expectedDeviceFingerprint));

    private HeadlessTab? FindTab(Guid tabId)
    {
        lock (_tabsLock)
        {
            return _tabs.TryGetValue(tabId, out var tab) ? tab : null;
        }
    }

    private IReadOnlyList<PortDescriptor> GetVisiblePorts()
    {
        var ports = _discovery.GetPorts();
        if (_options.PortSpec is not { } pin)
        {
            return ports;
        }

        return ports.Where(descriptor => DescriptorMatchesPin(descriptor, pin)).ToArray();
    }

    private PortDescriptor? ResolvePort(string portNameOrFingerprint)
    {
        var spec = portNameOrFingerprint.Trim();
        return _discovery.GetPorts().FirstOrDefault(descriptor =>
            string.Equals(descriptor.PortName, spec, StringComparison.OrdinalIgnoreCase)
            || string.Equals(descriptor.Identity.Fingerprint, spec, StringComparison.OrdinalIgnoreCase));
    }

    private PortDescriptor? ResolveReconnectCandidate(HeadlessTab tab, McpConnectionRequest request)
    {
        var explicitSpec = request.PortName ?? request.ExpectedDeviceFingerprint;
        if (!string.IsNullOrWhiteSpace(explicitSpec))
        {
            var direct = ResolvePort(explicitSpec);
            if (direct is not null)
            {
                return direct;
            }
        }

        var ports = _discovery.GetPorts();
        if (ports.Count == 0)
        {
            return null;
        }

        // 1. Exact prior fingerprint match.
        if (tab.Identity?.Fingerprint is { } fingerprint)
        {
            var byFingerprint = ports.FirstOrDefault(p =>
                string.Equals(p.Identity.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase));
            if (byFingerprint is not null)
            {
                return byFingerprint;
            }
        }

        // 2. Unique VID/PID match when the device re-enumerated without a conflicting serial number.
        var vid = tab.Identity?.VendorId;
        var pid = tab.Identity?.ProductId;
        if (!string.IsNullOrWhiteSpace(vid) && !string.IsNullOrWhiteSpace(pid))
        {
            var byVidPid = ports
                .Where(p => string.Equals(p.Identity.VendorId, vid, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(p.Identity.ProductId, pid, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (byVidPid.Count == 1
                && (string.IsNullOrWhiteSpace(tab.Identity?.SerialNumber)
                    || string.IsNullOrWhiteSpace(byVidPid[0].Identity.SerialNumber)
                    || string.Equals(tab.Identity.SerialNumber, byVidPid[0].Identity.SerialNumber, StringComparison.OrdinalIgnoreCase)))
            {
                return byVidPid[0];
            }
        }

        // 3. Fallback to original port name (e.g. com0com virtual ports without VID/PID).
        if (!string.IsNullOrWhiteSpace(tab.PortName) && (string.IsNullOrWhiteSpace(vid) || string.IsNullOrWhiteSpace(pid)))
        {
            return ports.FirstOrDefault(p =>
                string.Equals(p.PortName, tab.PortName, StringComparison.OrdinalIgnoreCase));
        }

        return null;
    }

    private bool MatchesPin(string pin, string candidate)
    {
        if (string.Equals(pin, candidate, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var descriptor = ResolvePort(candidate);
        return descriptor is not null && DescriptorMatchesPin(descriptor, pin);
    }

    private static bool DescriptorMatchesPin(PortDescriptor descriptor, string pin) =>
        string.Equals(descriptor.PortName, pin, StringComparison.OrdinalIgnoreCase)
        || string.Equals(descriptor.Identity.Fingerprint, pin, StringComparison.OrdinalIgnoreCase);

    private string? ComputeGateCandidate(McpConnectionRequest request, HeadlessTab? tab)
    {
        var requested = request.PortName ?? request.DeviceFingerprint;

        if (_options.PortSpec is not { } pin)
        {
            return requested;
        }

        if (!string.IsNullOrWhiteSpace(requested))
        {
            return MatchesPin(pin, requested) ? pin : requested;
        }

        if (request.ExpectedDeviceFingerprint is { } expected && MatchesPin(pin, expected))
        {
            return pin;
        }

        if (tab?.PortName is { } tabPort && MatchesPin(pin, tabPort))
        {
            return pin;
        }

        return pin;
    }

    private McpDiscoverResult BuildDiscoverResult()
    {
        HeadlessTab[] tabs;
        lock (_tabsLock)
        {
            tabs = _tabs.Values.ToArray();
        }

        var visiblePorts = GetVisiblePorts();
        var leaseByPort = tabs
            .Where(static tab => !string.IsNullOrWhiteSpace(tab.PortName) && !tab.IsReleasedForFlash)
            .GroupBy(static tab => tab.PortName!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First().TabId, StringComparer.OrdinalIgnoreCase);

        var ports = visiblePorts
            .Select(descriptor => ToPortInfo(
                descriptor,
                leaseByPort.TryGetValue(descriptor.PortName, out var tabId) ? tabId : null))
            .ToArray();

        return new McpDiscoverResult(
            ports,
            [.. tabs.Select(BuildTabInfo)],
            [.. _checksumRegistry.All.Select(static provider => provider.Id)],
            HostRole);
    }

    private static McpPortInfo ToPortInfo(PortDescriptor descriptor, Guid? leasedByTabId) => new(
        descriptor.PortName,
        descriptor.FriendlyName,
        descriptor.Identity.VendorId,
        descriptor.Identity.ProductId,
        descriptor.Identity.SerialNumber,
        descriptor.Identity.Fingerprint,
        leasedByTabId);

    private static McpTabInfo BuildTabInfo(HeadlessTab tab)
    {
        var modes = new List<string>(2);
        if (tab.Runner.Status.Mode != SequenceRunMode.Idle || tab.Runner.Status.IsStepInFlight)
        {
            modes.Add("mcp_sequence");
        }

        if (tab.Capture?.IsRecording == true)
        {
            modes.Add("mcp_capture");
        }

        return new McpTabInfo
        {
            TabId = tab.TabId,
            Kind = "serial",
            Title = tab.Title,
            State = DescribeState(tab.Session.State),
            ReleasedForFlash = tab.IsReleasedForFlash,
            PortName = tab.PortName,
            Config = tab.Session.CurrentConfig,
            Framing = McpFramingInfo.FromOptions(tab.Session.FramingOptions),
            Pins = McpPinsInfo.FromPins(tab.Session.CurrentPins),
            McpAuthorized = true,
            LatestSeq = tab.Session.Frames.LatestSequenceId,
            Traffic = McpTrafficInfo.FromSnapshot(tab.Session.Traffic),
            ActiveModes = modes,
        };
    }

    private static string DescribeState(SessionState state) => state switch
    {
        SessionState.Connected => "connected",
        SessionState.Connecting => "connecting",
        SessionState.Reconnecting => "reconnecting",
        _ => "disconnected",
    };

    private static SerialConfig HeadlessConfig(int baudRate) => new(
        BaudRate: baudRate,
        DataBits: 8,
        Parity: SerialParity.None,
        StopBits: SerialStopBits.One,
        FlowControl: SerialFlowControl.None,
        InitialDtr: false,
        InitialRts: false);

    private async Task<HeadlessTab> OpenNewTabAsync(
        PortDescriptor descriptor,
        SerialConfig config,
        CancellationToken cancellationToken)
    {
#pragma warning disable CA2000 // Ownership transfers to the HeadlessTab; the catch path and DisposeAsync release both.
        var session = new PortSession(_transportFactory, _discovery, _checksumRegistry);
        var runner = new InteractiveSequenceRunner(RunnerTapId);
#pragma warning restore CA2000
        var tab = new HeadlessTab(
            ComputeSyntheticTabId(descriptor.PortName),
            descriptor.PortName,
            descriptor,
            session,
            runner);

        try
        {
            session.AttachTap(runner);
            await session
                .ConnectAsync(descriptor, config, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            await tab.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        HeadlessTab? existing = null;
        HeadlessTab? duplicate = null;
        lock (_tabsLock)
        {
            if (_tabs.TryGetValue(tab.TabId, out var winner))
            {
                // Another caller won the race; keep the first tab and discard this one.
                existing = winner;
                duplicate = tab;
            }
            else
            {
                _tabs[tab.TabId] = tab;
            }
        }

        if (duplicate is not null)
        {
            // Dispose outside the lock: DisposeAsync awaits session/runner teardown.
            await duplicate.DisposeAsync().ConfigureAwait(false);
            return existing!;
        }

        return tab;
    }

    private async Task<AgentResult<ConnectionOperationResult>> OpenAsync(
        HeadlessTab? tab,
        McpConnectionRequest request,
        CancellationToken cancellationToken)
    {
        if (tab is null)
        {
            if (!request.CreateTab)
            {
                // A pinned headless process pre-registers its tab; look it up by synthetic id
                // so open-after-close reconnects the existing tab instead of returning stale state.
                if (_options.PortSpec is { } pin)
                {
                    var pinnedDescriptor = ResolvePort(request.PortName ?? request.DeviceFingerprint ?? pin);
                    if (pinnedDescriptor is null)
                    {
                        return AgentResult<ConnectionOperationResult>.Fail(
                            McpErrorCodes.PortNotFound,
                            "The pinned port is not currently attached.");
                    }

                    var existingPinned = FindTab(ComputeSyntheticTabId(pinnedDescriptor.PortName));
                    if (existingPinned is not null)
                    {
                        return await OpenExistingTabAsync(existingPinned, pinnedDescriptor, request, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    return await OpenDescriptorAsync(null, pinnedDescriptor, request, cancellationToken)
                        .ConfigureAwait(false);
                }

                return AgentResult<ConnectionOperationResult>.Fail(
                    McpErrorCodes.InvalidArgument,
                    "tab_id or create_tab=true is required for a headless open.");
            }

            var descriptor = ResolvePort(request.PortName ?? request.DeviceFingerprint ?? string.Empty);
            if (descriptor is null)
            {
                return AgentResult<ConnectionOperationResult>.Fail(
                    McpErrorCodes.PortNotFound,
                    "The requested port is not currently attached.");
            }

            var existingForPort = FindTab(ComputeSyntheticTabId(descriptor.PortName));
            if (existingForPort is not null)
            {
                return await OpenExistingTabAsync(existingForPort, descriptor, request, cancellationToken)
                    .ConfigureAwait(false);
            }

            return await OpenDescriptorAsync(null, descriptor, request, cancellationToken).ConfigureAwait(false);
        }

        var target = ResolvePort(
            request.PortName
            ?? request.DeviceFingerprint
            ?? tab.PortName
            ?? string.Empty);

        return await OpenExistingTabAsync(tab, target, request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AgentResult<ConnectionOperationResult>> OpenExistingTabAsync(
        HeadlessTab tab,
        PortDescriptor? resolvedTarget,
        McpConnectionRequest request,
        CancellationToken cancellationToken)
    {
        if (tab.IsReleasedForFlash)
        {
            return AgentResult<ConnectionOperationResult>.Fail(
                McpErrorCodes.ReleasedForFlash,
                "The tab was released for flashing; use serial_connection reconnect.");
        }

        var effectiveConfig = BuildConfig(request.Config);

        if (tab.Session.State == SessionState.Connected)
        {
            if (IsSameTarget(tab, request) && tab.Session.CurrentConfig == effectiveConfig)
            {
                // Idempotent open: the tab is already connected exactly as requested.
                return AgentResult<ConnectionOperationResult>.Ok(
                    new ConnectionOperationResult(
                        tab.TabId,
                        tab.Session.State,
                        IsConnected: true,
                        tab.IsReleasedForFlash,
                        tab.PortName,
                        PortChanged: false));
            }

            return AgentResult<ConnectionOperationResult>.Fail(
                McpErrorCodes.AlreadyConnected,
                $"Tab {tab.TabId} is already connected to {tab.PortName} with a different port or configuration.");
        }

        if (resolvedTarget is null)
        {
            return AgentResult<ConnectionOperationResult>.Fail(
                McpErrorCodes.PortNotFound,
                "The requested port is not currently attached.");
        }

        return await OpenDescriptorAsync(tab, resolvedTarget, request, cancellationToken).ConfigureAwait(false);
    }

    private bool IsSameTarget(HeadlessTab tab, McpConnectionRequest request)
    {
        var requested = request.PortName ?? request.DeviceFingerprint;
        if (string.IsNullOrWhiteSpace(requested))
        {
            return true;
        }

        if (tab.PortName is { } current
            && string.Equals(
                DeviceIdentityParser.NormalizePortName(requested),
                DeviceIdentityParser.NormalizePortName(current),
                StringComparison.Ordinal))
        {
            return true;
        }

        if (tab.Identity?.Fingerprint is { } fingerprint
            && string.Equals(requested, fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return ResolvePort(requested) is { } descriptor
            && tab.PortName is { } tabPort
            && string.Equals(
                DeviceIdentityParser.NormalizePortName(descriptor.PortName),
                DeviceIdentityParser.NormalizePortName(tabPort),
                StringComparison.Ordinal);
    }

    private async Task<AgentResult<ConnectionOperationResult>> OpenDescriptorAsync(
        HeadlessTab? existing,
        PortDescriptor descriptor,
        McpConnectionRequest request,
        CancellationToken cancellationToken)
    {
        var previousPort = existing?.PortName;

        try
        {
            HeadlessTab tab;
            if (existing is null)
            {
                tab = await OpenNewTabAsync(descriptor, BuildConfig(request.Config), cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                existing.UpdateDescriptor(descriptor);
                await existing.Session
                    .ConnectAsync(descriptor, BuildConfig(request.Config), cancellationToken)
                    .ConfigureAwait(false);
                tab = existing;
            }

            tab.IsReleasedForFlash = false;
            var portChanged = !string.Equals(previousPort, tab.PortName, StringComparison.OrdinalIgnoreCase);
            return AgentResult<ConnectionOperationResult>.Ok(
                new ConnectionOperationResult(
                    tab.TabId,
                    tab.Session.State,
                    tab.Session.State == SessionState.Connected,
                    tab.IsReleasedForFlash,
                    tab.PortName,
                    portChanged));
        }
        catch (SerialTransportException ex)
        {
            return AgentResult<ConnectionOperationResult>.Fail(MapTransportError(ex), ex.Message);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return AgentResult<ConnectionOperationResult>.Fail(McpErrorCodes.TransportError, ex.Message);
        }
    }

    private SerialConfig BuildConfig(SerialConfig? requested) => requested is null
        ? HeadlessConfig(_options.BaudRate)
        : requested with { InitialDtr = false, InitialRts = false };

    private static async Task<AgentResult<ConnectionOperationResult>> CloseAsync(
        HeadlessTab? tab,
        McpConnectionRequest request,
        CancellationToken cancellationToken)
    {
        if (tab is null)
        {
            return AgentResult<ConnectionOperationResult>.Fail(
                McpErrorCodes.TabNotFound,
                "The requested tab does not exist.");
        }

        await tab.Session.DisconnectAsync(cancellationToken).ConfigureAwait(false);
        tab.IsReleasedForFlash = false;
        tab.PreFlashPins = null;
        return AgentResult<ConnectionOperationResult>.Ok(
            new ConnectionOperationResult(tab.TabId, tab.Session.State, false, false, tab.PortName, false));
    }

    private async Task<AgentResult<ConnectionOperationResult>> ReconnectAsync(
        HeadlessTab? tab,
        McpConnectionRequest request,
        CancellationToken cancellationToken)
    {
        if (tab is null)
        {
            return AgentResult<ConnectionOperationResult>.Fail(
                McpErrorCodes.TabNotFound,
                "The requested tab does not exist.");
        }

        // USB re-enumeration can briefly drop the port; poll with a monotonic clock (Spec 12 §7.5).
        var waitMs = Math.Clamp(request.WaitForPortMs, 0, 30_000);
        var startedTicks = Stopwatch.GetTimestamp();
        AgentResult<ConnectionOperationResult> last = default;

        while (true)
        {
            var target = ResolveReconnectCandidate(tab, request);
            if (target is null)
            {
                last = AgentResult<ConnectionOperationResult>.Fail(
                    McpErrorCodes.PortNotFound,
                    "The requested port is not currently attached.");
            }
            else
            {
                last = await OpenDescriptorAsync(tab, target, request, cancellationToken)
                    .ConfigureAwait(false);

                if (last.Success)
                {
                    if (request.RestorePins && tab.PreFlashPins is { } pins)
                    {
                        tab.Session.SetDtr(pins.Dtr);
                        tab.Session.SetRts(pins.Rts);
                    }

                    tab.PreFlashPins = null;
                    return last;
                }

                if (last.ErrorCode is not (McpErrorCodes.PortNotFound or McpErrorCodes.PortBusy))
                {
                    return last;
                }
            }

            if (Stopwatch.GetElapsedTime(startedTicks).TotalMilliseconds >= waitMs)
            {
                return last;
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<AgentResult<ConnectionOperationResult>> ReleaseForFlashAsync(
        HeadlessTab? tab,
        McpConnectionRequest request,
        CancellationToken cancellationToken)
    {
        if (tab is null)
        {
            return AgentResult<ConnectionOperationResult>.Fail(
                McpErrorCodes.TabNotFound,
                "The requested tab does not exist.");
        }

        tab.PreFlashPins = tab.Session.CurrentPins;
        await tab.Session.DisconnectAsync(cancellationToken).ConfigureAwait(false);
        tab.IsReleasedForFlash = true;
        return AgentResult<ConnectionOperationResult>.Ok(
            new ConnectionOperationResult(tab.TabId, tab.Session.State, false, true, tab.PortName, false));
    }

    private static string MapTransportError(SerialTransportException exception) => exception.Kind switch
    {
        SerialErrorKind.PortBusy or SerialErrorKind.AccessDenied => McpErrorCodes.PortBusy,
        SerialErrorKind.PortNotFound or SerialErrorKind.DeviceRemoved => McpErrorCodes.PortNotFound,
        _ => McpErrorCodes.TransportError,
    };

    McpTabAuthorizationSnapshot? IMcpAuthorizationContext.TryGetTab(Guid tabId) => TabSnapshot(tabId);

    IReadOnlyList<McpTabAuthorizationSnapshot> IMcpAuthorizationContext.GetOpenTabs()
    {
        lock (_tabsLock)
        {
            return [.. _tabs.Values.Select(static tab => ToSnapshot(tab))];
        }
    }

    private McpTabAuthorizationSnapshot? TabSnapshot(Guid tabId)
    {
        var tab = FindTab(tabId);
        return tab is null ? null : ToSnapshot(tab);
    }

    private static McpTabAuthorizationSnapshot ToSnapshot(HeadlessTab tab) => new(
        tab.TabId,
        McpTabKind.SerialSession,
        tab.Title,
        IsMcpEnabled: true,
        tab.Identity?.Fingerprint);
}
