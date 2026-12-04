using System.Globalization;
using System.Text;
using System.Threading.Channels;
using ChingSerials.Core;
using ChingSerials.Core.Session;

namespace ChingSerials.Cli.Cli.Host;

/// <summary>One RX chunk in arrival order, with its exact end offset for local drop accounting.</summary>
internal readonly record struct RxItem(long ChunkSeq, long EndByteOffset, ReadOnlyMemory<byte> Payload);

/// <summary>
/// CLI RX tap (Spec 13 §4/§6.4). <c>OnFrame</c> is <c>O(1)</c> and copies nothing: RX payloads are
/// forwarded by reference into a bounded channel. Marker and TX frames are delivered synchronously
/// on <c>ConnectAsync</c>/<c>DisconnectAsync</c>/<c>SendRawAsync</c> caller threads, so the
/// monotonic <c>(ChunkSeq, EndByteOffset)</c> pair is guarded by a short lock. Upstream
/// <c>marker:data_loss:&lt;n&gt;</c> bytes are accumulated in a separate <see cref="Interlocked"/>
/// counter plus a coalesced wake signal, never in a droppable data slot (R3-21).
/// </summary>
internal sealed class CliRxTap : ISessionTap
{
    public const string TapId = "cli-rx";
    public const int Capacity = 1_024;

    private const string DataLossPrefix = "marker:data_loss:";

    private static readonly byte[] _dataLossPrefixBytes = Encoding.UTF8.GetBytes(DataLossPrefix);

    private readonly Channel<RxItem> _channel;
    private readonly Lock _sequenceLock = new();
    private readonly Action _wake;

    private long _chunkSeq;
    private long _endByteOffset;
    private long _upstreamLossTotal;

    public CliRxTap(Action wake)
    {
        ArgumentNullException.ThrowIfNull(wake);
        _wake = wake;
        _channel = Channel.CreateBounded<RxItem>(new BoundedChannelOptions(Capacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
    }

    public string Id => TapId;

    public bool IsEnabled { get; set; } = true;

    public ChannelReader<RxItem> Reader => _channel.Reader;

    /// <summary>Total bytes the Core pipeline reported lost upstream via <c>marker:data_loss</c>.</summary>
    public long UpstreamLossTotal => Interlocked.Read(ref _upstreamLossTotal);

    public void OnFrame(in DataFrame frame)
    {
        if (!IsEnabled)
        {
            return;
        }

        if (frame.Direction == FrameDirection.Rx)
        {
            PushRx(frame.Payload);
            return;
        }

        if (frame.Direction == FrameDirection.Marker && IsDataLossMarker(frame.Payload.Span))
        {
            var count = ParseLossCount(frame.Payload.Span);
            Interlocked.Add(ref _upstreamLossTotal, count);
            _wake();
        }
    }

    /// <summary>Completes the channel so the <c>OutputPump</c> drains remaining items and exits.</summary>
    public void Complete() => _channel.Writer.TryComplete();

    private void PushRx(ReadOnlyMemory<byte> payload)
    {
        RxItem item;
        lock (_sequenceLock)
        {
            _chunkSeq++;
            _endByteOffset += payload.Length;
            item = new RxItem(_chunkSeq, _endByteOffset, payload);
        }

        _channel.Writer.TryWrite(item);
    }

    private static bool IsDataLossMarker(ReadOnlySpan<byte> payload) =>
        payload.Length >= _dataLossPrefixBytes.Length
        && payload[.._dataLossPrefixBytes.Length].SequenceEqual(_dataLossPrefixBytes);

    private static long ParseLossCount(ReadOnlySpan<byte> payload)
    {
        var digits = payload[_dataLossPrefixBytes.Length..];
        if (digits.IsEmpty)
        {
            return 1;
        }

        var text = Encoding.ASCII.GetString(digits);
        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) && count > 0
            ? count
            : 1;
    }
}
