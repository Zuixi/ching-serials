using System.Globalization;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using ChingSerials.Mcp.Protocol;

namespace ChingSerials.Mcp.Headless;

/// <summary>Resource, prompt, and per-tab bookkeeping for the headless agent (Spec 12 §6).</summary>
internal sealed partial class HeadlessSerialAgentService
{
    public Task<AgentResult<IReadOnlyList<McpPortInfo>>> ReadPortsResourceAsync(
        McpRequestContext context,
        CancellationToken cancellationToken = default)
    {
        using var decision = Evaluate(context, "resources/read:serial://ports", McpCapability.Read);
        if (!decision.Allowed)
        {
            return Task.FromResult(Deny<IReadOnlyList<McpPortInfo>>(decision));
        }

        HeadlessTab[] tabs;
        lock (_tabsLock)
        {
            tabs = _tabs.Values.ToArray();
        }

        var leaseByPort = tabs
            .Where(static tab => !string.IsNullOrWhiteSpace(tab.PortName) && !tab.IsReleasedForFlash)
            .GroupBy(static tab => tab.PortName!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First().TabId, StringComparer.OrdinalIgnoreCase);

        var ports = GetVisiblePorts()
            .Select(descriptor => ToPortInfo(
                descriptor,
                leaseByPort.TryGetValue(descriptor.PortName, out var leasedBy) ? leasedBy : null))
            .ToArray();

        return Task.FromResult(AgentResult<IReadOnlyList<McpPortInfo>>.Ok(ports));
    }

    public Task<AgentResult<McpDiscoverResult>> ReadSessionsResourceAsync(
        McpRequestContext context,
        CancellationToken cancellationToken = default)
    {
        using var decision = Evaluate(context, "resources/read:serial://sessions", McpCapability.Read);
        return Task.FromResult(
            decision.Allowed
                ? AgentResult<McpDiscoverResult>.Ok(BuildDiscoverResult())
                : Deny<McpDiscoverResult>(decision));
    }

    public async Task<AgentResult<McpReadResult>> ReadRecentResourceAsync(
        McpRequestContext context,
        Guid tabId,
        CancellationToken cancellationToken = default)
    {
        using var decision = Evaluate(context, "resources/read:session_recent", McpCapability.Read, tabId);
        if (!decision.Allowed)
        {
            return Deny<McpReadResult>(decision);
        }

        var tab = FindTab(tabId);
        if (tab is null)
        {
            return AgentResult<McpReadResult>.Fail(
                McpErrorCodes.TabNotFound,
                "The requested tab does not exist.");
        }

        using var linked = _coordinator.CreateLinkedOperationCts(
            context.ConnectionId,
            tabId,
            context.IsHttp,
            cancellationToken);

        var request = new McpReadRequest
        {
            TabId = tabId,
            Format = ReceiveViewMode.Text,
            MaxFrames = 50,
            MaxBytes = _settings.DefaultMaxReadBytes,
        };

        return await _readEngine
            .ReadAsync(McpReadableSession.ForPortSession(tab.Session, tab.TabId), request, linked.Token)
            .ConfigureAwait(false);
    }

    public Task<AgentResult<McpPromptPayload>> GetPromptAsync(
        McpRequestContext context,
        string promptName,
        Guid tabId,
        string? hint,
        CancellationToken cancellationToken = default)
    {
        using var decision = Evaluate(context, $"prompts/get:{promptName}", McpCapability.Read, tabId);
        if (!decision.Allowed)
        {
            return Task.FromResult(Deny<McpPromptPayload>(decision));
        }

        var tab = FindTab(tabId);
        if (tab is null)
        {
            return Task.FromResult(
                AgentResult<McpPromptPayload>.Fail(
                    McpErrorCodes.TabNotFound,
                    "The requested tab does not exist."));
        }

        var payload = promptName switch
        {
            McpCatalog.DiagnoseBootLogPrompt => BuildBootLogPrompt(tabId, hint),
            McpCatalog.AnalyzeHexProtocolPrompt => BuildHexProtocolPrompt(tabId, hint),
            _ => null,
        };

        return Task.FromResult(
            payload is null
                ? AgentResult<McpPromptPayload>.Fail(
                    McpErrorCodes.InvalidArgument,
                    $"Unknown prompt '{promptName}'.")
                : AgentResult<McpPromptPayload>.Ok(payload));
    }

