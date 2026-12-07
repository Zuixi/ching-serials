using System.Buffers;
using ChingSerials.Cli.Cli.Args;
using ChingSerials.Cli.Cli.Terminal;
using ChingSerials.Cli.Cli.Text;
using ChingSerials.Core;

namespace ChingSerials.Cli.Cli.Host;

/// <summary>
/// A coalescing wake-up primitive: <see cref="Set"/> bumps a version and releases waiters.
/// Consumers capture <see cref="Version"/> before checking their source of truth and then wait for
/// a change, so a signal raised between the check and the wait is never lost.
/// </summary>
internal sealed class CoalescedSignal
{
    private readonly Lock _lock = new();
    private long _version;
    private TaskCompletionSource _source = CreateSource();

    public long Version
    {
        get
        {
            lock (_lock)
            {
                return _version;
            }
        }
    }

    public void Set()
    {
        TaskCompletionSource previous;
        lock (_lock)
        {
            _version++;
            previous = _source;
            _source = CreateSource();
        }

        previous.TrySetResult();
    }

    public async Task WaitForChangeAsync(long observedVersion, CancellationToken ct)
    {
        while (true)
        {
            Task pending;
            lock (_lock)
            {
                if (_version != observedVersion)
                {
                    return;
                }

                pending = _source.Task;
            }

            await pending.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private static TaskCompletionSource CreateSource() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>
/// The sole device-output writer (Spec 13 §4/§6.4). Coalesces RX chunks per wake, reports exact
/// local drops and upstream overruns, resets the decoder/sanitizer on loss, drives the 2 s idle
/// flush, routes <c>--echo</c>, and emits the C5 terminal reset on console exit.
/// </summary>
internal sealed class OutputPump : IAsyncDisposable
{
    /// <summary>
    /// Cursor-invariant base terminal reset (Spec 13 §1.1 C5): resets SGR attributes, shows the
    /// cursor, re-enables autowrap, disables bracketed paste, disables stale focus reporting
    /// (<c>CSI ?1004l</c>), and turns off xterm/X10/UTF-8/SGR/urxvt/pixel mouse tracking. None of
    /// these sequences move the cursor.
    /// </summary>
    public const string TerminalResetSequence =
        "\u001b[0m\u001b[?25h\u001b[?7h\u001b[?2004l\u001b[?1004l"
        + "\u001b[?9l\u001b[?1000l\u001b[?1002l\u001b[?1003l\u001b[?1005l\u001b[?1006l\u001b[?1015l\u001b[?1016l";

    /// <summary>
    /// Cursor-preserving scroll-region reset (<c>DECSC</c> + <c>DECSTBM</c> + <c>DECRC</c>)
    /// prepended before <see cref="TerminalResetSequence"/> only when device output actually set
    /// scrolling margins. Placing <see cref="TerminalResetSequence"/> after <c>ESC 8</c> ensures
    /// SGR and autowrap resets are not undone by <c>DECRC</c>.
    /// </summary>
    public const string ScrollRegionResetPrefix = "\u001b7\u001b[r\u001b8";

    /// <summary>Leaves the <c>?1049h</c> alternate screen and restores the saved main-screen cursor.</summary>
    public const string AltScreen1049ExitPrefix = "\u001b[?1049l";

    /// <summary>Leaves a <c>?1047h</c>/<c>?47h</c> alternate screen without invoking <c>DECRC</c>.</summary>
    public const string AltScreen1047ExitPrefix = "\u001b[?1047l\u001b[?47l";

    /// <summary>Resets cursor shape (<c>DECSCUSR</c>) when a <c>--vt raw</c> device modified it.</summary>
    public const string CursorStyleResetSuffix = "\u001b[0 q";

    /// <summary>Complete console reset emitted when scrolling margins were modified on the main screen.</summary>
    public const string TerminalResetWithScrollRegionSequence =
        ScrollRegionResetPrefix + TerminalResetSequence;

    private static readonly TimeSpan _idleFlushDelay = TimeSpan.FromSeconds(2);

    private readonly ConsoleWriteGate _gate;
    private readonly CliRxTap _tap;
    private readonly NoticeWriter _notices;
    private readonly TimeProvider _timeProvider;
    private readonly RxTranscoder _transcoder;
    private readonly VtStreamFilter _filter;
    private readonly RawVtStateTracker? _rawTracker;
    private readonly HexDumpFormatter _hexFormatter;
    private readonly VtPolicy _policy;
    private readonly TextEncodingKind _encoding;
    private readonly bool _hexMode;
    private readonly bool _stdoutIsConsole;
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _localEchoes = new();
    private readonly CoalescedSignal _wake = new();
    private readonly CancellationTokenSource _pumpCts = new();
    private readonly Lock _decodeLock = new();

    private Task? _pumpTask;
    private ITimer? _idleTimer;
    private long _expectedSeq;
    private long _lastEndByteOffset;
    private long _lastReportedUpstreamLoss;
    private long _totalRxBytes;
    private long _lastRxTimestampUtcTicks;
    private int _draining;

    public OutputPump(
        IConsoleDriver console,
        ConsoleWriteGate gate,
        CliRxTap tap,
        NoticeWriter notices,
        VtPolicy policy,
        TextEncodingKind encoding,
        bool hexMode,
        bool stdoutIsConsole,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(tap);
        ArgumentNullException.ThrowIfNull(notices);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _gate = gate;
        _tap = tap;
        _notices = notices;
        _policy = policy;
        _encoding = encoding;
        _hexMode = hexMode;
        _stdoutIsConsole = stdoutIsConsole;
        _timeProvider = timeProvider;
        _transcoder = new RxTranscoder(encoding);
        _hexFormatter = new HexDumpFormatter();
        _filter = new VtStreamFilter(
            policy,
            timeProvider,
            message => _notices.WriteThrottled(
                "vt-rate-limit",
                CliMessages.Notice(message),
                TimeSpan.FromSeconds(1)));
        _rawTracker = stdoutIsConsole && !hexMode && policy == VtPolicy.Raw
            ? new RawVtStateTracker()
            : null;
    }

    /// <summary>Total device bytes written to stdout (used by the 3 s USB DTR hint).</summary>
    public long TotalRxBytes => Interlocked.Read(ref _totalRxBytes);

    /// <summary>
    /// <c>true</c> while a <c>--vt raw</c> device has <c>CSI ?2004h</c> enabled on console output,
    /// allowing <c>InputRouter</c> to forward bracketed-paste delimiters verbatim to remote TUIs.
    /// </summary>
    public bool DeviceBracketedPasteActive => _rawTracker?.DeviceBracketedPasteActive ?? false;

    /// <summary>UTC time of the last processed RX chunk, or <c>default</c> when none arrived yet.</summary>
    public DateTimeOffset LastRxTimestampUtc
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastRxTimestampUtcTicks);
            return ticks == 0 ? default : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    public void Start()
    {
        _pumpTask = Task.Run(() => RunAsync(_pumpCts.Token));
        _idleTimer = _timeProvider.CreateTimer(
            OnIdleTimer,
            null,
            _idleFlushDelay,
            _idleFlushDelay);
    }

    /// <summary>Queues a local echo line for interactive <c>--echo</c> (never called in stream/hex mode).</summary>
    public void EnqueueLocalEcho(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (Volatile.Read(ref _draining) != 0)
        {
            return;
        }

        _localEchoes.Enqueue(text);
        _wake.Set();
    }

    /// <summary>Signals the pump that an upstream drop marker was recorded (TAP calls this).</summary>
    public void SignalUpstreamLoss() => _wake.Set();

    /// <summary>
    /// Bounded final drain (L10): drains already-queued RX up to <paramref name="maxDrain"/>, flushes
    /// any partial hex line and decoder state, flushes stdout, then emits the C5 reset on a console
    /// under every <c>--vt</c> policy. Pipes and disk files never receive the reset bytes.
    /// </summary>
    public async Task DrainAndResetAsync(TimeSpan maxDrain)
    {
        Volatile.Write(ref _draining, 1);
        _idleTimer?.Dispose();
        _idleTimer = null;

        var task = _pumpTask;
        if (task is not null)
        {
            try
            {
                await task.WaitAsync(maxDrain).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _pumpCts.Cancel();
                try
                {
                    await task.WaitAsync(TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // Bounded teardown never blocks exit.
                }
            }
            catch (OperationCanceledException)
            {
                // Expected when the session shutdown cancelled the loop.
            }
        }

        string? resetSequence = null;
        lock (_decodeLock)
        {
            if (_hexMode)
            {
                var writer = new ArrayBufferWriter<char>(64);
                _hexFormatter.FlushLine(writer);
                WriteChars(writer.WrittenSpan);
            }
            else if (!RxTranscoder.IsRawBytePassthrough(_policy, _encoding, _stdoutIsConsole))
            {
                var writer = new ArrayBufferWriter<char>(16);
                _transcoder.FlushIdle(writer);
                EmitFiltered(writer.WrittenSpan);
            }

            if (_stdoutIsConsole)
            {
                resetSequence = BuildResetSequence();
            }
        }

        _gate.FlushStdout();
        if (resetSequence is not null)
        {
            _gate.WriteText(resetSequence);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _idleTimer?.Dispose();
        _pumpCts.Cancel();
        if (_pumpTask is not null)
        {
            try
            {
                await _pumpTask.WaitAsync(TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Best effort.
            }
            catch (OperationCanceledException)
            {
                // Expected.
            }
        }

        if (_pumpTask is null || _pumpTask.IsCompleted)
        {
            _pumpCts.Dispose();
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var version = _wake.Version;
                var worked = false;

                while (_localEchoes.TryDequeue(out var echo))
                {
                    WriteLocalEcho(echo);
                    worked = true;
                }

                if (ReportUpstreamLoss())
                {
                    worked = true;
                }

                while (_tap.Reader.TryRead(out var item))
                {
                    if (ReportUpstreamLoss())
                    {
                        worked = true;
                    }

                    ProcessItem(item);
                    worked = true;
                }

                if (ReportUpstreamLoss())
                {
                    worked = true;
                }

                if (worked)
                {
                    continue;
                }

                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var readTask = _tap.Reader.WaitToReadAsync(waitCts.Token).AsTask();
                var lossTask = _wake.WaitForChangeAsync(version, waitCts.Token);
                var completed = await Task.WhenAny(readTask, lossTask).ConfigureAwait(false);

                if (completed == readTask)
                {
                    var more = true;
                    try
                    {
                        more = await readTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        more = true;
                    }

                    waitCts.Cancel();
                    await ObserveAsync(lossTask).ConfigureAwait(false);

                    if (!more)
                    {
                        break;
                    }
                }
                else
                {
                    waitCts.Cancel();
                    await ObserveAsync(readTask).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }
        finally
        {
            // Drain anything already buffered and report a final upstream loss.
            while (_tap.Reader.TryRead(out var item))
            {
                ProcessItem(item);
            }

            ReportUpstreamLoss();
        }
    }

    private void ProcessItem(in RxItem item)
    {
        var now = _timeProvider.GetUtcNow();
        Interlocked.Exchange(ref _lastRxTimestampUtcTicks, now.UtcTicks);
        Interlocked.Add(ref _totalRxBytes, item.Payload.Length);

        var reportedLoss = false;
        if (item.ChunkSeq != _expectedSeq)
        {
            var dropped = item.EndByteOffset - item.Payload.Length - _lastEndByteOffset;
            if (dropped > 0)
            {
                ResetDecoderState();
                _notices.WriteNotice(CliMessages.OutputDropped(dropped));
                reportedLoss = true;
            }
        }

        _expectedSeq = item.ChunkSeq + 1;
        _lastEndByteOffset = item.EndByteOffset;

        if (reportedLoss)
        {
            // The notice must precede the post-gap chunk; resetting again after the notice keeps the
            // decoder/sanitizer at Ground regardless of what the notice path touched.
            ResetDecoderState();
        }

        lock (_decodeLock)
        {
            if (_hexMode)
            {
                var writer = new ArrayBufferWriter<char>(item.Payload.Length * 3 + 4);
                _hexFormatter.Write(item.Payload.Span, writer);
                WriteChars(writer.WrittenSpan);
            }
            else if (RxTranscoder.IsRawBytePassthrough(_policy, _encoding, _stdoutIsConsole))
            {
                _gate.WriteBytes(item.Payload.Span);
            }
            else
            {
                var chars = new ArrayBufferWriter<char>((item.Payload.Length * 2) + 8);
                _transcoder.Decode(item.Payload.Span, chars);
                EmitFiltered(chars.WrittenSpan);
            }
        }
    }

    private bool ReportUpstreamLoss()
    {
        var total = _tap.UpstreamLossTotal;
        if (total <= _lastReportedUpstreamLoss)
        {
            return false;
        }

        var delta = total - _lastReportedUpstreamLoss;
        _lastReportedUpstreamLoss = total;
        ResetDecoderState();
        _notices.WriteNotice(CliMessages.RxOverrun(delta));
        return true;
    }

    private void ResetDecoderState()
    {
        lock (_decodeLock)
        {
            _transcoder.Reset();
            _filter.Reset();
            _rawTracker?.ResetParser();
        }
    }

    private void EmitFiltered(ReadOnlySpan<char> chars)
    {
        if (chars.IsEmpty)
        {
            return;
        }

        if (_rawTracker is not null)
        {
            _rawTracker.Observe(chars);
            WriteChars(chars);
            return;
        }

        var filtered = new ArrayBufferWriter<char>(chars.Length + 8);
        _filter.Write(chars, filtered);
        WriteChars(filtered.WrittenSpan);
    }

    private string BuildResetSequence()
    {
        if (_hexMode)
        {
            return TerminalResetSequence;
        }

        if (_rawTracker is null)
        {
            return _filter.SawScrollRegion
                ? TerminalResetWithScrollRegionSequence
                : TerminalResetSequence;
        }

        var hasAlt = _rawTracker.AltScreen != RawAltScreenMode.None;
        var hasScroll = _rawTracker.SawScrollRegion;
        var hasCursorStyle = _rawTracker.SawCursorStyle;
        if (!hasAlt && !hasScroll && !hasCursorStyle)
        {
            return TerminalResetSequence;
        }

        var builder = new System.Text.StringBuilder(TerminalResetSequence.Length + 32);
        if (_rawTracker.AltScreen == RawAltScreenMode.Mode1049)
        {
            builder.Append(AltScreen1049ExitPrefix);
        }
        else if (_rawTracker.AltScreen == RawAltScreenMode.Mode1047Or47)
        {
            builder.Append(AltScreen1047ExitPrefix);
        }

        if (hasScroll)
        {
            builder.Append(ScrollRegionResetPrefix);
        }

        builder.Append(TerminalResetSequence);

        if (hasCursorStyle)
        {
            builder.Append(CursorStyleResetSuffix);
        }

        return builder.ToString();
    }

    private void WriteChars(ReadOnlySpan<char> chars)
    {
        if (chars.IsEmpty)
        {
            return;
        }

        if (_stdoutIsConsole)
        {
            _gate.WriteText(chars);
        }
        else
        {
            _gate.WriteBytes(RxTranscoder.EncodeUtf8(chars));
        }
    }

    private void WriteLocalEcho(string text)
    {
        if (text.Length == 0)
        {
            return;
        }

        var translated = new System.Text.StringBuilder(text.Length + 8);
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            switch (character)
            {
                case '\r':
                    translated.Append("\r\n");
                    if (index + 1 < text.Length && text[index + 1] == '\n')
                    {
                        index++;
                    }

                    break;

                case '\n':
                    translated.Append("\r\n");
                    break;

                default:
                    translated.Append(character);
                    break;
            }
        }

        lock (_decodeLock)
        {
            WriteChars(translated.ToString());
        }
    }

    private void OnIdleTimer(object? state)
    {
        if (Volatile.Read(ref _draining) != 0 || _hexMode)
        {
            return;
        }

        var lastTicks = Interlocked.Read(ref _lastRxTimestampUtcTicks);
        if (lastTicks == 0)
        {
            return;
        }

        var last = new DateTimeOffset(lastTicks, TimeSpan.Zero);
        if (_timeProvider.GetUtcNow() - last < _idleFlushDelay)
        {
            return;
        }

        if (RxTranscoder.IsRawBytePassthrough(_policy, _encoding, _stdoutIsConsole))
        {
            return;
        }

        lock (_decodeLock)
        {
            var writer = new ArrayBufferWriter<char>(16);
            _transcoder.FlushIdle(writer);
            EmitFiltered(writer.WrittenSpan);
        }
    }

    private static async Task ObserveAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected for the losing waiter.
        }
    }
}
