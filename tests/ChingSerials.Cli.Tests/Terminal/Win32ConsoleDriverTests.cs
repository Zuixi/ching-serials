using ChingSerials.Cli.Cli.Terminal;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.Console;
using Xunit;

namespace ChingSerials.Cli.Tests.Terminal;

/// <summary>
/// Pure bitmask/classification rules for the Win32 console driver plus safe live-instance checks
/// that never touch a real console session. Raw <c>ReadConsoleW</c> behavior is covered by the
/// Spec 13 §11.4 manual matrix (M13.0 Q9).
/// </summary>
public sealed class Win32ConsoleDriverTests
{
    [Fact]
    public void RawInputMode_UsesExplicitMinimalAllowListWithoutMouseOrWindowFlags()
    {
        const CONSOLE_MODE raw = Win32ConsoleDriver.RawInputMode;

        Assert.Equal(
            CONSOLE_MODE.ENABLE_EXTENDED_FLAGS | CONSOLE_MODE.ENABLE_VIRTUAL_TERMINAL_INPUT,
            raw);

        Assert.Equal(0u, (uint)(raw & CONSOLE_MODE.ENABLE_LINE_INPUT));
        Assert.Equal(0u, (uint)(raw & CONSOLE_MODE.ENABLE_ECHO_INPUT));
        Assert.Equal(0u, (uint)(raw & CONSOLE_MODE.ENABLE_PROCESSED_INPUT));
        Assert.Equal(0u, (uint)(raw & CONSOLE_MODE.ENABLE_QUICK_EDIT_MODE));
        Assert.Equal(0u, (uint)(raw & CONSOLE_MODE.ENABLE_INSERT_MODE));
        Assert.Equal(0u, (uint)(raw & CONSOLE_MODE.ENABLE_MOUSE_INPUT));
        Assert.Equal(0u, (uint)(raw & CONSOLE_MODE.ENABLE_WINDOW_INPUT));
        Assert.Equal(0u, (uint)(raw & CONSOLE_MODE.ENABLE_AUTO_POSITION));
    }

