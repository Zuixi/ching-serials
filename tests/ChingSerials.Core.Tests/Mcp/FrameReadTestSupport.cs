using System.Text;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Session;

namespace ChingSerials.Core.Tests.Mcp;

/// <summary>In-memory <see cref="IMcpReadableSession"/> that records taps and can emit live frames.</summary>
internal sealed class FakeReadableSession : IMcpReadableSession
{
    private readonly Lock _gate = new();
    private readonly List<ISessionTap> _taps = [];

    public FakeReadableSession(McpTabKind kind = McpTabKind.SerialSession, IRawFrameStore? frames = null)
    {
        Kind = kind;
        Frames = frames ?? new RawFrameStore();
    }

    public Guid TabId { get; } = Guid.NewGuid();

    public McpTabKind Kind { get; }

    public IRawFrameStore Frames { get; }

    public FramingOptions FramingOptions { get; init; } = new();

    public Action<ISessionTap>? OnAttach { get; set; }

    public IReadOnlyList<ISessionTap> AttachedTaps
    {
        get
        {
            lock (_gate)
            {
                return [.. _taps];
            }
        }
    }

    public void AttachTap(ISessionTap tap)
    {
        lock (_gate)
        {
            _taps.Add(tap);
        }

        OnAttach?.Invoke(tap);
    }

    public void DetachTap(string tapId)
    {
        lock (_gate)
        {
            for (var i = _taps.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_taps[i].Id, tapId, StringComparison.Ordinal))
                {
                    _taps.RemoveAt(i);
                }
            }
        }
    }

    public void Append(in DataFrame frame) => Frames.Append(in frame);

    public void Emit(in DataFrame frame)
    {
        ISessionTap[] taps;
        lock (_gate)
        {
            taps = [.. _taps];
        }

        foreach (var tap in taps)
        {
            tap.OnFrame(in frame);
        }
    }
}

internal static class FrameReadTestData
{
    public static DataFrame TextFrame(
        long sequenceId,
        FrameDirection direction,
        string text,
        byte channelId = BusChannelIds.Default,
        FrameOrigin origin = FrameOrigin.Unknown) => new(
        sequenceId,
        DateTimeOffset.UnixEpoch.AddMilliseconds(sequenceId),
        direction,
        Encoding.UTF8.GetBytes(text),
        channelId,
        origin);

    public static DataFrame BinaryFrame(
        long sequenceId,
        FrameDirection direction,
        byte[] payload,
        byte channelId = BusChannelIds.Default,
        FrameOrigin origin = FrameOrigin.Unknown) => new(
        sequenceId,
        DateTimeOffset.UnixEpoch.AddMilliseconds(sequenceId),
        direction,
        payload,
        channelId,
        origin);

    public static void SeedText(
        IRawFrameStore store,
        int count,
        Func<int, string> textFor,
        FrameDirection direction = FrameDirection.Rx)
    {
        for (var i = 1; i <= count; i++)
        {
            store.Append(TextFrame(i, direction, textFor(i)));
        }
    }
}

/// <summary>Deterministic regex CPU meter: every measurement adds a fixed number of milliseconds.</summary>
internal sealed class FakeRegexCpuMeter(long stepMilliseconds) : IRegexCpuMeter
{
    private long _elapsed;

    public long StepMilliseconds { get; } = stepMilliseconds;

    public long ElapsedMilliseconds => Interlocked.Read(ref _elapsed);

    public IDisposable Measure() => new Scope(this);

    private sealed class Scope(FakeRegexCpuMeter owner) : IDisposable
    {
        public void Dispose() => Interlocked.Add(ref owner._elapsed, owner.StepMilliseconds);
    }
}
