using System.Text.Json;
using ChingSerials.Cli.Cli.Args;
using ChingSerials.Cli.Cli.Commands;
using ChingSerials.Cli.Cli.Terminal;
using Xunit;

namespace ChingSerials.Cli.Tests.Host;

public sealed class LsCommandTests
{
    [Fact]
    public async Task Table_ListsPortsWithStableColumns()
    {
        using var harness = new HostTestHarness();
        harness.Console.StdoutKind = ConsoleHandleKind.Pipe;
        harness.Discovery.SetPorts([HostTestHarness.UsbPort("COM5", "10C4", "EA60", "S1")]);

        var exit = await LsCommand.RunAsync(new LsOptions(), Deps(harness));

        Assert.Equal(ExitCode.Success, exit);
        Assert.Contains("PORT", harness.Console.StdoutAsUtf8, StringComparison.Ordinal);
        Assert.Contains("VID:PID", harness.Console.StdoutAsUtf8, StringComparison.Ordinal);
        Assert.Contains("SERIAL", harness.Console.StdoutAsUtf8, StringComparison.Ordinal);
        Assert.Contains("FRIENDLY NAME", harness.Console.StdoutAsUtf8, StringComparison.Ordinal);
        Assert.Contains("COM5", harness.Console.StdoutAsUtf8, StringComparison.Ordinal);
        Assert.Contains("10C4:EA60", harness.Console.StdoutAsUtf8, StringComparison.Ordinal);
        Assert.Contains("S1", harness.Console.StdoutAsUtf8, StringComparison.Ordinal);
        Assert.True(harness.Discovery.Disposed);
    }

    [Fact]
    public async Task Json_EmitsCamelCaseArrayWithoutTouchingStores()
    {
        using var harness = new HostTestHarness();
        harness.Console.StdoutKind = ConsoleHandleKind.Pipe;
        harness.Discovery.SetPorts([HostTestHarness.UsbPort("COM5", "10C4", "EA60", "S1")]);
        var before = Directory.GetFileSystemEntries(harness.Storage.DataDirectory);

        var exit = await LsCommand.RunAsync(new LsOptions { Json = true }, Deps(harness));

        Assert.Equal(ExitCode.Success, exit);
        using var document = JsonDocument.Parse(harness.Console.StdoutAsUtf8);
        var element = Assert.Single(document.RootElement.EnumerateArray());
        Assert.Equal("COM5", element.GetProperty("portName").GetString());
        Assert.Equal("10C4", element.GetProperty("vendorId").GetString());
        Assert.Equal("EA60", element.GetProperty("productId").GetString());
        Assert.Equal("S1", element.GetProperty("serialNumber").GetString());
        Assert.True(element.GetProperty("isUsb").GetBoolean());
        Assert.False(string.IsNullOrEmpty(element.GetProperty("fingerprint").GetString()));
        Assert.Equal(before, Directory.GetFileSystemEntries(harness.Storage.DataDirectory));
    }

    [Fact]
    public async Task Watch_PrintsInitialTableThenHotPlugLinesAndStopsCleanly()
    {
        using var harness = new HostTestHarness();
        harness.Console.StdoutKind = ConsoleHandleKind.Pipe;
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);
        var run = LsCommand.RunAsync(new LsOptions { Watch = true }, Deps(harness));

        await TestWait.UntilAsync(
            () => harness.Console.StdoutAsUtf8.Contains("COM5", StringComparison.Ordinal),
            "the initial table must be printed");
        harness.Discovery.Add(HostTestHarness.VirtualPort("COM9"));
        await TestWait.UntilAsync(
            () => harness.Console.StdoutAsUtf8.Contains("+COM9", StringComparison.Ordinal),
            "an arrival must produce a +PORT line");
        harness.Discovery.Remove("COM5");
        await TestWait.UntilAsync(
            () => harness.Console.StdoutAsUtf8.Contains("-COM5", StringComparison.Ordinal),
            "a removal must produce a -PORT line");

        harness.Console.RaiseCtrl(ConsoleCtrlSignal.CtrlC);
        Assert.Equal(ExitCode.Success, await TestWait.RunToExitAsync(run));
        Assert.True(harness.Discovery.StartWatchingCount > 0);
        Assert.True(harness.Discovery.StopWatchingCount > 0);
        Assert.True(harness.Discovery.Disposed);
        Assert.False(harness.Console.CtrlHandlerRegistered);
    }

    [Fact]
    public async Task Watch_CtrlBreak_ExitsInterrupted()
    {
        using var harness = new HostTestHarness();
        harness.Console.StdoutKind = ConsoleHandleKind.Pipe;
        var run = LsCommand.RunAsync(new LsOptions { Watch = true }, Deps(harness));
        await TestWait.UntilAsync(() => harness.Discovery.StartWatchingCount > 0, "watch must start");

        harness.Console.RaiseCtrl(ConsoleCtrlSignal.CtrlBreak);
        Assert.Equal(ExitCode.Interrupted, await TestWait.RunToExitAsync(run));
        Assert.True(harness.Discovery.StopWatchingCount > 0);
    }

    [Fact]
    public async Task Watch_CancelledToken_ExitsInterrupted()
    {
        using var harness = new HostTestHarness();
        harness.Console.StdoutKind = ConsoleHandleKind.Pipe;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var exit = await LsCommand.RunAsync(new LsOptions { Watch = true }, Deps(harness), cts.Token);
        Assert.Equal(ExitCode.Interrupted, exit);
        Assert.True(harness.Discovery.Disposed);
    }

    [Fact]
    public async Task ConsoleStdout_UsesCrLfLineEndings()
    {
        using var harness = new HostTestHarness();
        harness.Console.StdoutKind = ConsoleHandleKind.Console;
        harness.Discovery.SetPorts([HostTestHarness.VirtualPort("COM5")]);

        var exit = await LsCommand.RunAsync(new LsOptions(), Deps(harness));

        Assert.Equal(ExitCode.Success, exit);
        Assert.Contains("\r\n", harness.Console.StdoutText, StringComparison.Ordinal);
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
