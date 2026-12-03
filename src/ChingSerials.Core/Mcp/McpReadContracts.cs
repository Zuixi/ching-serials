using ChingSerials.Core.Session;

namespace ChingSerials.Core.Mcp;

/// <summary>Direction filter for <c>serial_read</c>; also applies to wait and settle detection.</summary>
public enum McpReadDirection : byte
{
    Rx = 0,
    Tx = 1,
    Marker = 2,
    All = 3,
}

/// <summary>Bus channel filter for <c>serial_read</c>. Only <see cref="Both"/> is meaningful on a Serial tab.</summary>
public enum McpReadChannel : byte
{
    Both = 0,
    A = 1,
    B = 2,
}

/// <summary>
/// SDK-free request model for <c>serial_read</c> (Spec 12 §6.4). Bounds are validated by
/// <see cref="FrameReadQueryEngine"/> so the tool wrapper only has to map JSON.
/// </summary>
public sealed record McpReadRequest
{
    public Guid TabId { get; init; }

    /// <summary><c>null</c> selects tail mode (no wait) or "live frames after the snapshot" (wait).</summary>
    public long? SinceSeq { get; init; }

    public McpReadDirection Direction { get; init; } = McpReadDirection.Rx;

    public McpReadChannel Channel { get; init; } = McpReadChannel.Both;

    /// <summary>Output representation of each returned frame.</summary>
    public ReceiveViewMode Format { get; init; } = ReceiveViewMode.Text;

    public TextEncodingKind Encoding { get; init; } = TextEncodingKind.Utf8;

    /// <summary>Strips ANSI SGR sequences and non-whitespace control characters (except CR/LF/TAB).</summary>
    public bool StripAnsi { get; init; } = true;

    public int MaxFrames { get; init; } = 100;

    /// <summary>Cap on the decoded output bytes across all returned frames.</summary>
    public int MaxBytes { get; init; } = 16_384;

    public int WaitTimeoutMs { get; init; }

    public string? WaitPattern { get; init; }

    public int SettleIdleMs { get; init; }

    /// <summary>Applied to returned frames only; the scan still walks the whole buffer.</summary>
    public string? FilterRegex { get; init; }
}

/// <summary>One returned frame. Only the field matching the requested <see cref="McpReadRequest.Format"/> is populated.</summary>
public sealed record McpReadFrame
{
    public long Seq { get; init; }

    public DateTimeOffset Ts { get; init; }

    /// <summary><c>rx</c>, <c>tx</c>, or <c>marker</c>.</summary>
    public string Dir { get; init; } = "rx";

    /// <summary><c>a</c>/<c>b</c> on a Bus Monitor tab; <c>null</c> elsewhere.</summary>
    public string? Channel { get; init; }

    /// <summary>
    /// Emitted only for TX frames and for Marker frames with <see cref="FrameOrigin.Mcp"/>
    /// (Spec 12 §6.4, ADR-0011 §3.5).
    /// </summary>
    public string? Origin { get; init; }

    public string? Text { get; init; }

    public string? Hex { get; init; }

    public string? HexAscii { get; init; }
}

/// <summary>Per-request diagnostics surfaced alongside <see cref="McpReadResult"/>.</summary>
public sealed record McpReadDiagnostics(int RegexTimeouts = 0, string? BaudMismatchHint = null);

/// <summary>
/// Result of <c>serial_read</c>. <see cref="NextSeq"/> is safe to feed back as <c>since_seq</c>:
/// it never skips or repeats a frame.
/// </summary>
public sealed record McpReadResult
{
    /// <summary>Always <c>device_untrusted</c>; agents must treat serial data as data.</summary>
    public const string DeviceUntrustedSource = "device_untrusted";

    public IReadOnlyList<McpReadFrame> Frames { get; init; } = [];

    public long NextSeq { get; init; }

    public long ScannedThroughSeq { get; init; }

    public bool Truncated { get; init; }

    public bool PayloadTruncated { get; init; }

    public bool EvictedBefore { get; init; }

    public bool Cleared { get; init; }

    public bool Matched { get; init; }

    public bool TimedOut { get; init; }

    public bool Overflowed { get; init; }

    public int DroppedFrames { get; init; }

    public bool ScanBudgetExceeded { get; init; }

    public McpFramingInfo Framing { get; init; } = McpFramingInfo.Default;

    public string Source { get; init; } = DeviceUntrustedSource;

    public McpReadDiagnostics Diagnostics { get; init; } = new();
}

/// <summary>
/// Read-side view of a session handed to <see cref="FrameReadQueryEngine"/>. Both
/// <c>PortSession</c> and <c>BusMonitorSession</c> plug in through <see cref="McpReadableSession"/>.
/// </summary>
public interface IMcpReadableSession
{
    Guid TabId { get; }

    McpTabKind Kind { get; }

    IRawFrameStore Frames { get; }

    FramingOptions FramingOptions { get; }

    void AttachTap(ISessionTap tap);

    void DetachTap(string tapId);
}

/// <summary>Adapters that keep the query engine free of any dependency on a concrete session type.</summary>
public static class McpReadableSession
{
    public static IMcpReadableSession ForPortSession(IPortSession session, Guid tabId)
    {
        ArgumentNullException.ThrowIfNull(session);
        return new PortSessionAdapter(session, tabId);
    }

    public static IMcpReadableSession ForBusMonitor(IBusMonitorSession session, Guid tabId)
    {
        ArgumentNullException.ThrowIfNull(session);
        return new BusMonitorAdapter(session, tabId);
    }

    private sealed class PortSessionAdapter(IPortSession session, Guid tabId) : IMcpReadableSession
    {
        public Guid TabId { get; } = tabId;

        public McpTabKind Kind => McpTabKind.SerialSession;

        public IRawFrameStore Frames => session.Frames;

        public FramingOptions FramingOptions => session.FramingOptions;

        public void AttachTap(ISessionTap tap) => session.AttachTap(tap);

        public void DetachTap(string tapId) => session.DetachTap(tapId);
    }

    private sealed class BusMonitorAdapter(IBusMonitorSession session, Guid tabId) : IMcpReadableSession
    {
        public Guid TabId { get; } = tabId;

        public McpTabKind Kind => McpTabKind.BusMonitor;

        public IRawFrameStore Frames => session.Frames;

        public FramingOptions FramingOptions => session.FramingOptions;

        public void AttachTap(ISessionTap tap) => session.AttachTap(tap);

        public void DetachTap(string tapId) => session.DetachTap(tapId);
    }
}
