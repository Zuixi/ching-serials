using ChingSerials.Core.Discovery;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;
using ChingSerials.Mcp.Protocol;
using ChingSerials.Mcp.Relay;

namespace ChingSerials.Mcp.Tests.Support;

/// <summary>Discovery stub backed by a mutable descriptor list.</summary>
internal sealed class FakePortDiscovery : IPortDiscoveryService
{
    private readonly Lock _lock = new();

    public FakePortDiscovery(params PortDescriptor[] ports) => Ports = [.. ports];

    public List<PortDescriptor> Ports { get; }

    public event EventHandler<PortsChangedEventArgs>? PortsChanged
    {
        add { }
        remove { }
    }

    public IReadOnlyList<PortDescriptor> GetPorts()
    {
        lock (_lock)
        {
            return [.. Ports];
        }
    }

    public void Add(PortDescriptor descriptor)
    {
        lock (_lock)
        {
            Ports.Add(descriptor);
        }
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

/// <summary>Transport factory returning <see cref="LoopbackSerialTransport"/> instances.</summary>
internal sealed class LoopbackTransportFactory : ISerialTransportFactory
{
    public List<LoopbackSerialTransport> Created { get; } = [];

    public ISerialTransport Create()
    {
        var transport = new LoopbackSerialTransport();
        Created.Add(transport);
        return transport;
    }
}

internal sealed class FakeSettingsStore : IMcpSettingsStore
{
    public FakeSettingsStore(McpSettings settings) => Current = settings;

    public McpSettings Current { get; private set; }

    public bool LastTokenDecryptFailed => false;

    public event EventHandler<McpSettings>? Changed;

    public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task<McpSettings> UpdateAsync(Func<McpSettings, McpSettings> update, CancellationToken ct = default)
    {
        Current = update(Current) with { Revision = Current.Revision + 1 };
        Changed?.Invoke(this, Current);
        return Task.FromResult(Current);
    }

    public string? GetBearerToken() => null;

    public Task<string> RegenerateBearerTokenAsync(CancellationToken ct = default) =>
        Task.FromResult("test-token");
}

internal sealed class TestStoragePaths : IStoragePaths, IDisposable
{
    public TestStoragePaths(string? root = null)
    {
        Root = root ?? Path.Combine(Path.GetTempPath(), "ching-mcp-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public bool IsPortableMode { get; init; }

    public string DataDirectory => Root;

    public string SettingsFilePath => Path.Combine(Root, "settings.json");

    public string DeviceProfilesFilePath => Path.Combine(Root, "device-profiles.json");

    public string QuickCommandsFilePath => Path.Combine(Root, "quick-commands.json");

    public string AutoReplyRulesFilePath => Path.Combine(Root, "auto-reply-rules.json");

    public string SendHistoryFilePath => Path.Combine(Root, "send-history.json");

    public string SequencesFilePath => Path.Combine(Root, "sequences.json");

    public string ForwardRulesFilePath => Path.Combine(Root, "forward-rules.json");

    public string McpSettingsFilePath => Path.Combine(Root, "mcp.json");

    public string CapturesDirectory => Path.Combine(Root, "captures");

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort on Windows when handles linger.
        }
    }
}

internal sealed class FakePipeConnector : IPipeClientConnector
{
    public Func<string, TimeSpan, CancellationToken, Task<IMcpUpstreamConnection>>? OnConnect { get; set; }

    public int ConnectCount { get; private set; }

    public Task<IMcpUpstreamConnection> ConnectAsync(
        string pipeName,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ConnectCount++;
        return OnConnect?.Invoke(pipeName, timeout, cancellationToken)
            ?? throw new PipeConnectException(PipeConnectFailure.NotFound, "no listener");
    }
}

internal sealed class FakeSessionProcessProbe : ISessionProcessProbe
{
    public bool GuiRunning { get; set; }

    public int CurrentSessionId => 1;

    public bool IsGuiProcessRunningInCurrentSession() => GuiRunning;
}

internal sealed class FakeExecutableValidator : IGuiExecutableValidator
{
    public GuiExecutableValidation Result { get; set; } =
        GuiExecutableValidation.Valid(Path.Combine(Path.GetTempPath(), "ChingSerials.App.exe"));

    public GuiExecutableValidation Validate() => Result;
}

internal sealed class FakeGuiLauncher : IDetachedGuiLauncher
{
    public List<string> Calls { get; } = [];

    public GuiLaunchOutcome Outcome { get; set; } = GuiLaunchOutcome.Success(4242, usedExplorerFallback: false);

    public GuiLaunchOutcome Launch(string executablePath, string? arguments, bool minimized)
    {
        Calls.Add(executablePath);
        return Outcome;
    }
}

internal sealed class FakeJobObjectProbe : IJobObjectProbe
{
    public JobBreakawayState State { get; set; } = new(IsInJob: false, BreakawayAllowed: true);

    public JobBreakawayState Query() => State;
}

internal sealed class FakeUserSessionProbe : IUserSessionProbe
{
    public bool IsSessionZero { get; set; }

    public int CurrentSessionId => 1;
}

/// <summary>Connector that only counts attempts (used to prove local relay answers never dial upstream).</summary>
internal sealed class CountingUpstreamConnector : IMcpUpstreamConnector
{
    public int ConnectCount { get; private set; }

    public Task<IMcpUpstreamConnection> ConnectAsync(CancellationToken cancellationToken)
    {
        ConnectCount++;
        return Task.FromException<IMcpUpstreamConnection>(
            new McpRelayUpstreamException(McpErrorCodes.GuiUnavailable, "upstream should not be used"));
    }
}

internal static class TestPorts
{
    public static PortDescriptor Create(string portName, string? fingerprint = null) => new(
        portName,
        "USB Serial",
        $"{portName} (USB Serial)",
        Description: null,
        Manufacturer: "Test",
        DriverName: null,
        DeviceInstanceId: null,
        IsUsb: true,
        new DeviceIdentity(
            fingerprint ?? $"fp:{portName}",
            DeviceIdentityConfidence.SerialNumber,
            "0403",
            "6001",
            portName,
            UsbInterface: null,
            LocationPath: null));
}
