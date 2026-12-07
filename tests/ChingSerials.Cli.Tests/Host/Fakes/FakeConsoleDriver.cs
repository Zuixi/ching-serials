using System.Text;
using System.Threading.Channels;
using ChingSerials.Cli.Cli.Terminal;

namespace ChingSerials.Cli.Tests.Host.Fakes;

/// <summary>
/// In-memory <see cref="IConsoleDriver"/> that records every write, exposes console-mode calls, and
/// feeds queued input to the blocking reader seam.
/// </summary>
internal sealed class FakeConsoleDriver : IConsoleDriver
{
    private readonly Lock _lock = new();
    private readonly StringBuilder _stdoutText = new();
    private readonly List<byte> _stdoutBytes = [];
    private readonly StringBuilder _stderrText = new();
    private readonly Channel<char[]> _input = Channel.CreateUnbounded<char[]>(
        new UnboundedChannelOptions { AllowSynchronousContinuations = false });
    private readonly ChannelWriter<char[]> _inputWriter;
    private readonly ChannelReader<char[]> _inputReader;

    private Func<ConsoleCtrlSignal, bool>? _ctrlHandler;
    private volatile bool _cancelPendingRead;
    private int _cancelPendingReadCount;

    public FakeConsoleDriver()
    {
        _inputWriter = _input.Writer;
        _inputReader = _input.Reader;
    }

    public ConsoleHandleKind StdinKind { get; set; } = ConsoleHandleKind.Console;

    public ConsoleHandleKind StdoutKind { get; set; } = ConsoleHandleKind.Console;

    public ConsoleHandleKind StderrKind { get; set; } = ConsoleHandleKind.Pipe;

    public bool IsStderrVtEnabled { get; set; }

    public bool HasMinttyHint { get; set; }

    public bool RawModeAllowed { get; set; } = true;

    public string? RawModeError { get; set; }

    public bool SawBracketedPasteRequest { get; private set; }

    public int StartupControlTarget { get; private set; }

    public bool LastEnableStdoutVt { get; private set; }

    public bool LastEnableStderrVt { get; private set; }

    public int TryEnterRawModeCount { get; private set; }

    public int EnableConsoleVtOutputCount { get; private set; }

    public int RestoreCount { get; private set; }

    private int _flushStdoutCount;
    private int _flushStderrCount;

    public int FlushStdoutCount => Volatile.Read(ref _flushStdoutCount);

    public int FlushStderrCount => Volatile.Read(ref _flushStderrCount);

    public int CancelPendingReadCount => Volatile.Read(ref _cancelPendingReadCount);

    public bool CtrlHandlerRegistered => Volatile.Read(ref _ctrlHandler) is not null;

    public string StdoutText
    {
        get
        {
            lock (_lock)
            {
                return _stdoutText.ToString();
            }
        }
    }

    public byte[] StdoutBytes
    {
        get
        {
            lock (_lock)
            {
                return [.. _stdoutBytes];
            }
        }
    }

    public string StderrText
    {
        get
        {
            lock (_lock)
            {
                return _stderrText.ToString();
            }
        }
    }

    public string StdoutAsUtf8 => Encoding.UTF8.GetString(StdoutBytes);

    public void EnqueueInput(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        _inputWriter.TryWrite(text.ToCharArray());
    }

    public void CompleteInput() => _inputWriter.TryComplete();

    public bool RaiseCtrl(ConsoleCtrlSignal signal) => _ctrlHandler?.Invoke(signal) ?? false;

    public bool TryEnterRawMode(bool enableStdoutVt, bool enableStderrVt, out string? errorMessage)
    {
        TryEnterRawModeCount++;
        LastEnableStdoutVt = enableStdoutVt;
        LastEnableStderrVt = enableStderrVt;
        if (!RawModeAllowed)
        {
            errorMessage = RawModeError ?? "virtual terminal input is unavailable";
            return false;
        }

        StartupControlTarget = Win32ConsoleDriver.SelectInteractiveControlTarget(enableStdoutVt, enableStderrVt);
        SawBracketedPasteRequest = StartupControlTarget != 0;
        errorMessage = null;
        return true;
    }

    public void EnableConsoleVtOutput() => EnableConsoleVtOutputCount++;

    public void Restore() => RestoreCount++;

    public IDisposable RegisterCtrlHandler(Func<ConsoleCtrlSignal, bool> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Volatile.Write(ref _ctrlHandler, handler);
        return new CtrlRegistration(this, handler);
    }

    public void WriteText(ReadOnlySpan<char> text)
    {
        lock (_lock)
        {
            _stdoutText.Append(text);
        }
    }

    public void WriteBytes(ReadOnlySpan<byte> bytes)
    {
        lock (_lock)
        {
            _stdoutBytes.AddRange(bytes);
        }
    }

    public void WriteStderrText(ReadOnlySpan<char> text)
    {
        lock (_lock)
        {
            _stderrText.Append(text);
        }
    }

    public void FlushStdout() => Interlocked.Increment(ref _flushStdoutCount);

    public void FlushStderr() => Interlocked.Increment(ref _flushStderrCount);

    public int ReadConsoleChars(char[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        while (true)
        {
            if (_cancelPendingRead)
            {
                return 0;
            }

            if (_inputReader.TryRead(out var chunk))
            {
                var count = Math.Min(buffer.Length, chunk.Length);
                Array.Copy(chunk, buffer, count);
                if (count < chunk.Length)
                {
                    _inputWriter.TryWrite(chunk[count..]);
                }

                return count;
            }

            if (_inputReader.Completion.IsCompleted)
            {
                return 0;
            }

            Thread.Sleep(5);
        }
    }

    public void CancelPendingRead()
    {
        Interlocked.Increment(ref _cancelPendingReadCount);
        _cancelPendingRead = true;
    }

    private void UnregisterCtrlHandler(Func<ConsoleCtrlSignal, bool> handler)
    {
        lock (_lock)
        {
            if (ReferenceEquals(Volatile.Read(ref _ctrlHandler), handler))
            {
                Volatile.Write(ref _ctrlHandler, null);
            }
        }
    }

    private sealed class CtrlRegistration(FakeConsoleDriver owner, Func<ConsoleCtrlSignal, bool> handler)
        : IDisposable
    {
        private Func<ConsoleCtrlSignal, bool>? _handler = handler;

        public void Dispose()
        {
            if (_handler is { } registered)
            {
                owner.UnregisterCtrlHandler(registered);
                _handler = null;
            }
        }
    }
}
