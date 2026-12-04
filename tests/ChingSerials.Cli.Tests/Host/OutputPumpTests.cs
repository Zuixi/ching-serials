using System.Text;
using ChingSerials.Cli.Cli.Args;
using ChingSerials.Cli.Cli.Host;
using ChingSerials.Cli.Cli.Terminal;
using ChingSerials.Cli.Tests.Host.Fakes;
using ChingSerials.Cli.Tests.TestHelpers;
using ChingSerials.Core;
using Xunit;

namespace ChingSerials.Cli.Tests.Host;

public sealed class OutputPumpTests
{
    [Theory]
    [InlineData("Safe")]
    [InlineData("Raw")]
    [InlineData("Strip")]
    public async Task ConsoleExit_WritesTerminalResetUnderEveryVtPolicy(string policyName)
    {
        var (pump, console, tap, _) = Create(stdoutIsConsole: true, policy: Enum.Parse<VtPolicy>(policyName));
        await using var _pump = pump;
        pump.Start();

        tap.Complete();
        await pump.DrainAndResetAsync(TimeSpan.FromSeconds(1));

        Assert.EndsWith(OutputPump.TerminalResetSequence, console.StdoutText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Safe")]
    [InlineData("Raw")]
    public async Task PipeExit_NeverWritesTerminalReset(string policyName)
    {
        var (pump, console, tap, _) = Create(stdoutIsConsole: false, policy: Enum.Parse<VtPolicy>(policyName));
        await using var _pump = pump;
        pump.Start();
        Feed(tap, "abc");

        tap.Complete();
        await pump.DrainAndResetAsync(TimeSpan.FromSeconds(1));

        Assert.DoesNotContain('\u001b', console.StdoutAsUtf8);
        Assert.Equal("abc", console.StdoutAsUtf8);
    }

    [Fact]
    public async Task HexMode_DrainFlushesPartialLine()
    {
        var (pump, console, tap, _) = Create(stdoutIsConsole: false, hexMode: true);
        await using var _pump = pump;
        pump.Start();
        FeedBytes(tap, [0x41]);

        tap.Complete();
        await pump.DrainAndResetAsync(TimeSpan.FromSeconds(1));

        Assert.Contains("41", console.StdoutAsUtf8, StringComparison.Ordinal);
        Assert.Contains('\n', console.StdoutAsUtf8);
    }

    [Fact]
    public async Task LocalChannelDrop_ReportsExactBytesAndRecoversFilter()
    {
        var (pump, console, tap, _) = Create(stdoutIsConsole: false);
        await using var _pump = pump;

        // The first chunk opens a DCS string that would swallow every later character until ST.
        FeedBytes(tap, [0x1B, 0x50, .. Enumerable.Repeat((byte)'q', 2_000).ToArray()]);
        for (var index = 0; index < CliRxTap.Capacity - 1; index++)
        {
            Feed(tap, "x");
        }

        // This write forces the oldest (DCS) item out of the bounded channel.
        Feed(tap, "OK");

        pump.Start();
        await TestWait.UntilAsync(
            () => console.StdoutAsUtf8.Contains("OK", StringComparison.Ordinal),
            "post-gap text must be visible after the decoder reset");

        tap.Complete();
        await pump.DrainAndResetAsync(TimeSpan.FromSeconds(1));

        Assert.Contains(CliMessages.OutputDropped(2_002), console.StderrText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UpstreamLoss_IsReportedPromptlyWithoutTrailingRxAndResetsFilter()
    {
        var (pump, console, tap, _) = Create(stdoutIsConsole: false);
        await using var _pump = pump;
        pump.Start();

        // Enter StringDrop; without a reset every following character would be swallowed.
        Feed(tap, "\u001bPhidden");
        await TestWait.UntilAsync(() => pump.TotalRxBytes > 0, "first chunk processed");

        FeedMarker(tap, "marker:data_loss:7");
        await TestWait.UntilAsync(
            () => console.StderrText.Contains(CliMessages.RxOverrun(7), StringComparison.Ordinal),
            "upstream loss notice must be prompt even without a trailing RX chunk");

        Feed(tap, "OK");
        await TestWait.UntilAsync(
            () => console.StdoutAsUtf8.Contains("OK", StringComparison.Ordinal),
            "filter must be back at Ground after upstream loss");

        tap.Complete();
        await pump.DrainAndResetAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task LocalEcho_TranslatesLineEndings()
    {
        var (pump, console, tap, _) = Create(stdoutIsConsole: false);
        await using var _pump = pump;
        pump.Start();

        pump.EnqueueLocalEcho("a\rb");
        await TestWait.UntilAsync(
            () => console.StdoutAsUtf8.Contains("a\r\nb", StringComparison.Ordinal),
            "local echo must translate CR to CRLF");

        tap.Complete();
        await pump.DrainAndResetAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task IdleTimer_FlushesPartialUtf8AfterTwoSeconds()
    {
        var (pump, console, tap, time) = Create(stdoutIsConsole: false);
        await using var _pump = pump;
        pump.Start();

        FeedBytes(tap, [0xC3]);
        await TestWait.UntilAsync(() => pump.TotalRxBytes == 1, "partial byte processed");

        time.Advance(TimeSpan.FromSeconds(2));
        await TestWait.UntilAsync(
            () => console.StdoutAsUtf8.Contains('�'),
            "idle timer must flush a dangling decoder sequence");

        tap.Complete();
        await pump.DrainAndResetAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task UpstreamLoss_ResetsRxTranscoderBeforeTheNextChunk()
    {
        var (pump, console, tap, _) = Create(stdoutIsConsole: false);
        await using var _pump = pump;
        pump.Start();

        FeedBytes(tap, [0xC3]);
        await TestWait.UntilAsync(() => pump.TotalRxBytes == 1, "partial byte processed");

        FeedMarker(tap, "marker:data_loss:1");
        Feed(tap, "OK");
        await TestWait.UntilAsync(
            () => console.StdoutAsUtf8.Contains("OK", StringComparison.Ordinal),
            "the next chunk must be decoded from a fresh UTF-8 state");
        Assert.DoesNotContain('�', console.StdoutAsUtf8);

        tap.Complete();
        await pump.DrainAndResetAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task ConsoleExit_InHexMode_WritesTerminalReset()
    {
        var (pump, console, tap, _) = Create(stdoutIsConsole: true, hexMode: true);
        await using var _pump = pump;
        pump.Start();
        FeedBytes(tap, [0x41]);

        tap.Complete();
        await pump.DrainAndResetAsync(TimeSpan.FromSeconds(1));

        Assert.EndsWith(OutputPump.TerminalResetSequence, console.StdoutText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DrainAndReset_ReturnsPromptlyAfterTapCompletion()
    {
        var (pump, _, tap, _) = Create(stdoutIsConsole: false);
        await using var _pump = pump;
        pump.Start();
        tap.Complete();

        var started = Environment.TickCount64;
        await pump.DrainAndResetAsync(TimeSpan.FromSeconds(2));
        Assert.True(Environment.TickCount64 - started < 1_500);
    }

    private static (OutputPump Pump, FakeConsoleDriver Console, CliRxTap Tap, FakeTimeProvider Time) Create(
        bool stdoutIsConsole,
        VtPolicy policy = VtPolicy.Safe,
        bool hexMode = false)
    {
        var console = new FakeConsoleDriver { StdoutKind = stdoutIsConsole ? ConsoleHandleKind.Console : ConsoleHandleKind.Pipe };
        var gate = new ConsoleWriteGate(console);
        var time = new FakeTimeProvider();
        var notices = new NoticeWriter(console, gate, time, quiet: false);
        OutputPump? pump = null;
        var tap = new CliRxTap(() => pump?.SignalUpstreamLoss());
        pump = new OutputPump(
            console,
            gate,
            tap,
            notices,
            policy,
            TextEncodingKind.Utf8,
            hexMode,
            stdoutIsConsole,
            time);
        return (pump, console, tap, time);
    }

    private static void Feed(CliRxTap tap, string text) => FeedBytes(tap, Encoding.UTF8.GetBytes(text));

    private static void FeedBytes(CliRxTap tap, byte[] payload) =>
        tap.OnFrame(new DataFrame(0, DateTimeOffset.UnixEpoch, FrameDirection.Rx, payload));

    private static void FeedMarker(CliRxTap tap, string marker) =>
        tap.OnFrame(new DataFrame(
            0,
            DateTimeOffset.UnixEpoch,
            FrameDirection.Marker,
            Encoding.UTF8.GetBytes(marker)));
}
