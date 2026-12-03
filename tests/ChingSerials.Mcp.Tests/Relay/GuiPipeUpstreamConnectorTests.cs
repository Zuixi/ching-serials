using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Protocol;
using ChingSerials.Mcp.Relay;
using ChingSerials.Mcp.Tests.Support;
using Xunit;

namespace ChingSerials.Mcp.Tests.Relay;

/// <summary>
/// Spec 12 §7.3 lazy-upstream policy: never launch a duplicate or a GUI when the pipe is busy or the
/// settings/auto-launch policy forbids it, and launch exactly once under concurrency.
/// </summary>
public sealed class GuiPipeUpstreamConnectorTests
{
    private static readonly GuiPipeConnectorOptions _fast = new()
    {
        DirectConnectTimeout = TimeSpan.FromMilliseconds(30),
        ExistingGuiPollTimeout = TimeSpan.FromMilliseconds(50),
        LaunchReadinessTimeout = TimeSpan.FromMilliseconds(300),
        LaunchMutexWait = TimeSpan.FromSeconds(2),
        PollInterval = TimeSpan.FromMilliseconds(10),
    };

    [Fact]
    public async Task Disabled_settings_returns_MCP_DISABLED_without_launching()
    {
        var pipe = new FakePipeConnector();
        var launcher = new FakeGuiLauncher();
        var settings = new FakeSettingsStore(new McpSettings(IsEnabled: false));
        using var paths = new TestStoragePaths();
        var connector = Create(pipe, settings, new FakeSessionProcessProbe(), launcher, paths);

        var error = await Assert.ThrowsAsync<McpRelayUpstreamException>(
            () => connector.ConnectAsync(CancellationToken.None));

        Assert.Equal(McpErrorCodes.McpDisabled, error.ErrorCode);
        Assert.Empty(launcher.Calls);
        Assert.Equal(1, pipe.ConnectCount);
    }

