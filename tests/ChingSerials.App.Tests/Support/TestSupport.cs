using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Forwarding;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Waveform;
using CommunityToolkit.Mvvm.Messaging;

namespace ChingSerials.App.Tests.Support;

/// <summary>
/// Real Core objects over a temporary data root plus the minimal App-layer fakes the workspaces need.
/// Tests never touch the user profile or a physical COM port (the demo loopback transport is used).
/// </summary>
public sealed class TestEnvironment : IAsyncDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ching-serials-app-mcp-");

    public TestEnvironment()
    {
        // Portable mode gives every test its own session-scoped Named Pipe suffix, so tests that
        // enable MCP never contend for <c>ChingSerials.Mcp.v1.s&lt;session&gt;</c>.
        File.WriteAllText(Path.Combine(_directory.FullName, "portable.txt"), string.Empty);
        Paths = new StoragePaths(_directory.FullName, _directory.FullName);
        JsonStore = new AtomicJsonStore();
        SettingsStore = new AppSettingsStore(Paths, JsonStore);
        ProfileStore = new DeviceProfileStore(Paths, JsonStore);
        McpSettings = new MutableMcpSettingsStore();
        Coordinator = new McpOperationCoordinator();
        Leases = new PortLeaseRegistry();
        Checksums = new ChecksumRegistry();
        Discovery = new DemoPortDiscovery();
        TransportFactory = new SwitchableSerialTransportFactory();
        Localization = new FakeLocalization();
        Messenger = new WeakReferenceMessenger();
    }

    public StoragePaths Paths { get; }

    public AtomicJsonStore JsonStore { get; }

    public AppSettingsStore SettingsStore { get; }

    public DeviceProfileStore ProfileStore { get; }

    public MutableMcpSettingsStore McpSettings { get; }

    public McpOperationCoordinator Coordinator { get; }

    public PortLeaseRegistry Leases { get; }

    public ChecksumRegistry Checksums { get; }

    public DemoPortDiscovery Discovery { get; }

    public SwitchableSerialTransportFactory TransportFactory { get; }

    public FakeLocalization Localization { get; }

    public IMessenger Messenger { get; }

    public SessionWorkspace CreateSerialWorkspace(
        IInteractiveSequenceRunner? userRunner = null,
        IPortLeaseRegistry? leases = null,
        IDeviceProfileStore? profileStore = null) =>
        new(
            new PortSession(TransportFactory, Discovery, Checksums),
            new FileRecorderTap(),
            new PeriodicSender(Checksums),
            new QuickCommandSequenceRunner(),
            new AutoReplyTap(),
            userRunner ?? new FakeInteractiveSequenceRunner(),
            new FakeForwarderEngine(),
            new WaveformTap(),
            TransportFactory,
            leases ?? Leases,
            profileStore ?? ProfileStore,
            SettingsStore,
            Localization,
            Messenger,
            Coordinator,
            Discovery,
            McpSettings);

    public BusMonitorWorkspace CreateBusMonitorWorkspace() =>
        new(
            new BusMonitorSession(TransportFactory, Discovery, Checksums),
            new FileRecorderTap(),
            new WaveformTap(),
            TransportFactory,
            Leases,
            SettingsStore,
            Localization,
            Messenger,
            Coordinator);

    public PortDescriptor DemoPort { get; } =
        SwitchableSerialTransportFactory.CreateDemoPortDescriptor();

    public async ValueTask DisposeAsync()
    {
        Coordinator.Dispose();
        try
        {
            _directory.Delete(recursive: true);
        }
        catch (IOException)
        {
            // Temp cleanup is best effort.
        }

        await Task.CompletedTask;
    }
}

/// <summary>Mutable in-memory <see cref="IMcpSettingsStore"/> (never writes <c>mcp.json</c>).</summary>
public sealed class MutableMcpSettingsStore : IMcpSettingsStore
{
    private McpSettings _settings;
    private string? _bearerToken = "test-bearer-token";
    private int _tokenVersion = 1;

    public MutableMcpSettingsStore(McpSettings? settings = null) =>
        _settings = settings ?? McpSettings.Default;

    public McpSettings Current => Volatile.Read(ref _settings);

    public bool LastTokenDecryptFailed { get; set; }

    public Func<Task>? OnBeforeUpdateAsync { get; set; }

    public StorageException? NextUpdateFailure { get; set; }

    public event EventHandler<McpSettings>? Changed;

    public void Set(McpSettings settings) => Volatile.Write(ref _settings, settings);

    public void SetBearerToken(string? token) => Volatile.Write(ref _bearerToken, token);

    public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;

    public async Task<McpSettings> UpdateAsync(
        Func<McpSettings, McpSettings> update,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (OnBeforeUpdateAsync is { } hook)
        {
            await hook().ConfigureAwait(false);
        }

        if (NextUpdateFailure is { } failure)
        {
            NextUpdateFailure = null;
            throw failure;
        }

        var current = Current;
        var next = update(current) with { Revision = current.Revision + 1 };
        Volatile.Write(ref _settings, next);
        Changed?.Invoke(this, next);
        return next;
    }

