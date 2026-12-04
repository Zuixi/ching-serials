using ChingSerials.Cli.Cli.Host;
using ChingSerials.Cli.Cli.Terminal;
using ChingSerials.Cli.Tests.Host.Fakes;
using ChingSerials.Cli.Tests.TestHelpers;
using Xunit;

namespace ChingSerials.Cli.Tests.Host;

public sealed class NoticeWriterTests
{
    [Fact]
    public void Notice_OnPipe_IsCrLfFramedWithoutEscapes()
    {
        var (writer, console, _) = Create(ConsoleHandleKind.Pipe, isVt: false);
        writer.WriteNotice("hello");

        Assert.Equal("\r\nhello\r\n", console.StderrText);
        Assert.True(console.FlushStdoutCount > 0);
    }

    [Fact]
    public void Notice_OnVtConsole_IsDimStyled()
    {
        var (writer, console, _) = Create(ConsoleHandleKind.Console, isVt: true);
        writer.WriteNotice("hello");

        Assert.Equal("\r\n\u001b[2mhello\u001b[0m\r\n", console.StderrText);
    }

    [Fact]
    public void Notice_OnConsoleWithoutVt_IsNotStyled()
    {
        var (writer, console, _) = Create(ConsoleHandleKind.Console, isVt: false);
        writer.WriteNotice("hello");

        Assert.DoesNotContain('\u001b', console.StderrText);
    }

    [Fact]
    public void Error_OnVtConsole_IsNeverDimmed()
    {
        var (writer, console, _) = Create(ConsoleHandleKind.Console, isVt: true);
        writer.WriteError("boom");

        Assert.DoesNotContain("\u001b[2m", console.StderrText, StringComparison.Ordinal);
        Assert.Contains("boom", console.StderrText, StringComparison.Ordinal);
    }

    [Fact]
    public void Quiet_SuppressesNoticesButKeepsErrorsAndCriticalNotices()
    {
        var (writer, console, _) = Create(ConsoleHandleKind.Pipe, isVt: false, quiet: true);
        writer.WriteNotice("hidden");
        writer.WriteError("error-visible");
        writer.WriteCriticalNotice("critical-visible");

        Assert.DoesNotContain("hidden", console.StderrText, StringComparison.Ordinal);
        Assert.Contains("error-visible", console.StderrText, StringComparison.Ordinal);
        Assert.Contains("critical-visible", console.StderrText, StringComparison.Ordinal);
    }

    [Fact]
    public void Throttled_WritesAtMostOncePerInterval()
    {
        var (writer, console, time) = Create(ConsoleHandleKind.Pipe, isVt: false);

        Assert.True(writer.WriteThrottled("key", "first", TimeSpan.FromSeconds(1)));
        Assert.False(writer.WriteThrottled("key", "second", TimeSpan.FromSeconds(1)));
        Assert.DoesNotContain("second", console.StderrText, StringComparison.Ordinal);

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(writer.WriteThrottled("key", "third", TimeSpan.FromSeconds(1)));
        Assert.Contains("third", console.StderrText, StringComparison.Ordinal);
    }

    [Fact]
    public void Throttled_DifferentKeysAreIndependent()
    {
        var (writer, console, _) = Create(ConsoleHandleKind.Pipe, isVt: false);

        Assert.True(writer.WriteThrottled("a", "alpha", TimeSpan.FromMinutes(1)));
        Assert.True(writer.WriteThrottled("b", "beta", TimeSpan.FromMinutes(1)));
        Assert.Contains("alpha", console.StderrText, StringComparison.Ordinal);
        Assert.Contains("beta", console.StderrText, StringComparison.Ordinal);
    }

    [Fact]
    public void Quiet_ThrottledReturnsFalseAndWritesNothing()
    {
        var (writer, console, _) = Create(ConsoleHandleKind.Pipe, isVt: false, quiet: true);

        Assert.False(writer.WriteThrottled("key", "hidden", TimeSpan.FromSeconds(1)));
        Assert.Empty(console.StderrText);
    }

    private static (NoticeWriter Writer, FakeConsoleDriver Console, FakeTimeProvider Time) Create(
        ConsoleHandleKind stderrKind,
        bool isVt,
        bool quiet = false)
    {
        var console = new FakeConsoleDriver
        {
            StderrKind = stderrKind,
            IsStderrVtEnabled = isVt,
        };
        var time = new FakeTimeProvider();
        var gate = new ConsoleWriteGate(console);
        return (new NoticeWriter(console, gate, time, quiet), console, time);
    }
}