    [Fact]
    public async Task Auto_launch_disabled_returns_GUI_UNAVAILABLE_without_launching()
    {
        var pipe = new FakePipeConnector();
        var launcher = new FakeGuiLauncher();
        var settings = new FakeSettingsStore(new McpSettings(IsEnabled: true, AutoLaunchGui: false));
        using var paths = new TestStoragePaths();
        var connector = Create(pipe, settings, new FakeSessionProcessProbe(), launcher, paths);

        var error = await Assert.ThrowsAsync<McpRelayUpstreamException>(
            () => connector.ConnectAsync(CancellationToken.None));

        Assert.Equal(McpErrorCodes.GuiUnavailable, error.ErrorCode);
        Assert.Contains("auto-launch", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(launcher.Calls);
    }

    [Fact]
    public async Task Busy_pipe_returns_GUI_UNAVAILABLE_and_never_launches()
    {
        var pipe = new FakePipeConnector
        {
            OnConnect = static (_, _, _) => throw new PipeConnectException(
                PipeConnectFailure.Busy,
                "ERROR_PIPE_BUSY (231)"),
        };
        var launcher = new FakeGuiLauncher();
        var settings = new FakeSettingsStore(new McpSettings(IsEnabled: true, AutoLaunchGui: true));
        using var paths = new TestStoragePaths();
        var connector = Create(pipe, settings, new FakeSessionProcessProbe(), launcher, paths);

        var error = await Assert.ThrowsAsync<McpRelayUpstreamException>(
            () => connector.ConnectAsync(CancellationToken.None));

        Assert.Equal(McpErrorCodes.GuiUnavailable, error.ErrorCode);
        Assert.Contains("busy", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(launcher.Calls);
    }

    [Fact]
    public async Task Access_denied_pipe_returns_GUI_UNAVAILABLE_and_never_launches()
    {
        var pipe = new FakePipeConnector
        {
            OnConnect = static (_, _, _) => throw new PipeConnectException(
                PipeConnectFailure.AccessDenied,
                "access denied"),
        };
        var launcher = new FakeGuiLauncher();
        using var paths = new TestStoragePaths();
        var connector = Create(
            pipe,
            new FakeSettingsStore(new McpSettings(IsEnabled: true)),
            new FakeSessionProcessProbe(),
            launcher,
            paths);

        var error = await Assert.ThrowsAsync<McpRelayUpstreamException>(
            () => connector.ConnectAsync(CancellationToken.None));

        Assert.Equal(McpErrorCodes.GuiUnavailable, error.ErrorCode);
        Assert.Empty(launcher.Calls);
    }

    [Fact]
    public async Task Existing_gui_process_is_polled_but_never_relaunched()
    {
        var pipe = new FakePipeConnector();
        var launcher = new FakeGuiLauncher();
        var probe = new FakeSessionProcessProbe { GuiRunning = true };
        using var paths = new TestStoragePaths();
        var connector = Create(
            pipe,
            new FakeSettingsStore(new McpSettings(IsEnabled: true)),
            probe,
            launcher,
            paths);

        var error = await Assert.ThrowsAsync<McpRelayUpstreamException>(
            () => connector.ConnectAsync(CancellationToken.None));

        Assert.Equal(McpErrorCodes.GuiUnavailable, error.ErrorCode);
        Assert.Contains("already running", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(pipe.ConnectCount > 1);
        Assert.Empty(launcher.Calls);
    }

    [Fact]
    public async Task Successful_direct_connect_skips_settings_and_launch()
    {
        var pipe = new FakePipeConnector
        {
            OnConnect = static (_, _, _) => Task.FromResult<IMcpUpstreamConnection>(
                new InMemoryUpstreamConnection()),
        };
        var launcher = new FakeGuiLauncher();
        using var paths = new TestStoragePaths();
        var connector = Create(
            pipe,
            new FakeSettingsStore(new McpSettings(IsEnabled: false)),
            new FakeSessionProcessProbe(),
            launcher,
            paths);

        await using var connection = await connector.ConnectAsync(CancellationToken.None);

        Assert.NotNull(connection);
        Assert.Empty(launcher.Calls);
        Assert.Equal(1, pipe.ConnectCount);
    }

    [Fact]
    public async Task Concurrent_connectors_launch_exactly_once()
    {
        using var paths = new TestStoragePaths();
        var launcher = new FakeGuiLauncher();
        var launched = 0;
        var pipe = new FakePipeConnector
        {
            OnConnect = (_, _, _) => Volatile.Read(ref launched) == 1
                ? Task.FromResult<IMcpUpstreamConnection>(new InMemoryUpstreamConnection())
                : throw new PipeConnectException(PipeConnectFailure.NotFound, "no listener"),
        };
        launcher.Outcome = GuiLaunchOutcome.Success(4242, usedExplorerFallback: false);
        var settings = new FakeSettingsStore(new McpSettings(IsEnabled: true, AutoLaunchGui: true));
        var probe = new FakeSessionProcessProbe();
        var mutex = $@"Local\ChingSerials.Mcp.Tests.Launch.{Guid.NewGuid():N}";

        GuiPipeUpstreamConnector CreateConnector() => new(
            _fast with { PipeName = PipeName(mutex), LaunchMutexName = mutex },
            settings,
            pipe,
            probe,
            new FakeExecutableValidator(),
            new CountingLauncher(launcher, () => Interlocked.Exchange(ref launched, 1)),
            paths);

        var first = CreateConnector();
        var second = CreateConnector();

        var connections = await Task.WhenAll(
            first.ConnectAsync(CancellationToken.None),
            second.ConnectAsync(CancellationToken.None));

        try
        {
            Assert.Single(launcher.Calls);
            Assert.Equal(1, Volatile.Read(ref launched));
            Assert.All(connections, Assert.NotNull);
        }
        finally
        {
            foreach (var connection in connections)
            {
                await connection.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task Invalid_executable_is_reported_without_launching()
    {
        var pipe = new FakePipeConnector();
        var launcher = new FakeGuiLauncher();
        var validator = new FakeExecutableValidator
        {
            Result = GuiExecutableValidation.Invalid("The sibling ChingSerials.App.exe is missing."),
        };
        using var paths = new TestStoragePaths();
        var connector = Create(
            pipe,
            new FakeSettingsStore(new McpSettings(IsEnabled: true)),
            new FakeSessionProcessProbe(),
            launcher,
            paths,
            validator: validator);

        var error = await Assert.ThrowsAsync<McpRelayUpstreamException>(
            () => connector.ConnectAsync(CancellationToken.None));

        Assert.Equal(McpErrorCodes.GuiUnavailable, error.ErrorCode);
        Assert.Contains("missing", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(launcher.Calls);
    }

    [Fact]
    public async Task Launch_without_pipe_readiness_returns_GUI_UNAVAILABLE()
    {
        var pipe = new FakePipeConnector();
        var launcher = new FakeGuiLauncher();
        using var paths = new TestStoragePaths();
        var connector = Create(
            pipe,
            new FakeSettingsStore(new McpSettings(IsEnabled: true)),
            new FakeSessionProcessProbe(),
            launcher,
            paths);

        var error = await Assert.ThrowsAsync<McpRelayUpstreamException>(
            () => connector.ConnectAsync(CancellationToken.None));

        Assert.Equal(McpErrorCodes.GuiUnavailable, error.ErrorCode);
        Assert.Single(launcher.Calls);
    }

    private static GuiPipeUpstreamConnector Create(
        FakePipeConnector pipe,
        FakeSettingsStore settings,
        FakeSessionProcessProbe probe,
        FakeGuiLauncher launcher,
        TestStoragePaths paths,
        FakeExecutableValidator? validator = null)
    {
        var suffix = Guid.NewGuid().ToString("N");
        return new GuiPipeUpstreamConnector(
            new GuiPipeConnectorOptions
            {
                PipeName = $"ChingSerials.Mcp.Tests.{suffix}",
                LaunchMutexName = $@"Local\ChingSerials.Mcp.Tests.Launch.{suffix}",
                DirectConnectTimeout = _fast.DirectConnectTimeout,
                ExistingGuiPollTimeout = _fast.ExistingGuiPollTimeout,
                LaunchReadinessTimeout = _fast.LaunchReadinessTimeout,
                LaunchMutexWait = _fast.LaunchMutexWait,
                PollInterval = _fast.PollInterval,
            },
            settings,
            pipe,
            probe,
            validator ?? new FakeExecutableValidator(),
            launcher,
            paths);
    }

    private static string PipeName(string mutex) => "ChingSerials.Mcp.Tests." + mutex[^16..];

    private sealed class CountingLauncher(FakeGuiLauncher inner, Action onLaunch) : IDetachedGuiLauncher
    {
        public GuiLaunchOutcome Launch(string executablePath, string? arguments, bool minimized)
        {
            onLaunch();
            return inner.Launch(executablePath, arguments, minimized);
        }
    }
}