    public string? GetBearerToken() => Volatile.Read(ref _bearerToken);

    public Task<string> RegenerateBearerTokenAsync(CancellationToken ct = default)
    {
        var version = Interlocked.Increment(ref _tokenVersion);
        var rotated = $"rotated-bearer-token-{version:D4}-0123456789";
        Volatile.Write(ref _bearerToken, rotated);
        var current = Current;
        var next = current with { Revision = current.Revision + 1 };
        Volatile.Write(ref _settings, next);
        Changed?.Invoke(this, next);
        return Task.FromResult(rotated);
    }
}

/// <summary>Discovery fake with a mutable port list (enables renumbered-device simulations).</summary>
public sealed class DemoPortDiscovery : IPortDiscoveryService
{
    private readonly Lock _lock = new();
    private IReadOnlyList<PortDescriptor> _ports = (PortDescriptor[])[SwitchableSerialTransportFactory.CreateDemoPortDescriptor()];

    public event EventHandler<PortsChangedEventArgs>? PortsChanged;

    public IReadOnlyList<PortDescriptor> GetPorts()
    {
        lock (_lock)
        {
            return _ports.ToList();
        }
    }

    public void SetPorts(params PortDescriptor[] ports)
    {
        lock (_lock)
        {
            _ports = ports.ToList();
        }

        PortsChanged?.Invoke(this, new PortsChangedEventArgs
        {
            CurrentPorts = ports,
            Added = ports,
            Removed = [],
        });
    }

    public void StartWatching()
    {
    }

