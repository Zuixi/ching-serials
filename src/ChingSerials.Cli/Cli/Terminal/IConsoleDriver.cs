namespace ChingSerials.Cli.Cli.Terminal;

/// <summary>Kind of handle backing a standard stream, as reported by the Windows <c>GetFileType</c>.</summary>
internal enum ConsoleHandleKind : byte
{
    Unknown = 0,
    Console,
    Pipe,
    Disk,
}

/// <summary>Console control signals delivered to a <c>SetConsoleCtrlHandler</c> callback.</summary>
internal enum ConsoleCtrlSignal : byte
{
    CtrlC,
    CtrlBreak,
    Close,
    Logoff,
    Shutdown,
}

/// <summary>
/// Console seam over the Win32 console APIs. The production implementation is
/// <c>Win32ConsoleDriver</c> (M13.2); tests and the session host depend only on this interface.
/// </summary>
internal interface IConsoleDriver
{
    ConsoleHandleKind StdinKind { get; }

    ConsoleHandleKind StdoutKind { get; }

    ConsoleHandleKind StderrKind { get; }

    /// <summary>
    /// <c>true</c> when stderr is a console whose <c>ENABLE_VIRTUAL_TERMINAL_PROCESSING</c> mode is
    /// already active, so dim ANSI styling may be emitted without leaking raw escapes.
    /// </summary>
    bool IsStderrVtEnabled { get; }

    /// <summary>
    /// <c>true</c> when stdin is a pipe and the environment suggests an MSYS2/mintty host
    /// (<c>TERM</c> or <c>MSYSTEM</c> set), which has no Windows console input available.
    /// </summary>
    bool HasMinttyHint { get; }

    /// <summary>
    /// Switches an interactive console to raw VT input and enables VT output processing on the
    /// console streams selected by the caller. When <paramref name="enableStdoutVt"/> is set the
    /// driver also writes <c>CSI ?2004h</c> to request bracketed paste from the host terminal.
    /// Returns <c>false</c> with <paramref name="errorMessage"/> when the console cannot provide
    /// virtual terminal input.
    /// </summary>
    bool TryEnterRawMode(bool enableStdoutVt, bool enableStderrVt, out string? errorMessage);

    /// <summary>
    /// Stream-mode only: when stdout is a console, saves and enables
    /// <c>ENABLE_PROCESSED_OUTPUT | ENABLE_VIRTUAL_TERMINAL_PROCESSING</c> on stdout. Input and
    /// stderr modes are untouched and no <c>CSI ?2004h</c> is written.
    /// </summary>
    void EnableConsoleVtOutput();

    /// <summary>
    /// Idempotently restores every console mode saved by <see cref="TryEnterRawMode"/> or
    /// <see cref="EnableConsoleVtOutput"/>. Input restoration passes <c>ENABLE_EXTENDED_FLAGS</c>
    /// so QuickEdit/Insert are actually restored.
    /// </summary>
    void Restore();

    /// <summary>Registers a console control handler; dispose the result to unregister it.</summary>
    IDisposable RegisterCtrlHandler(Func<ConsoleCtrlSignal, bool> handler);

    /// <summary>Writes UTF-16 text to the console via <c>WriteConsoleW</c> (never changes code pages).</summary>
    void WriteText(ReadOnlySpan<char> text);

    /// <summary>Writes raw bytes to a redirected stdout (pipe or disk file).</summary>
    void WriteBytes(ReadOnlySpan<byte> bytes);

    void WriteStderrText(ReadOnlySpan<char> text);

    void FlushStdout();

    void FlushStderr();

    /// <summary>
    /// Blocking console read seam (locked by <c>M13.0</c> Q9): reads UTF-16 code units via
    /// <c>ReadConsoleW</c>. Returns the number of characters read, or <c>0</c> at end of input.
    /// </summary>
    int ReadConsoleChars(char[] buffer);

    /// <summary>
    /// Cancels a blocked <see cref="ReadConsoleChars"/> call on the reader thread during shutdown
    /// (duplicated-thread-handle <c>CancelSynchronousIo</c>).
    /// </summary>
    void CancelPendingRead();
}
