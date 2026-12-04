using System.Diagnostics;
using System.IO.Pipelines;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using ChingSerials.Core;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using ChingSerials.Mcp.Protocol;
using Xunit.Sdk;

namespace ChingSerials.IntegrationTests.Mcp;

/// <summary>Temporary data directory implementing <see cref="IStoragePaths"/> for MCP file tests.</summary>
internal sealed class TempStoragePaths : IStoragePaths, IDisposable
{
    public TempStoragePaths(string? root = null)
    {
        Root = root ?? Path.Combine(Path.GetTempPath(), "ching-mcp-integration", Guid.NewGuid().ToString("N"));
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
            // Best effort on Windows when file handles linger.
        }
    }
}

/// <summary>
/// Minimal <see cref="ISerialAgentService"/> used to exercise the real pipe host and relay without
/// the GUI. Only <c>serial_discover</c> is meaningful; the other tools return a deterministic error.
/// </summary>
internal sealed class FakePipeAgentService : ISerialAgentService
{
    public static McpDiscoverResult DefaultDiscover { get; } = new([], [], [], "primary");

    public Func<CancellationToken, Task<AgentResult<McpDiscoverResult>>>? DiscoverHandler { get; set; }

    public McpRequestContext? LastContext { get; private set; }

    public Task<AgentResult<McpDiscoverResult>> DiscoverAsync(
        McpRequestContext context,
        CancellationToken ct = default)
    {
        LastContext = context;
        return DiscoverHandler is null
            ? Task.FromResult(AgentResult<McpDiscoverResult>.Ok(DefaultDiscover))
            : DiscoverHandler(ct);
    }

    public Task<AgentResult<ConnectionOperationResult>> ExecuteConnectionAsync(
        McpRequestContext context,
        McpConnectionRequest request,
        CancellationToken ct = default) =>
        Task.FromResult(AgentResult<ConnectionOperationResult>.Fail(McpErrorCodes.InvalidArgument, "not used"));

    public Task<AgentResult<McpReadResult>> ReadFramesAsync(
        McpRequestContext context,
        McpReadRequest request,
        CancellationToken ct = default) =>
        Task.FromResult(AgentResult<McpReadResult>.Fail(McpErrorCodes.InvalidArgument, "not used"));

    public Task<AgentResult<McpSendResult>> SendAsync(
        McpRequestContext context,
        McpSendRequest request,
        CancellationToken ct = default) =>
        Task.FromResult(AgentResult<McpSendResult>.Fail(McpErrorCodes.InvalidArgument, "not used"));

    public Task<AgentResult<McpRunSequenceResult>> RunSequenceAsync(
        McpRequestContext context,
        McpRunSequenceRequest request,
        IProgress<McpSequenceProgress>? progress = null,
        CancellationToken ct = default) =>
        Task.FromResult(AgentResult<McpRunSequenceResult>.Fail(McpErrorCodes.InvalidArgument, "not used"));

    public Task<AgentResult<McpWaveformSummaryResult>> GetWaveformSummaryAsync(
        McpRequestContext context,
        McpWaveformSummaryRequest request,
        CancellationToken ct = default) =>
        Task.FromResult(AgentResult<McpWaveformSummaryResult>.Fail(McpErrorCodes.InvalidArgument, "not used"));

    public Task<AgentResult<PinControlResult>> ControlPinsAsync(
        McpRequestContext context,
        McpLineControlRequest request,
        CancellationToken ct = default) =>
        Task.FromResult(AgentResult<PinControlResult>.Fail(McpErrorCodes.InvalidArgument, "not used"));

    public Task<AgentResult<McpLogResult>> ExecuteLogAsync(
        McpRequestContext context,
        McpLogRequest request,
        CancellationToken ct = default) =>
        Task.FromResult(AgentResult<McpLogResult>.Fail(McpErrorCodes.InvalidArgument, "not used"));

    public Task<AgentResult<IReadOnlyList<McpPortInfo>>> ReadPortsResourceAsync(
        McpRequestContext context,
        CancellationToken ct = default) =>
        Task.FromResult(AgentResult<IReadOnlyList<McpPortInfo>>.Ok([]));

    public Task<AgentResult<McpDiscoverResult>> ReadSessionsResourceAsync(
        McpRequestContext context,
        CancellationToken ct = default) =>
        Task.FromResult(AgentResult<McpDiscoverResult>.Ok(DefaultDiscover));

