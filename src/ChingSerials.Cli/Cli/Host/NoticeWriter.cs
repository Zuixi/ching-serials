using System.Globalization;
using System.Text;
using ChingSerials.Cli.Cli.Terminal;

namespace ChingSerials.Cli.Cli.Host;

/// <summary>
/// Routes every CLI diagnostic to stderr (C8): notices are suppressed by <c>-q</c>, errors are not;
/// each line is framed by <c>CR LF</c> and dimmed with <c>ESC[2m</c> only when stderr is a console
/// whose virtual-terminal processing is active. stdout is always flushed first so a notice can never
/// interleave with device output mid-line.
/// </summary>
internal sealed class NoticeWriter
{
    private const char CarriageReturn = '\r';
    private const char LineFeed = '\n';

    private readonly IConsoleDriver _console;
    private readonly ConsoleWriteGate _gate;
    private readonly TimeProvider _timeProvider;
    private readonly bool _quiet;
    private readonly Lock _throttleLock = new();
    private readonly Dictionary<string, long> _lastWriteTimestamps = new(StringComparer.Ordinal);

    public NoticeWriter(
        IConsoleDriver console,
        ConsoleWriteGate gate,
        TimeProvider timeProvider,
        bool quiet)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _console = console;
        _gate = gate;
        _timeProvider = timeProvider;
        _quiet = quiet;
    }

    public bool IsQuiet => _quiet;

    /// <summary>Informational notice, suppressed by <c>-q</c>.</summary>
    public void WriteNotice(string message)
    {
        if (_quiet)
        {
            return;
        }

        Write(message, useDimStyle: true);
    }

    /// <summary>Error line; printed even under <c>-q</c>.</summary>
    public void WriteError(string message) => Write(message, useDimStyle: false);

    /// <summary>Non-throttled notice such as <c>logging stopped</c>; printed even under <c>-q</c>.</summary>
    public void WriteCriticalNotice(string message) => Write(message, useDimStyle: false);

    /// <summary>
    /// Writes <paramref name="message"/> at most once per <paramref name="interval"/>. Returns
    /// <c>true</c> when the message was emitted.
    /// </summary>
    public bool WriteThrottled(string key, string message, TimeSpan interval)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(message);
        if (_quiet)
        {
            return false;
        }

        var now = _timeProvider.GetTimestamp();
        var frequency = _timeProvider.TimestampFrequency;
        var minimumTicks = interval.TotalSeconds * frequency;

        lock (_throttleLock)
        {
            if (_lastWriteTimestamps.TryGetValue(key, out var last)
                && now - last < minimumTicks)
            {
                return false;
            }

            _lastWriteTimestamps[key] = now;
        }

        Write(message, useDimStyle: true);
        return true;
    }

    private void Write(string message, bool useDimStyle)
    {
        ArgumentNullException.ThrowIfNull(message);

        var builder = new StringBuilder(message.Length + 16);
        builder.Append(CarriageReturn).Append(LineFeed);

        var dim = useDimStyle
            && _console.StderrKind == ConsoleHandleKind.Console
            && _console.IsStderrVtEnabled;
        if (dim)
        {
            builder.Append("\u001b[2m").Append(message).Append("\u001b[0m");
        }
        else
        {
            builder.Append(message);
        }

        builder.Append(CarriageReturn).Append(LineFeed);

        _gate.WriteStderr(builder.ToString());
    }
}

/// <summary>
/// Serializes stdout and stderr writes so the <c>OutputPump</c>, the <c>NoticeWriter</c>, and the
/// commands never interleave, and guarantees stdout is flushed before any stderr notice.
/// </summary>
internal sealed class ConsoleWriteGate
{
    private readonly Lock _lock = new();
    private readonly IConsoleDriver _console;

    public ConsoleWriteGate(IConsoleDriver console) =>
        _console = console ?? throw new ArgumentNullException(nameof(console));

    public void WriteText(ReadOnlySpan<char> text)
    {
        lock (_lock)
        {
            _console.WriteText(text);
        }
    }

    public void WriteBytes(ReadOnlySpan<byte> bytes)
    {
        lock (_lock)
        {
            _console.WriteBytes(bytes);
        }
    }

    public void FlushStdout()
    {
        lock (_lock)
        {
            _console.FlushStdout();
        }
    }

    public void WriteStderr(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        lock (_lock)
        {
            _console.FlushStdout();
            _console.WriteStderrText(text);
            _console.FlushStderr();
        }
    }

    public void WriteStdout(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        lock (_lock)
        {
            _console.WriteText(text);
            _console.FlushStdout();
        }
    }

    internal static string Invariant(long value) => value.ToString(CultureInfo.InvariantCulture);
}