    [Fact]
    public void InteractiveStartupSequence_DisablesStaleMouseTrackingAndRequestsBracketedPaste()
    {
        const string seq = Win32ConsoleDriver.InteractiveStartupSequence;

        Assert.Contains(
            "\u001B[?9l\u001B[?1000l\u001B[?1002l\u001B[?1003l\u001B[?1005l\u001B[?1006l\u001B[?1015l\u001B[?1016l",
            seq,
            StringComparison.Ordinal);
        Assert.EndsWith("\u001B[?2004h", seq, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001B[?1004l", seq, StringComparison.Ordinal);
    }

    [Fact]
    public void InteractiveCleanupSequence_DisablesBracketedPasteFocusAndAllMouseModes()
    {
        const string seq = Win32ConsoleDriver.InteractiveCleanupSequence;

        Assert.Contains("\u001B[?2004l", seq, StringComparison.Ordinal);
        Assert.Contains("\u001B[?1004l", seq, StringComparison.Ordinal);
        Assert.Contains(
            "\u001B[?9l\u001B[?1000l\u001B[?1002l\u001B[?1003l\u001B[?1005l\u001B[?1006l\u001B[?1015l\u001B[?1016l",
            seq,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, true, 1)]
    [InlineData(true, false, 1)]
    [InlineData(false, true, 2)]
    [InlineData(false, false, 0)]
    public void SelectInteractiveControlTarget_PrefersStdoutThenFallsBackToStderr(
        bool stdoutVtReady,
        bool stderrVtReady,
        int expected)
    {
        Assert.Equal(
            expected,
            Win32ConsoleDriver.SelectInteractiveControlTarget(stdoutVtReady, stderrVtReady));
    }

    [Fact]
    public void ComputeRestoreInputMode_OrsExtendedFlagsAndPreservesOriginalBits()
    {
        var saved = CONSOLE_MODE.ENABLE_PROCESSED_INPUT
            | CONSOLE_MODE.ENABLE_LINE_INPUT
            | CONSOLE_MODE.ENABLE_ECHO_INPUT
            | CONSOLE_MODE.ENABLE_MOUSE_INPUT
            | CONSOLE_MODE.ENABLE_QUICK_EDIT_MODE
            | CONSOLE_MODE.ENABLE_INSERT_MODE
            | CONSOLE_MODE.ENABLE_AUTO_POSITION;

        var restored = Win32ConsoleDriver.ComputeRestoreInputMode(saved);

        Assert.Equal(
            CONSOLE_MODE.ENABLE_EXTENDED_FLAGS,
            restored & CONSOLE_MODE.ENABLE_EXTENDED_FLAGS);
        Assert.Equal(
            CONSOLE_MODE.ENABLE_QUICK_EDIT_MODE,
            restored & CONSOLE_MODE.ENABLE_QUICK_EDIT_MODE);
        Assert.Equal(
            CONSOLE_MODE.ENABLE_INSERT_MODE,
            restored & CONSOLE_MODE.ENABLE_INSERT_MODE);
        Assert.Equal(
            CONSOLE_MODE.ENABLE_MOUSE_INPUT,
            restored & CONSOLE_MODE.ENABLE_MOUSE_INPUT);
        Assert.Equal(saved | CONSOLE_MODE.ENABLE_EXTENDED_FLAGS, restored);
    }

    [Fact]
    public void ComputeVtOutputMode_SetsVtFlagsAndClearsDisableNewlineAutoReturn()
    {
        var original = CONSOLE_MODE.ENABLE_WRAP_AT_EOL_OUTPUT
            | CONSOLE_MODE.DISABLE_NEWLINE_AUTO_RETURN;

        var mode = Win32ConsoleDriver.ComputeVtOutputMode(original);

        Assert.Equal(0u, (uint)(mode & CONSOLE_MODE.DISABLE_NEWLINE_AUTO_RETURN));
        Assert.Equal(
            CONSOLE_MODE.ENABLE_PROCESSED_OUTPUT,
            mode & CONSOLE_MODE.ENABLE_PROCESSED_OUTPUT);
        Assert.Equal(
            CONSOLE_MODE.ENABLE_VIRTUAL_TERMINAL_PROCESSING,
            mode & CONSOLE_MODE.ENABLE_VIRTUAL_TERMINAL_PROCESSING);
        Assert.Equal(
            CONSOLE_MODE.ENABLE_WRAP_AT_EOL_OUTPUT,
            mode & CONSOLE_MODE.ENABLE_WRAP_AT_EOL_OUTPUT);
    }

    [Theory]
    [InlineData(2u, true, 1)]  // FILE_TYPE_CHAR + GetConsoleMode success -> Console
    [InlineData(2u, false, 0)] // FILE_TYPE_CHAR without a console mode (NUL) -> Unknown
    [InlineData(3u, false, 2)] // FILE_TYPE_PIPE -> Pipe
    [InlineData(3u, true, 2)]
    [InlineData(1u, false, 3)] // FILE_TYPE_DISK -> Disk
    [InlineData(0u, false, 0)] // FILE_TYPE_UNKNOWN -> Unknown
    [InlineData(0x8000u, false, 0)] // FILE_TYPE_REMOTE is not a standard handle -> Unknown
    public void ClassifyHandleKind_MapsFileTypeAndConsoleMode(
        uint fileType,
        bool consoleModeSucceeded,
        int expected)
    {
        Assert.Equal(
            (ConsoleHandleKind)expected,
            Win32ConsoleDriver.ClassifyHandleKind((FILE_TYPE)fileType, consoleModeSucceeded));
    }

    [Theory]
    [InlineData(2, "xterm-256color", null, true)]  // Pipe + TERM
    [InlineData(2, null, "MINGW64", true)]         // Pipe + MSYSTEM
    [InlineData(2, "", "", false)]
    [InlineData(2, null, null, false)]
    [InlineData(1, "xterm-256color", null, false)] // Console + TERM
    [InlineData(3, null, "MINGW64", false)]        // Disk + MSYSTEM
    [InlineData(0, null, null, false)]
    public void ComputeHasMinttyHint_RequiresPipeStdinAndTerminalEnvironment(
        int stdinKind,
        string? term,
        string? msystem,
        bool expected)
    {
        Assert.Equal(
            expected,
            Win32ConsoleDriver.ComputeHasMinttyHint((ConsoleHandleKind)stdinKind, term, msystem));
    }

    [Theory]
    [InlineData(0u, 0)]
    [InlineData(1u, 1)]
    [InlineData(2u, 2)]
    [InlineData(5u, 3)]
    [InlineData(6u, 4)]
    public void MapCtrlType_MapsKnownControlEvents(uint ctrlType, int expected)
    {
        Assert.Equal<ConsoleCtrlSignal?>((ConsoleCtrlSignal)expected, Win32ConsoleDriver.MapCtrlType(ctrlType));
    }

    [Theory]
    [InlineData(3u)]
    [InlineData(4u)]
    [InlineData(99u)]
    public void MapCtrlType_ReturnsNullForUnknownControlEvents(uint ctrlType)
    {
        Assert.Null(Win32ConsoleDriver.MapCtrlType(ctrlType));
    }

    [Fact]
    public void Restore_IsIdempotentWithoutEnteringRawMode()
    {
        using var driver = new Win32ConsoleDriver();

        driver.Restore();
        driver.Restore();
    }

    [Fact]
    public void CancelPendingRead_WithoutActiveReaderIsSafeToRepeat()
    {
        using var driver = new Win32ConsoleDriver();

        driver.CancelPendingRead();
        driver.CancelPendingRead();

        // A cancelled driver must not block a subsequent read attempt.
        Assert.Equal(0, driver.ReadConsoleChars(new char[4]));
    }

    [Fact]
    public void RegisterCtrlHandler_RegistersAndUnregistersIdempotently()
    {
        using var driver = new Win32ConsoleDriver();

        var invocations = 0;
        var registration = driver.RegisterCtrlHandler(_ =>
        {
            invocations++;
            return true;
        });

        registration.Dispose();
        registration.Dispose();

        Assert.Equal(0, invocations);
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var driver = new Win32ConsoleDriver();

        driver.Dispose();
        driver.Dispose();

        Assert.True(Enum.IsDefined(driver.StdoutKind));
    }
}