    public Task<AgentResult<McpReadResult>> ReadRecentResourceAsync(
        McpRequestContext context,
        Guid tabId,
        CancellationToken ct = default) =>
        Task.FromResult(AgentResult<McpReadResult>.Fail(McpErrorCodes.InvalidArgument, "not used"));

    public Task<AgentResult<McpPromptPayload>> GetPromptAsync(
        McpRequestContext context,
        string promptName,
        Guid tabId,
        string? hint,
        CancellationToken ct = default) =>
        Task.FromResult(AgentResult<McpPromptPayload>.Fail(McpErrorCodes.InvalidArgument, "not used"));
}

/// <summary>Connects the relay under test to a real session-scoped Named Pipe.</summary>
internal sealed class NamedPipeUpstreamConnector : IMcpUpstreamConnector
{
    private readonly int _timeoutMs;

    public NamedPipeUpstreamConnector(string pipeName, int timeoutMs = 5000)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        PipeName = pipeName;
        _timeoutMs = timeoutMs;
    }

    public string PipeName { get; }

    public int ConnectCount { get; private set; }

    public async Task<IMcpUpstreamConnection> ConnectAsync(CancellationToken cancellationToken)
    {
        ConnectCount++;

        var pipe = new NamedPipeClientStream(
            ".",
            PipeName,
            PipeDirection.InOut,
            System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);

        try
        {
            await pipe.ConnectAsync(_timeoutMs, cancellationToken);
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }

        return new NamedPipeUpstreamConnection(pipe);
    }
}

internal sealed class NamedPipeUpstreamConnection(NamedPipeClientStream pipe) : IMcpUpstreamConnection
{
    public Stream Input => pipe;

    public Stream Output => pipe;

    public ValueTask DisposeAsync() => pipe.DisposeAsync();
}

/// <summary>Client-side in-memory stdio pair wired to an <see cref="McpRelayRouter"/>.</summary>
internal sealed class InMemoryRelayClient : IAsyncDisposable
{
    private readonly RelayPipeStreams _streams;
    private readonly JsonLineChannel _client;
    private readonly CancellationTokenSource _cts = new();

    private InMemoryRelayClient(McpRelayRouter router, RelayPipeStreams streams)
    {
        Router = router;
        _streams = streams;
        _client = new JsonLineChannel(streams.ClientInput, streams.ClientOutput);
        RunTask = router.RunAsync(_cts.Token);
    }

    public McpRelayRouter Router { get; }

    public Task RunTask { get; }

    public JsonLineChannel Client => _client;

    public static InMemoryRelayClient Create(McpCatalogSnapshot catalog, IMcpUpstreamConnector connector)
    {
        var streams = new RelayPipeStreams();
        var router = new McpRelayRouter(
            catalog,
            connector,
            streams.RouterInput,
            streams.RouterOutput,
            new McpRelayRouterOptions { HandshakeTimeout = TimeSpan.FromSeconds(3) });
        return new InMemoryRelayClient(router, streams);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        try
        {
            await RunTask.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            // Relay teardown.
        }

        _client.Dispose();
        await Router.DisposeAsync();
        await _streams.CompleteAsync();
        _cts.Dispose();
    }

    private sealed class RelayPipeStreams
    {
        private readonly Pipe _clientToRouter = new();
        private readonly Pipe _routerToClient = new();

        public Stream RouterInput => _clientToRouter.Reader.AsStream(leaveOpen: true);

        public Stream RouterOutput => _routerToClient.Writer.AsStream(leaveOpen: true);

        public Stream ClientInput => _routerToClient.Reader.AsStream(leaveOpen: true);

        public Stream ClientOutput => _clientToRouter.Writer.AsStream(leaveOpen: true);

        public async Task CompleteAsync()
        {
            await _clientToRouter.Writer.CompleteAsync();
            await _routerToClient.Writer.CompleteAsync();
        }
    }
}

/// <summary>Newline-delimited JSON-RPC 2.0 channel over a stream pair.</summary>
internal sealed class JsonLineChannel : IDisposable
{
    private static readonly UTF8Encoding _encoding = new(encoderShouldEmitUTF8Identifier: false);

    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;

