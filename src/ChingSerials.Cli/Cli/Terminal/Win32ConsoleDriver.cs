using System.Runtime.InteropServices;
using System.Text;
using ChingSerials.Cli.Cli.Args;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.Console;

namespace ChingSerials.Cli.Cli.Terminal;

/// <summary>
/// Production <see cref="IConsoleDriver"/> over the Win32 console APIs (CsWin32-generated
/// <c>PInvoke</c>). This is the only file in <c>ChingSerials.Cli</c> allowed to call Win32
/// P/Invoke (Spec 13 §13). It never changes the console input or output code page (M13.0 Q2):
/// console output is always written as UTF-16 via <c>WriteConsoleW</c>, and redirected output is
/// written as UTF-8 without a BOM.
/// </summary>
internal sealed class Win32ConsoleDriver : IConsoleDriver, IDisposable
{
    private const uint CtrlCEvent = 0;
    private const uint CtrlBreakEvent = 1;
    private const uint CtrlCloseEvent = 2;
    private const uint CtrlLogoffEvent = 5;
    private const uint CtrlShutdownEvent = 6;

    /// <summary>
    /// Emitted when entering interactive raw mode on the active VT-capable console handle (stdout
    /// when it is a console, else stderr when stdout is redirected): clears any stale mouse
    /// tracking (X10/VT200/Button/Any-Event/UTF-8/SGR/urxvt/SGR-pixel) left by a previously
    /// crashed program in the same terminal tab before requesting bracketed paste
    /// (<c>CSI ?2004h</c>). Does not touch <c>CSI ?1004</c> at startup (ConPTY's internal focus
    /// channel); stale focus reporting is cleared on exit.
    /// </summary>
    internal const string InteractiveStartupSequence =
        "\u001B[?9l\u001B[?1000l\u001B[?1002l\u001B[?1003l\u001B[?1005l\u001B[?1006l\u001B[?1015l\u001B[?1016l\u001B[?2004h";

    /// <summary>
    /// Cursor-invariant teardown emitted on <see cref="Restore"/> to the same console handle that
    /// received <see cref="InteractiveStartupSequence"/> so bracketed paste, stale mouse tracking,
    /// and focus reporting are always cleaned up even when stdout is redirected to a file or
    /// <c>--wait</c> is cancelled before <c>OutputPump</c> starts.
    /// </summary>
    internal const string InteractiveCleanupSequence =
        "\u001B[?2004l\u001B[?1004l\u001B[?9l\u001B[?1000l\u001B[?1002l\u001B[?1003l\u001B[?1005l\u001B[?1006l\u001B[?1015l\u001B[?1016l";

    private static readonly UTF8Encoding _utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly HANDLE _stdinHandle;
    private readonly HANDLE _stdoutHandle;
    private readonly HANDLE _stderrHandle;
    private readonly Lock _modeLock = new();
    private readonly Lock _readLock = new();
    private readonly Lock _streamLock = new();

    private CONSOLE_MODE? _savedStdinMode;
    private CONSOLE_MODE? _savedStdoutMode;
    private CONSOLE_MODE? _savedStderrMode;
    private HANDLE _interactiveControlHandle;

    private volatile bool _cancelRequested;
    private HANDLE _readerThreadHandle;
    private Stream? _stdoutStream;
    private Stream? _stderrStream;
    private int _disposed;

    public Win32ConsoleDriver()
    {
        _stdinHandle = PInvoke.GetStdHandle(STD_HANDLE.STD_INPUT_HANDLE);
        _stdoutHandle = PInvoke.GetStdHandle(STD_HANDLE.STD_OUTPUT_HANDLE);
        _stderrHandle = PInvoke.GetStdHandle(STD_HANDLE.STD_ERROR_HANDLE);

        StdinKind = ClassifyHandle(_stdinHandle);
        StdoutKind = ClassifyHandle(_stdoutHandle);
        StderrKind = ClassifyHandle(_stderrHandle);
    }

    public ConsoleHandleKind StdinKind { get; }

    public ConsoleHandleKind StdoutKind { get; }

    public ConsoleHandleKind StderrKind { get; }

    public bool IsStderrVtEnabled =>
        StderrKind == ConsoleHandleKind.Console
        && TryGetConsoleMode(_stderrHandle, out var mode)
        && (mode & CONSOLE_MODE.ENABLE_VIRTUAL_TERMINAL_PROCESSING) != 0;

    public bool HasMinttyHint =>
        ComputeHasMinttyHint(
            StdinKind,
            Environment.GetEnvironmentVariable("TERM"),
            Environment.GetEnvironmentVariable("MSYSTEM"));

