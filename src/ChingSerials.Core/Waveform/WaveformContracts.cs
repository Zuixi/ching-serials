using ChingSerials.Core.Session;

namespace ChingSerials.Core.Waveform;

public enum WaveformProtocolKind : byte
{
    CsvFireWater = 0,
    KeyValueRegex = 1,
    JustFloat = 2,
}

public enum WaveformYScaleMode : byte
{
    IndependentPerChannel = 0,
    SharedAxis = 1,
    LockedManual = 2,
}

public enum WaveformXAxisMode : byte
{
    TimeSeconds = 0,
    SampleIndex = 1,
}

public sealed record WaveformParserOptions(
    WaveformProtocolKind Protocol = WaveformProtocolKind.KeyValueRegex,
    TextEncodingKind TextEncoding = TextEncodingKind.Utf8,
    string? CsvPrefixFilter = null,
    string? CustomRegexPattern = null,
    byte SourceChannelFilter = 0);

public readonly record struct WaveformSamplePoint(
    long SampleSequenceId,
    double TimestampSeconds,
    double Value);

public readonly record struct ParsedChannelValue(
    string ChannelKey,
    double Value);

public interface IWaveformParser
{
    WaveformProtocolKind Kind { get; }

    long RejectedNonFiniteCount { get; }

    long ResyncCount { get; }

    string? LastError { get; }

    void Feed(
        ReadOnlySpan<byte> payload,
        double timestampSeconds,
        WaveformParserOptions options,
        Action<ReadOnlySpan<ParsedChannelValue>, double> emitRow);

    void OnStreamDiscontinuity();

    void Reset();
}

public sealed record WaveformChannelInfo(
    int Index,
    string Key,
    string DisplayName,
    long LatestSampleSequenceId,
    double LatestValue,
    double MinValue,
    double MaxValue,
    int BufferedCount);

public readonly record struct WaveformEngineStatus(
    bool IsActive,
    WaveformProtocolKind ActiveProtocol,
    int ChannelCount,
    long TotalRowsParsed,
    long RejectedNonFiniteCount,
    long ResyncCount,
    long DroppedFramesCount,
    string? LastParserError = null);

public interface IWaveformEngine : ISessionTap, IAsyncDisposable
{
    const int MaxChannels = 16;
    const int MinCapacityPerChannel = 1_000;
    const int MaxCapacityPerChannel = 100_000;
    const int DefaultCapacityPerChannel = 10_000;

    WaveformEngineStatus Status { get; }

    WaveformParserOptions Options { get; }

    int CapacityPerChannel { get; }

    event EventHandler<WaveformEngineStatus>? StatusChanged;

    event EventHandler? ChannelsChanged;

    void Configure(WaveformParserOptions options);

    void SetCapacity(int samplesPerChannel);

    bool RenameChannel(int channelIndex, string displayName);

    IReadOnlyList<WaveformChannelInfo> GetChannels();

    int CopyOrderedWindow(int channelIndex, Span<double> xs, Span<double> ys, out long latestSampleSeq);

    int CopyOrderedWindow(
        int channelIndex,
        Span<double> xs,
        Span<double> ys,
        WaveformXAxisMode xAxisMode,
        out long latestSampleSeq);

    IReadOnlyList<WaveformSamplePoint> SnapshotChannel(int channelIndex);

    Task ExportCsvAsync(string filePath, CancellationToken ct = default);

    void Clear();
}