    public JsonLineChannel(Stream read, Stream write)
    {
        _reader = new StreamReader(read, _encoding, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        _writer = new StreamWriter(write, _encoding, leaveOpen: true) { AutoFlush = false, NewLine = "\n" };
    }

    public async Task SendAsync(JsonObject message)
    {
        await _writer.WriteLineAsync(message.ToJsonString());
        await _writer.FlushAsync();
    }

    public async Task<JsonObject?> ReadAsync(int timeoutMs = 10000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        var line = await _reader.ReadLineAsync(cts.Token);
        return line is null ? null : JsonNode.Parse(line) as JsonObject;
    }

    public async Task<JsonObject> ReadRequiredAsync(int timeoutMs = 10000) =>
        await ReadAsync(timeoutMs) ?? throw new XunitException("Expected a JSON-RPC line but the stream reached EOF.");

    public async Task<JsonObject> ReadResponseAsync(long id, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            var remaining = (int)Math.Max(1, (deadline - DateTime.UtcNow).TotalMilliseconds);
            var message = await ReadRequiredAsync(remaining);
            var idNode = message["id"];
            if (idNode is not null && idNode.GetValue<long>() == id)
            {
                return message;
            }
        }

        throw new TimeoutException($"Timed out waiting for JSON-RPC response id={id}.");
    }

    public void Dispose()
    {
        _reader.Dispose();
        _writer.Dispose();
    }
}

/// <summary>Readable session stand-in for the frame query engine (tap fan-out + append).</summary>
internal sealed class TestReadableSession : IMcpReadableSession
{
    private readonly Lock _gate = new();
    private readonly List<ISessionTap> _taps = [];

    public Guid TabId { get; } = Guid.NewGuid();

    public McpTabKind Kind { get; init; } = McpTabKind.SerialSession;

    public IRawFrameStore Frames { get; } = new RawFrameStore();

    public FramingOptions FramingOptions { get; init; } = new();

    public int AttachedTapCount
    {
        get
        {
            lock (_gate)
            {
                return _taps.Count;
            }
        }
    }

    public void AttachTap(ISessionTap tap)
    {
        lock (_gate)
        {
            _taps.Add(tap);
        }
    }

    public void DetachTap(string tapId)
    {
        lock (_gate)
        {
            _taps.RemoveAll(tap => string.Equals(tap.Id, tapId, StringComparison.Ordinal));
        }
    }

    public void Emit(in DataFrame frame)
    {
        ISessionTap[] taps;
        lock (_gate)
        {
            taps = [.. _taps];
        }

        foreach (var tap in taps)
        {
            tap.OnFrame(in frame);
        }
    }
}

/// <summary>Dispatcher used by the real companion executable in relay/headless acceptance tests.</summary>
internal sealed class McpProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly StreamWriter _writer;
    private readonly StreamReader _reader;
    private readonly Task<string> _stderrTask;

    private McpProcess(Process process)
    {
        _process = process;
        _writer = process.StandardInput;
        _reader = process.StandardOutput;
        _stderrTask = process.StandardError.ReadToEndAsync();
    }

    public static McpProcess Start(string executable, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Unable to start '{executable}'.");
        return new McpProcess(process);
    }

    public int ProcessId => _process.Id;

    public async Task SendAsync(JsonObject message)
    {
        await _writer.WriteLineAsync(message.ToJsonString());
        await _writer.FlushAsync();
    }

    public async Task<JsonObject> ReadResponseAsync(long id, int timeoutMs = 15000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        while (true)
        {
            var line = await _reader.ReadLineAsync(cts.Token);
            if (line is null)
            {
                throw new XunitException(
                    $"The MCP process closed stdout while waiting for id={id}. stderr: {StderrTail}");
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var message = JsonNode.Parse(line) as JsonObject
                ?? throw new XunitException($"Non-object JSON-RPC line from the MCP process: {line}");
            var idNode = message["id"];
            if (idNode is not null && idNode.GetValue<long>() == id)
            {
                return message;
            }
        }
    }

    public async Task<JsonObject> InitializeAsync(string protocolVersion, long id = 1)
    {
        await SendAsync(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = "initialize",
                ["params"] = new JsonObject
                {
                    ["protocolVersion"] = protocolVersion,
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "integration-tests", ["version"] = "1.0" },
                },
            });

        var response = await ReadResponseAsync(id);
        await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });
        return response;
    }

    public async Task<JsonObject> CallToolAsync(long id, string name, JsonObject? arguments = null)
    {
        await SendAsync(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = name,
                    ["arguments"] = arguments ?? new JsonObject(),
                },
            });

        return await ReadResponseAsync(id);
    }

    public async Task<(int ExitCode, long ElapsedMs)> CloseStdinAndWaitAsync(int timeoutMs = 15000)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            _writer.Close();
        }
        catch (IOException)
        {
            // The process already exited (for example after a CLI parse error).
        }

        return await WaitForExitAsync(timeoutMs, stopwatch).ConfigureAwait(false);
    }

    public async Task<(int ExitCode, long ElapsedMs)> WaitForExitAsync(int timeoutMs = 15000)
    {
        return await WaitForExitAsync(timeoutMs, Stopwatch.StartNew()).ConfigureAwait(false);
    }

    private async Task<(int ExitCode, long ElapsedMs)> WaitForExitAsync(int timeoutMs, Stopwatch stopwatch)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            await _process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException(
                $"The MCP process did not exit within {timeoutMs} ms. stderr: {StderrTail}");
        }

        stopwatch.Stop();
        return (_process.ExitCode, stopwatch.ElapsedMilliseconds);
    }

    public string StderrTail
    {
        get
        {
            if (!_stderrTask.IsCompleted)
            {
                return "<stderr still open>";
            }

            var text = _stderrTask.Result;
            return text.Length <= 2000 ? text : text[^2000..];
        }
    }

    /// <summary>Completes with the full stderr text once the process has closed it.</summary>
    public Task<string> ReadStderrAsync() => _stderrTask;

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
        {
            try
            {
                _process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }

            using var cts = new CancellationTokenSource(5000);
            try
            {
                await _process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                // Best effort.
            }
        }

        _reader.Dispose();
        _writer.Dispose();
        _process.Dispose();
    }
}