    public bool TryEnterRawMode(bool enableStdoutVt, bool enableStderrVt, out string? errorMessage)
    {
        errorMessage = null;

        if (StdinKind != ConsoleHandleKind.Console || !TryGetConsoleMode(_stdinHandle, out var original))
        {
            errorMessage = CliMessages.UnsupportedConsole();
            return false;
        }

        lock (_modeLock)
        {
            _savedStdinMode ??= original;

            if (!PInvoke.SetConsoleMode(_stdinHandle, RawInputMode))
            {
                _savedStdinMode = null;
                errorMessage = CliMessages.UnsupportedConsole();
                return false;
            }

            var stdoutVtReady = enableStdoutVt
                && StdoutKind == ConsoleHandleKind.Console
                && EnableOutputVt(_stdoutHandle, ref _savedStdoutMode);

            var stderrVtReady = enableStderrVt
                && StderrKind == ConsoleHandleKind.Console
                && EnableOutputVt(_stderrHandle, ref _savedStderrMode);

            // Emit startup mouse cleanup + bracketed-paste request on the first VT-capable console
            // stream (stdout, or stderr when stdout is redirected to a file/pipe).
            var controlHandle = SelectInteractiveControlHandle(stdoutVtReady, stderrVtReady);
            if (!controlHandle.IsNull)
            {
                _interactiveControlHandle = controlHandle;
                WriteConsoleCore(controlHandle, InteractiveStartupSequence);
            }
        }

        return true;
    }

    public void EnableConsoleVtOutput()
    {
        if (StdoutKind != ConsoleHandleKind.Console)
        {
            return;
        }

        lock (_modeLock)
        {
            _ = EnableOutputVt(_stdoutHandle, ref _savedStdoutMode);
        }
    }

    public void Restore()
    {
        lock (_modeLock)
        {
            if (!_interactiveControlHandle.IsNull)
            {
                // Emit matching cleanup before restoring output modes so ?2004h never leaks on
                // stdout-redirected runs or cancelled --wait exits.
                WriteConsoleCore(_interactiveControlHandle, InteractiveCleanupSequence);
                _interactiveControlHandle = HANDLE.Null;
            }

            RestoreMode(_stdinHandle, ref _savedStdinMode, extendFlags: true);
            RestoreMode(_stdoutHandle, ref _savedStdoutMode, extendFlags: false);
            RestoreMode(_stderrHandle, ref _savedStderrMode, extendFlags: false);
        }
    }

    public IDisposable RegisterCtrlHandler(Func<ConsoleCtrlSignal, bool> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        PHANDLER_ROUTINE routine = ctrlType =>
            MapCtrlType(ctrlType) is { } signal && handler(signal);

        _ = PInvoke.SetConsoleCtrlHandler(routine, true);
        return new CtrlHandlerRegistration(routine);
    }

    public void WriteText(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return;
        }

        if (StdoutKind == ConsoleHandleKind.Console)
        {
            WriteConsoleCore(_stdoutHandle, text);
            return;
        }

