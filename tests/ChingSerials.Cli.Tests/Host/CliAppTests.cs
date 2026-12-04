using System.Text.Json;
using ChingSerials.Cli.Cli.Args;
using ChingSerials.Cli.Cli.Terminal;
using ChingSerials.Core;
using Xunit;

namespace ChingSerials.Cli.Tests.Host;

public sealed class CliAppTests
{
    [Fact]
    public async Task Help_WritesStdoutAndExitsZero()
    {
        using var harness = new HostTestHarness();
        harness.Console.StdoutKind = ConsoleHandleKind.Pipe;

        var exit = await CliApp.RunAsync(["--help"], Deps(harness));

        Assert.Equal(ExitCode.Success, exit);
        Assert.NotEmpty(harness.Console.StdoutAsUtf8);
        Assert.Empty(harness.Console.StderrText);
        Assert.False(harness.Discovery.Disposed);
    }

    [Fact]
    public async Task Version_PrintsProgramNameAndVersion()
    {
        using var harness = new HostTestHarness();
        harness.Console.StdoutKind = ConsoleHandleKind.Pipe;

        var exit = await CliApp.RunAsync(["--version"], Deps(harness));

        Assert.Equal(ExitCode.Success, exit);
        Assert.StartsWith("cserial ", harness.Console.StdoutAsUtf8, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', harness.Console.StdoutAsUtf8);
    }

    [Fact]
    public async Task ParseError_ExitsTwoOnStderr()
    {
        using var harness = new HostTestHarness();

        var exit = await CliApp.RunAsync(["connect", "--baud", "abc"], Deps(harness));

        Assert.Equal(ExitCode.Usage, exit);
        Assert.NotEmpty(harness.Console.StderrText);
        Assert.Empty(harness.Console.StdoutBytes);
        Assert.Empty(harness.Transports.Created);
    }

    [Fact]
    public async Task MissingCommand_ExitsTwo()
    {
        using var harness = new HostTestHarness();

        var exit = await CliApp.RunAsync([], Deps(harness));

        Assert.Equal(ExitCode.Usage, exit);
        Assert.Contains(CliMessages.MissingCommand(), harness.Console.StderrText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ls_DispatchesAndDisposesDiscovery()
    {
        using var harness = new HostTestHarness();
        harness.Console.StdoutKind = ConsoleHandleKind.Pipe;
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);

        var exit = await CliApp.RunAsync(["ls", "--json"], Deps(harness));

        Assert.Equal(ExitCode.Success, exit);
        using var document = JsonDocument.Parse(harness.Console.StdoutAsUtf8);
        Assert.Equal(JsonValueKind.Array, document.RootElement.ValueKind);
        Assert.True(harness.Discovery.Disposed);
    }

    [Fact]
    public async Task ConnectMissingPort_ExitsThreeAndDisposesDiscovery()
    {
        using var harness = new HostTestHarness();

        var exit = await CliApp.RunAsync(["connect", "COM999"], Deps(harness));

        Assert.Equal(ExitCode.PortNotFound, exit);
        Assert.Contains(CliMessages.PortNotFound("COM999"), harness.Console.StderrText, StringComparison.Ordinal);
        Assert.True(harness.Discovery.Disposed);
        Assert.Empty(harness.Transports.Created);
    }

    [Fact]
    public async Task ConnectBusyPort_ExitsFour()
    {
        using var harness = new HostTestHarness();
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        harness.Transports.OpenErrorForIndex = _ => SerialErrorKind.PortBusy;

        var exit = await CliApp.RunAsync(["connect", "COM5"], Deps(harness));

        Assert.Equal(ExitCode.PortBusy, exit);
        Assert.True(harness.Discovery.Disposed);
    }

    private static CliDependencies Deps(HostTestHarness harness) => new()
    {
        Console = harness.Console,
        StoragePaths = harness.Storage,
        Discovery = harness.Discovery,
        TransportFactory = harness.Transports,
        TimeProvider = harness.Time,
    };
}