    private static McpPromptPayload BuildBootLogPrompt(Guid tabId, string? hint) => new(
        McpCatalog.DiagnoseBootLogPrompt,
        "Diagnose a device boot log.",
        [
            new McpPromptMessage(
                "user",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Call serial_read for tab {tabId:D} as text with since_seq omitted, then identify reset loops, faults and boot-stage failures. MCU hint: {hint ?? "none"}.")),
        ]);

    private static McpPromptPayload BuildHexProtocolPrompt(Guid tabId, string? hint) => new(
        McpCatalog.AnalyzeHexProtocolPrompt,
        "Analyze a hex-encoded protocol exchange.",
        [
            new McpPromptMessage(
                "user",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Call serial_read for tab {tabId} in hex, including TX frames, then hypothesize framing, fields and checksum candidates. Protocol hint: {hint ?? "none"}.")),
        ]);

    private sealed class HeadlessTab
    {
        public HeadlessTab(
            Guid tabId,
            string portName,
            PortDescriptor descriptor,
            PortSession session,
            InteractiveSequenceRunner runner)
        {
            TabId = tabId;
            PortName = portName;
            Title = portName;
            Identity = descriptor.Identity;
            Session = session;
            Runner = runner;
        }

        public Guid TabId { get; }

        public string Title { get; private set; }

        public string? PortName { get; private set; }

        public DeviceIdentity? Identity { get; private set; }

        public PortSession Session { get; }

        public InteractiveSequenceRunner Runner { get; }

        public bool IsReleasedForFlash { get; set; }

        public PinSignals? PreFlashPins { get; set; }

        public bool CaptureStarting { get; set; }

        public FileRecorderTap? Capture { get; set; }

        public string? CapturePath { get; set; }

        public DateTimeOffset? CaptureStartedUtc { get; set; }

        public long CaptureMaxBytes { get; set; }

        public int CaptureMaxDurationSeconds { get; set; }

        public CancellationTokenSource? CaptureMonitorCts { get; set; }

        public Task? CaptureMonitorTask { get; set; }

        public Lock CaptureGate { get; } = new();

        public Queue<long> RecentNoteTicks { get; } = new();

        public void UpdateDescriptor(PortDescriptor descriptor)
        {
            PortName = descriptor.PortName;
            Title = descriptor.PortName;
            Identity = descriptor.Identity;
        }

        public async ValueTask DisposeAsync()
        {
            CancellationTokenSource? monitorCts;
            Task? monitorTask;
            FileRecorderTap? capture;
            lock (CaptureGate)
            {
                monitorCts = CaptureMonitorCts;
                monitorTask = CaptureMonitorTask;
                capture = Capture;
                CaptureMonitorCts = null;
                CaptureMonitorTask = null;
                Capture = null;
            }

            if (monitorCts is not null)
            {
                try
                {
                    await monitorCts.CancelAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    // Already disposed.
                }

                monitorCts.Dispose();
            }

            if (monitorTask is not null)
            {
                try
                {
                    await monitorTask.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
                {
                    // Best effort.
                }
            }

            if (capture is not null)
            {
                Session.DetachTap(capture.Id);
                try
                {
                    await capture.StopAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException)
                {
                    // Best effort during shutdown.
                }

                await capture.DisposeAsync().ConfigureAwait(false);
            }

            Session.DetachTap(Runner.Id);
            await Session.DisposeAsync().ConfigureAwait(false);
            await Runner.DisposeAsync().ConfigureAwait(false);
        }
    }
}
