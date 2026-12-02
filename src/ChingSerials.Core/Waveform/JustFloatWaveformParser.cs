using System.Buffers.Binary;

namespace ChingSerials.Core.Waveform;

/// <summary>
/// Deterministic VOFA+ JustFloat byte-stream parser (little-endian float32[1..16] + [0x00, 0x00, 0x80, 0x7F] tail).
/// </summary>
public sealed class JustFloatWaveformParser : IWaveformParser
{
    public const int BufferCapacityBytes = 8192;
    private const int MaxPayloadBytesPerFrame = IWaveformEngine.MaxChannels * sizeof(float);
    private const int TailLengthBytes = 4;

    private static readonly string[] _channelKeys =
    [
        "CH0", "CH1", "CH2", "CH3", "CH4", "CH5", "CH6", "CH7",
        "CH8", "CH9", "CH10", "CH11", "CH12", "CH13", "CH14", "CH15",
    ];

    private static ReadOnlySpan<byte> TailMarker => [0x00, 0x00, 0x80, 0x7F];

    private readonly byte[] _buffer = new byte[BufferCapacityBytes];
    private readonly ParsedChannelValue[] _rowScratch = new ParsedChannelValue[IWaveformEngine.MaxChannels];

    private int _bufferedCount;
    private bool _awaitingResyncTail;
    private long _rejectedNonFiniteCount;
    private long _resyncCount;

    public WaveformProtocolKind Kind => WaveformProtocolKind.JustFloat;

    public long RejectedNonFiniteCount => _rejectedNonFiniteCount;

    public long ResyncCount => _resyncCount;

    public string? LastError => null;

    public void Feed(
        ReadOnlySpan<byte> payload,
        double timestampSeconds,
        WaveformParserOptions options,
        Action<ReadOnlySpan<ParsedChannelValue>, double> emitRow)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(emitRow);

        if (payload.IsEmpty)
        {
            return;
        }

        var remaining = payload;
        while (!remaining.IsEmpty)
        {
            var freeSpace = _buffer.Length - _bufferedCount;
            if (freeSpace == 0)
            {
                RetainTailOverlapOnOverflow();
                freeSpace = _buffer.Length - _bufferedCount;
            }

            var toCopy = Math.Min(remaining.Length, freeSpace);
            remaining[..toCopy].CopyTo(_buffer.AsSpan(_bufferedCount));
            _bufferedCount += toCopy;
            remaining = remaining[toCopy..];

            ExtractFrames(timestampSeconds, emitRow);

            if (_bufferedCount == _buffer.Length)
            {
                RetainTailOverlapOnOverflow();
            }
        }
    }

    public void OnStreamDiscontinuity()
    {
        _bufferedCount = 0;
        _awaitingResyncTail = true;
    }

    public void Reset()
    {
        _bufferedCount = 0;
        _awaitingResyncTail = false;
    }

    private void ExtractFrames(
        double timestampSeconds,
        Action<ReadOnlySpan<ParsedChannelValue>, double> emitRow)
    {
        while (_bufferedCount >= TailLengthBytes)
        {
            var tailPos = _buffer.AsSpan(0, _bufferedCount).IndexOf(TailMarker);
            if (tailPos < 0)
            {
                break;
            }

            var consumeBytes = tailPos + TailLengthBytes;

            if (_awaitingResyncTail)
            {
                ConsumeHead(consumeBytes);
                _awaitingResyncTail = false;
                _resyncCount++;
                continue;
            }

            if (tailPos >= sizeof(float)
                && tailPos <= MaxPayloadBytesPerFrame
                && (tailPos & 3) == 0)
            {
                var channelCount = tailPos / sizeof(float);
                var allFinite = true;

                for (var i = 0; i < channelCount; i++)
                {
                    var sample = BinaryPrimitives.ReadSingleLittleEndian(_buffer.AsSpan(i * sizeof(float), sizeof(float)));
                    if (!float.IsFinite(sample))
                    {
                        allFinite = false;
                        break;
                    }

                    _rowScratch[i] = new ParsedChannelValue(_channelKeys[i], sample);
                }

                ConsumeHead(consumeBytes);

                if (!allFinite)
                {
                    _rejectedNonFiniteCount++;
                    continue;
                }

                emitRow(_rowScratch.AsSpan(0, channelCount), timestampSeconds);
            }
            else
            {
                ConsumeHead(consumeBytes);
                _resyncCount++;
            }
        }
    }

    private void ConsumeHead(int count)
    {
        var remaining = _bufferedCount - count;
        if (remaining > 0)
        {
            Buffer.BlockCopy(_buffer, count, _buffer, 0, remaining);
        }

        _bufferedCount = remaining;
    }

    private void RetainTailOverlapOnOverflow()
    {
        const int OverlapBytes = TailLengthBytes - 1;
        if (_bufferedCount > OverlapBytes)
        {
            Buffer.BlockCopy(_buffer, _bufferedCount - OverlapBytes, _buffer, 0, OverlapBytes);
            _bufferedCount = OverlapBytes;
        }

        // Bytes were dropped mid-stream; arm resync so the retained overlap + next bytes
        // cannot accidentally align on 4 bytes and emit a phantom garbage frame.
        _awaitingResyncTail = true;
        _resyncCount++;
    }
}