internal static class McpExecutableLocator
{
    public static string Require()
    {
        var candidate = FindOptional();
        return candidate ?? throw new XunitException(
            "ChingSerials.Mcp.exe was not found. The integration test project references the Mcp project, " +
            "so the companion executable must be built before running these tests.");
    }

    public static string? FindOptional()
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "ChingSerials.Mcp.exe"),
        };

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ChingSerials.sln")))
        {
            directory = directory.Parent;
        }

        if (directory is not null)
        {
            foreach (var configuration in new[] { "Release", "Debug" })
            {
                candidates.Add(Path.Combine(
                    directory.FullName, "src", "ChingSerials.Mcp", "bin", configuration,
                    "net11.0-windows10.0.19041.0", "ChingSerials.Mcp.exe"));
                candidates.Add(Path.Combine(
                    directory.FullName, "src", "ChingSerials.Mcp", "bin", "x64", configuration,
                    "net11.0-windows10.0.19041.0", "ChingSerials.Mcp.exe"));
            }
        }

        return candidates.FirstOrDefault(File.Exists);
    }
}

internal static class WaitHelpers
{
    public static async Task UntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException($"Condition was not met within {timeoutMs} ms.");
            }

            await Task.Delay(20);
        }
    }
}

internal static class GuiProcessProbe
{
    /// <summary>Number of running <c>ChingSerials.App</c> processes (the WinUI workbench).</summary>
    public static int Count()
    {
        var processes = Process.GetProcessesByName("ChingSerials.App");
        try
        {
            return processes.Length;
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }
}

internal static class TestFrames
{
    public static DataFrame Marker(long sequenceId, string text, FrameOrigin origin = FrameOrigin.Unknown) =>
        new(
            sequenceId,
            DateTimeOffset.UtcNow,
            FrameDirection.Marker,
            Encoding.UTF8.GetBytes(text),
            BusChannelIds.Default,
            origin);

    public static DataFrame Rx(long sequenceId, byte[] payload) =>
        new(
            sequenceId,
            DateTimeOffset.UtcNow,
            FrameDirection.Rx,
            payload,
            BusChannelIds.Default,
            FrameOrigin.Unknown);
}

internal sealed class StaticAuthorizationContext(params McpTabAuthorizationSnapshot[] tabs) : IMcpAuthorizationContext
{
    public McpTabAuthorizationSnapshot? TryGetTab(Guid tabId) =>
        tabs.FirstOrDefault(tab => tab.TabId == tabId);

    public IReadOnlyList<McpTabAuthorizationSnapshot> GetOpenTabs() => tabs;
}

internal sealed class StaticRuntimeState : IMcpRuntimeState
{
    public McpSettings CurrentSettings { get; set; } = McpSettings.Default;

    public McpPolicyProfile EffectiveProfile { get; set; } =
        new(BypassMasterSettingsSwitch: true, McpAccessScope.AllPorts, AllowRead: true, AllowWrite: true, AllowHardwareControl: true, AllowCapture: true);

    public bool IsEmergencyPaused { get; set; }

    public McpPolicyProfile GetEffectiveProfile() => EffectiveProfile;

    public event EventHandler? PolicyOrPauseChanged
    {
        add { }
        remove { }
    }
}