        WriteBytes(_utf8NoBom.GetBytes(text.ToString()));
    }

    public void WriteBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return;
        }

        GetStream(isStdout: true).Write(bytes);
    }

    public void WriteStderrText(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return;
        }

        if (StderrKind == ConsoleHandleKind.Console)
        {
            WriteConsoleCore(_stderrHandle, text);
            return;
        }

        GetStream(isStdout: false).Write(_utf8NoBom.GetBytes(text.ToString()));
    }

    public void FlushStdout()
    {
        lock (_streamLock)
        {
            _stdoutStream?.Flush();
        }
    }

    public void FlushStderr()
    {
        lock (_streamLock)
        {
            _stderrStream?.Flush();
        }
    }

    public int ReadConsoleChars(char[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);

        if (buffer.Length == 0 || _cancelRequested)
        {
            return 0;
        }

        HANDLE readerThreadHandle;
        lock (_readLock)
        {
            if (_cancelRequested)
            {
                return 0;
            }

            if (!TryDuplicateCurrentThread(out readerThreadHandle))
            {
                return 0;
            }

            _readerThreadHandle = readerThreadHandle;
        }

        uint charsRead = 0;
        BOOL readResult;
        var lastError = 0;
        try
        {
            unsafe
            {
                fixed (char* bufferPtr = buffer)
                {
                    readResult = PInvoke.ReadConsole(
                        _stdinHandle,
                        bufferPtr,
                        (uint)buffer.Length,
                        &charsRead,
                        null);
                }

                if (!readResult)
                {
                    // Capture immediately: CloseHandle below also sets the last P/Invoke error.
                    lastError = Marshal.GetLastPInvokeError();
                }
            }
        }
        finally
        {
            lock (_readLock)
            {
                _readerThreadHandle = HANDLE.Null;
                if (!readerThreadHandle.IsNull)
                {
                    _ = PInvoke.CloseHandle(readerThreadHandle);
                }
            }
        }

        if (_cancelRequested || lastError == (int)WIN32_ERROR.ERROR_OPERATION_ABORTED)
        {
            return 0;
        }

        return readResult && charsRead > 0 ? (int)charsRead : 0;
    }

    public void CancelPendingRead()
    {
        lock (_readLock)
        {
            _cancelRequested = true;
            if (!_readerThreadHandle.IsNull)
            {
                // ERROR_NOT_FOUND simply means no blocking call is in flight right now; the
                // caller retries on a 10 ms loop during shutdown.
                _ = PInvoke.CancelSynchronousIo(_readerThreadHandle);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Restore();
        FlushStdout();
        FlushStderr();
        GC.SuppressFinalize(this);
    }

    // ---- Pure mode / classification helpers (unit-tested directly) ---------------------------

    /// <summary>
    /// Minimal raw VT input mode via an explicit allow-list (Spec 13 §5.1). Setting only
    /// <c>ENABLE_EXTENDED_FLAGS | ENABLE_VIRTUAL_TERMINAL_INPUT</c> clears line, echo, processed,
    /// QuickEdit, Insert, window, and mouse input simultaneously so ConPTY never enables SGR mouse
    /// tracking (<c>CSI ?1003;1006h</c>) when QuickEdit is cleared while <c>ENABLE_MOUSE_INPUT</c>
    /// remains inherited from the parent shell.
    /// </summary>
    internal const CONSOLE_MODE RawInputMode =
        CONSOLE_MODE.ENABLE_EXTENDED_FLAGS | CONSOLE_MODE.ENABLE_VIRTUAL_TERMINAL_INPUT;

    /// <summary>
    /// Restores a saved input mode. <c>ENABLE_EXTENDED_FLAGS</c> must be set or Windows silently
    /// ignores the QuickEdit/Insert bits (M13.0 Q3c).
    /// </summary>
    internal static CONSOLE_MODE ComputeRestoreInputMode(CONSOLE_MODE saved) =>
        saved | CONSOLE_MODE.ENABLE_EXTENDED_FLAGS;

    /// <summary>
    /// Enables processed + VT output and explicitly clears <c>DISABLE_NEWLINE_AUTO_RETURN</c> so a
    /// bare <c>LF</c> returns to column 0 without staircasing (M13.0 Q8).
    /// </summary>
    internal static CONSOLE_MODE ComputeVtOutputMode(CONSOLE_MODE original) =>
        (original | CONSOLE_MODE.ENABLE_PROCESSED_OUTPUT | CONSOLE_MODE.ENABLE_VIRTUAL_TERMINAL_PROCESSING)
        & ~CONSOLE_MODE.DISABLE_NEWLINE_AUTO_RETURN;

    /// <summary>
    /// Classifies a standard handle from <c>GetFileType</c> plus whether <c>GetConsoleMode</c>
    /// succeeded. <c>FILE_TYPE_CHAR</c> is a console only when the mode call works; <c>NUL</c>
    /// reports <c>FILE_TYPE_CHAR</c> but has no console mode.
    /// </summary>
    internal static ConsoleHandleKind ClassifyHandleKind(FILE_TYPE fileType, bool consoleModeSucceeded) =>
        fileType switch
        {
            FILE_TYPE.FILE_TYPE_CHAR when consoleModeSucceeded => ConsoleHandleKind.Console,
            FILE_TYPE.FILE_TYPE_PIPE => ConsoleHandleKind.Pipe,
            FILE_TYPE.FILE_TYPE_DISK => ConsoleHandleKind.Disk,
            _ => ConsoleHandleKind.Unknown,
        };

    /// <summary>MSYS2/mintty exposes a pipe on stdin with <c>TERM</c>/<c>MSYSTEM</c> set (Spec 13 §5.1).</summary>
    internal static bool ComputeHasMinttyHint(ConsoleHandleKind stdinKind, string? term, string? msystem) =>
        stdinKind == ConsoleHandleKind.Pipe
        && (!string.IsNullOrEmpty(term) || !string.IsNullOrEmpty(msystem));

    /// <summary>Maps a <c>SetConsoleCtrlHandler</c> control type to the driver's signal enum.</summary>
    internal static ConsoleCtrlSignal? MapCtrlType(uint ctrlType) => ctrlType switch
    {
        CtrlCEvent => ConsoleCtrlSignal.CtrlC,
        CtrlBreakEvent => ConsoleCtrlSignal.CtrlBreak,
        CtrlCloseEvent => ConsoleCtrlSignal.Close,
        CtrlLogoffEvent => ConsoleCtrlSignal.Logoff,
        CtrlShutdownEvent => ConsoleCtrlSignal.Shutdown,
        _ => null,
    };

    /// <summary>
    /// Selects which console stream receives <see cref="InteractiveStartupSequence"/> and its
    /// paired <see cref="InteractiveCleanupSequence"/> (stdout when VT-capable, else stderr).
    /// </summary>
    internal static int SelectInteractiveControlTarget(bool stdoutVtReady, bool stderrVtReady) =>
        stdoutVtReady ? 1 : stderrVtReady ? 2 : 0;

    private HANDLE SelectInteractiveControlHandle(bool stdoutVtReady, bool stderrVtReady) =>
        SelectInteractiveControlTarget(stdoutVtReady, stderrVtReady) switch
        {
            1 => _stdoutHandle,
            2 => _stderrHandle,
            _ => HANDLE.Null,
        };

    // ---- Win32 plumbing ----------------------------------------------------------------------

    private static ConsoleHandleKind ClassifyHandle(HANDLE handle)
    {
        var fileType = PInvoke.GetFileType(handle);
        var consoleModeSucceeded = TryGetConsoleMode(handle, out _);
        return ClassifyHandleKind(fileType, consoleModeSucceeded);
    }

    private static unsafe bool TryGetConsoleMode(HANDLE handle, out CONSOLE_MODE mode)
    {
        if (handle.IsNull)
        {
            mode = default;
            return false;
        }

        CONSOLE_MODE value;
        var succeeded = PInvoke.GetConsoleMode(handle, &value);
        mode = value;
        return succeeded;
    }

    private static unsafe bool TryDuplicateCurrentThread(out HANDLE duplicated)
    {
        HANDLE result;
        var succeeded = PInvoke.DuplicateHandle(
            PInvoke.GetCurrentProcess(),
            PInvoke.GetCurrentThread(),
            PInvoke.GetCurrentProcess(),
            &result,
            0,
            false,
            DUPLICATE_HANDLE_OPTIONS.DUPLICATE_SAME_ACCESS);

        duplicated = succeeded ? result : HANDLE.Null;
        return succeeded;
    }

    /// <summary>
    /// Saves the current mode (once) and best-effort enables VT output. Returns whether the mode
    /// is now VT-enabled so callers only emit escape sequences the console can interpret.
    /// </summary>
    private static bool EnableOutputVt(HANDLE handle, ref CONSOLE_MODE? saved)
    {
        if (saved is not null)
        {
            return true;
        }

        if (!TryGetConsoleMode(handle, out var original))
        {
            return false;
        }

        saved = original;
        return PInvoke.SetConsoleMode(handle, ComputeVtOutputMode(original));
    }

    private static void RestoreMode(HANDLE handle, ref CONSOLE_MODE? saved, bool extendFlags)
    {
        if (saved is not { } mode)
        {
            return;
        }

        saved = null;
        if (handle.IsNull)
        {
            return;
        }

        var target = extendFlags ? ComputeRestoreInputMode(mode) : mode;
        _ = PInvoke.SetConsoleMode(handle, target);
    }

    private static unsafe void WriteConsoleCore(HANDLE handle, ReadOnlySpan<char> text)
    {
        var remaining = text;
        while (!remaining.IsEmpty)
        {
            uint written = 0;
            BOOL succeeded;
            fixed (char* bufferPtr = remaining)
            {
                succeeded = PInvoke.WriteConsole(handle, bufferPtr, (uint)remaining.Length, &written, null);
            }

            if (!succeeded || written == 0)
            {
                return;
            }

            remaining = remaining[(int)written..];
        }
    }

    private Stream GetStream(bool isStdout)
    {
        lock (_streamLock)
        {
            if (isStdout)
            {
                return _stdoutStream ??= System.Console.OpenStandardOutput();
            }

            return _stderrStream ??= System.Console.OpenStandardError();
        }
    }

    private sealed class CtrlHandlerRegistration : IDisposable
    {
        private PHANDLER_ROUTINE? _routine;

        public CtrlHandlerRegistration(PHANDLER_ROUTINE routine) => _routine = routine;

        public void Dispose()
        {
            var routine = Interlocked.Exchange(ref _routine, null);
            if (routine is not null)
            {
                _ = PInvoke.SetConsoleCtrlHandler(routine, false);
            }
        }
    }
}