    public void StopWatching()
    {
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// Lease-registry decorator that records acquisitions and release calls. Demo ports are deliberately
/// non-exclusive in <see cref="PortLeaseRegistry"/>, so retention is asserted through call history.
/// </summary>
public sealed class RecordingLeaseRegistry : IPortLeaseRegistry
{
    private readonly PortLeaseRegistry _inner = new();
    private readonly Lock _lock = new();
    private readonly List<string> _acquired = [];
    private readonly List<string> _released = [];

    public IReadOnlyList<string> Acquired
    {
        get
        {
            lock (_lock)
            {
                return _acquired.ToList();
            }
        }
    }

    public IReadOnlyList<string> Released
    {
        get
        {
            lock (_lock)
            {
                return _released.ToList();
            }
        }
    }

    public int ReleaseCalls { get; private set; }

    public int ReleaseAllCalls { get; private set; }

    public event EventHandler? Changed
    {
        add => _inner.Changed += value;
        remove => _inner.Changed -= value;
    }

    public bool TryAcquire(
        string portName,
        Guid tabId,
        string tabTitle,
        SessionState initialState,
        out PortLeaseEntry existingOwner)
    {
        lock (_lock)
        {
            _acquired.Add(portName);
        }

        return _inner.TryAcquire(portName, tabId, tabTitle, initialState, out existingOwner);
    }

    public void UpdateState(string portName, Guid tabId, string tabTitle, SessionState state) =>
        _inner.UpdateState(portName, tabId, tabTitle, state);

    public void Release(string portName, Guid tabId)
    {
        lock (_lock)
        {
            ReleaseCalls++;
            _released.Add(portName);
        }

        _inner.Release(portName, tabId);
    }

    public void ReleaseAllForTab(Guid tabId)
    {
        ReleaseAllCalls++;
        _inner.ReleaseAllForTab(tabId);
    }

    public PortLeaseEntry? TryGetOwner(string portName) => _inner.TryGetOwner(portName);

    public IReadOnlyList<PortLeaseEntry> GetAll() => _inner.GetAll();
}

public sealed class FakeLocalization : ILocalizationService
{
    public string CurrentLanguage => "en-US";

    public event EventHandler<string>? LanguageChanged;

    public string GetString(string key) => key;

    public bool TryGetString(string key, out string value)
    {
        value = key;
        return true;
    }

    public string Format(string key, params object[] args) => key;

    public void SetLanguage(string languageTag) => LanguageChanged?.Invoke(this, languageTag);
}

/// <summary>
/// Test double whose <see cref="Status"/> can be driven directly so arbitration can be exercised
/// without waiting for a real sequence to reach an expect timeout.
/// </summary>
public sealed class FakeInteractiveSequenceRunner : IInteractiveSequenceRunner
{
    private InteractiveSequenceStatus _status = InteractiveSequenceStatus.Initial;

    public string Id => "fake-interactive-sequence";

    public bool IsEnabled { get; set; } = true;

    public InteractiveSequenceStatus Status => _status;

    public event EventHandler<InteractiveSequenceStatus>? StatusChanged;

    public SequenceRunMode Mode
    {
        get => _status.Mode;
        set
        {
            _status = _status with { Mode = value };
            StatusChanged?.Invoke(this, _status);
        }
    }

    public void OnFrame(in DataFrame frame)
    {
    }

    public Task StartAsync(IPortSession session, SequenceDefinition sequence) => Task.CompletedTask;

    public Task StepNextAsync(
        IPortSession session,
        SequenceDefinition sequence,
        CancellationToken ct = default) => Task.CompletedTask;

    public Task<SequenceRunHandle> StartTrackedAsync(
        IPortSession session,
        SequenceDefinition sequence,
        FrameOrigin origin,
        CancellationToken ct = default) =>
        Task.FromResult(new SequenceRunHandle(0, Task.FromResult(
            new SequenceRunCompletion(_status, WasStoppedExternally: false, WasDisconnected: false))));

    public Task<SequenceStepResult> ExecuteStepAsync(
        IPortSession session,
        SequenceStep sequenceStep,
        FrameOrigin origin,
        CancellationToken ct = default) =>
        throw new NotSupportedException("The fake runner is only used for arbitration.");

    public Task StopAsync() => Task.CompletedTask;

    public void ResetResults()
    {
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Minimal agent service used to exercise the HTTP guard without wiring real tools.</summary>
public sealed class FakeSerialAgentService : ISerialAgentService
{
    public Task<AgentResult<McpDiscoverResult>> DiscoverAsync(
        McpRequestContext context,
        CancellationToken ct = default) => Disabled<McpDiscoverResult>();

    public Task<AgentResult<ConnectionOperationResult>> ExecuteConnectionAsync(
        McpRequestContext context,
        McpConnectionRequest request,
        CancellationToken ct = default) => Disabled<ConnectionOperationResult>();

    public Task<AgentResult<McpReadResult>> ReadFramesAsync(
        McpRequestContext context,
        McpReadRequest request,
        CancellationToken ct = default) => Disabled<McpReadResult>();

    public Task<AgentResult<McpSendResult>> SendAsync(
        McpRequestContext context,
        McpSendRequest request,
        CancellationToken ct = default) => Disabled<McpSendResult>();

    public Task<AgentResult<McpRunSequenceResult>> RunSequenceAsync(
        McpRequestContext context,
        McpRunSequenceRequest request,
        IProgress<McpSequenceProgress>? progress = null,
        CancellationToken ct = default) => Disabled<McpRunSequenceResult>();

    public Task<AgentResult<McpWaveformSummaryResult>> GetWaveformSummaryAsync(
        McpRequestContext context,
        McpWaveformSummaryRequest request,
        CancellationToken ct = default) => Disabled<McpWaveformSummaryResult>();

    public Task<AgentResult<PinControlResult>> ControlPinsAsync(
        McpRequestContext context,
        McpLineControlRequest request,
        CancellationToken ct = default) => Disabled<PinControlResult>();

    public Task<AgentResult<McpLogResult>> ExecuteLogAsync(
        McpRequestContext context,
        McpLogRequest request,
        CancellationToken ct = default) => Disabled<McpLogResult>();

    public Task<AgentResult<IReadOnlyList<McpPortInfo>>> ReadPortsResourceAsync(
        McpRequestContext context,
        CancellationToken ct = default) => Disabled<IReadOnlyList<McpPortInfo>>();

    public Task<AgentResult<McpDiscoverResult>> ReadSessionsResourceAsync(
        McpRequestContext context,
        CancellationToken ct = default) => Disabled<McpDiscoverResult>();

    public Task<AgentResult<McpReadResult>> ReadRecentResourceAsync(
        McpRequestContext context,
        Guid tabId,
        CancellationToken ct = default) => Disabled<McpReadResult>();

    public Task<AgentResult<McpPromptPayload>> GetPromptAsync(
        McpRequestContext context,
        string promptName,
        Guid tabId,
        string? hint,
        CancellationToken ct = default) => Disabled<McpPromptPayload>();

    private static Task<AgentResult<T>> Disabled<T>() =>
        Task.FromResult(AgentResult<T>.Fail(McpErrorCodes.McpDisabled, "MCP is disabled."));
}

/// <summary>Zero-thread stub for <see cref="IPortForwarderEngine"/> in App-layer MCP tests.</summary>
public sealed class FakeForwarderEngine : IPortForwarderEngine
{
    public string Id => "network-forward";

    public bool IsEnabled { get; set; }

    public bool IsRunning => false;

    public bool IsAttached { get; private set; }

    public bool IsReadOnly { get; private set; }

    public bool IsInboundWriteBlocked { get; set; }

    public IReadOnlyList<ForwardRuleSnapshot> Snapshots => [];

    public event EventHandler<ForwardEngineStatus>? StatusChanged
    {
        add { }
        remove { }
    }

    public ForwardValidationResult Validate(ForwardRule rule) => ForwardRuleValidator.Validate(rule);

    public void Attach(IPortSession session) => IsAttached = true;

    public void AttachReadOnly(IPortSession session)
    {
        IsAttached = true;
        IsReadOnly = true;
    }

    public void Detach() => IsAttached = false;

    public void OnFrame(in DataFrame frame)
    {
    }

    public Task StartRuleAsync(ForwardRule rule, CancellationToken ct = default) => Task.CompletedTask;

    public Task StartAllAsync(IReadOnlyList<ForwardRule> rules, CancellationToken ct = default) => Task.CompletedTask;

    public Task StopRuleAsync(string ruleId, CancellationToken ct = default) => Task.CompletedTask;

    public Task StopAllAsync(CancellationToken ct = default) => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
