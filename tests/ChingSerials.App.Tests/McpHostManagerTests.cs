using System.Diagnostics;
using System.IO.Pipes;
using ChingSerials.App.Mcp;
using ChingSerials.App.Tests.Support;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using ChingSerials.Mcp.Protocol;
using Xunit;

namespace ChingSerials.App.Tests;

/// <summary>
/// M11.4 host-manager zero side effects while MCP is disabled (Spec 12 Z2/Z9): starting the manager
/// only watches <c>mcp.json</c>, never constructs the HTTP host, and never creates the Named Pipe.
/// </summary>
public sealed class McpHostManagerTests
{
    [Fact]
    public async Task StartWhileDisabled_DoesNotConstructHttpOrCreateThePipe()
    {
        await using var env = new TestEnvironment();
        var factoryInvoked = false;
        using var hub = new McpResourceSubscriptionHub();
        await using var manager = new McpHostManager(
            env.McpSettings,
            env.Coordinator,
            hub,
            new McpHostRoleProvider(),
            new FakeSerialAgentService(),
            env.Paths,
            () =>
            {
                factoryInvoked = true;
                return new NoopHttpHost();
            });

        await manager.StartAsync();

        Assert.False(factoryInvoked);
        Assert.False(manager.Status.IsEnabled);
        Assert.Equal("disabled", manager.Status.HostRole);
        Assert.Equal(McpPipeHostRole.Stopped, manager.Status.PipeRole);
        Assert.False(manager.Status.HttpRunning);
        Assert.Null(manager.Status.HttpPort);
        Assert.Null(manager.Status.LastError);

        var pipeName = McpPipeName.ComputePipeName(
            Process.GetCurrentProcess().SessionId,
            env.Paths.IsPortableMode,
            env.Paths.DataDirectory);
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Assert.ThrowsAsync<TimeoutException>(
            () => client.ConnectAsync(150));
    }

    [Fact]
    public async Task StartWhileDisabled_WatchesExternalMcpJsonCreation()
    {
        await using var env = new TestEnvironment();
        using var store = new McpSettingsStore(env.Paths, env.JsonStore);
        using var hub = new McpResourceSubscriptionHub();
        await using var manager = new McpHostManager(
            store,
            env.Coordinator,
            hub,
            new McpHostRoleProvider(),
            new FakeSerialAgentService(),
            env.Paths,
            () => new NoopHttpHost());

        await manager.StartAsync();
        Assert.False(manager.Status.IsEnabled);

        var observed = new TaskCompletionSource<McpSettings>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        store.Changed += (_, settings) => observed.TrySetResult(settings);

        // Another window enables MCP by writing mcp.json.
        using var external = new McpSettingsStore(env.Paths, new AtomicJsonStore());
        await external.UpdateAsync(static s => s with { IsEnabled = true, AllowRead = true });

        var change = await observed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(change.IsEnabled);
        await WaitUntilAsync(() => manager.Status.IsEnabled);
    }

    [Fact]
    public async Task UnreadableMcpJson_SurfacesErrorButTheManagerKeepsWatchingAndRecovers()
    {
        await using var env = new TestEnvironment();
        var store = new FlakySettingsStore(failFirstLoad: true);
        using var hub = new McpResourceSubscriptionHub();
        await using var manager = new McpHostManager(
            store,
            env.Coordinator,
            hub,
            new McpHostRoleProvider(),
            new FakeSerialAgentService(),
            env.Paths,
            () => new NoopHttpHost());

        await manager.StartAsync();

        Assert.False(manager.Status.IsEnabled);
        Assert.False(string.IsNullOrWhiteSpace(manager.Status.LastError));

        // A later in-process update (or an external file change) clears the transient failure.
        store.RaiseChanged();
        await WaitUntilAsync(() => string.IsNullOrWhiteSpace(manager.Status.LastError));
    }

    [Fact]
    public async Task StatusChanged_IsRaisedWhenTheManagerStarts()
    {
        await using var env = new TestEnvironment();
        using var hub = new McpResourceSubscriptionHub();
        await using var manager = new McpHostManager(
            env.McpSettings,
            env.Coordinator,
            hub,
            new McpHostRoleProvider(),
            new FakeSerialAgentService(),
            env.Paths,
            () => new NoopHttpHost());
        var changes = 0;
        manager.StatusChanged += (_, _) => changes++;

        await manager.StartAsync();

        Assert.True(changes > 0);
    }

    private sealed class NoopHttpHost : IMcpHttpHost
    {
        public bool IsRunning => false;

        public int? BoundPort => null;

        public McpHttpBindMode? BoundBindMode => null;

        public string? LastError => null;

        public Task StartAsync(
            int port,
            string bearerToken,
            McpHttpBindMode bindMode = McpHttpBindMode.Loopback,
            CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Simulates a persistently unreadable mcp.json on the first load only.</summary>
    private sealed class FlakySettingsStore : IMcpSettingsStore
    {
        private readonly MutableMcpSettingsStore _inner = new();
        private readonly bool _failFirstLoad;
        private int _loads;

        public FlakySettingsStore(bool failFirstLoad) => _failFirstLoad = failFirstLoad;

        public McpSettings Current => _inner.Current;

        public bool LastTokenDecryptFailed => false;

        public event EventHandler<McpSettings>? Changed;

        public Task LoadAsync(CancellationToken ct = default)
        {
            if (_failFirstLoad && Interlocked.Increment(ref _loads) == 1)
            {
                throw new StorageException(
                    StorageErrorKind.IoFailure,
                    "mcp.json is unreadable (simulated).");
            }

            return Task.CompletedTask;
        }

        public Task<McpSettings> UpdateAsync(
            Func<McpSettings, McpSettings> update,
            CancellationToken ct = default) => _inner.UpdateAsync(update, ct);

        public string? GetBearerToken() => _inner.GetBearerToken();

        public Task<string> RegenerateBearerTokenAsync(CancellationToken ct = default) =>
            _inner.RegenerateBearerTokenAsync(ct);

        public void RaiseChanged() => Changed?.Invoke(this, Current);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5_000)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException("Condition was not satisfied in time.");
            }

            await Task.Delay(25);
        }
    }
}
