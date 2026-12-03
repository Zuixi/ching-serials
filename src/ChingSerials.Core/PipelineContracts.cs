namespace ChingSerials.Core;

public enum PayloadFormat : byte
{
    Text,
    Hex,
    Mixed,
}

public enum ReceiveViewMode : byte
{
    Text,
    Hex,
    HexAscii,
}

public enum TextEncodingKind : byte
{
    Utf8,
    Gbk,
    Gb18030,
    Ascii,
}

public enum LineEndingKind : byte
{
    None,
    Lf,
    Cr,
    CrLf,
}

public enum FramingMode : byte
{
    Auto = 0,
    IdleTimeout,
    Delimiter,
    Immediate,
}

public sealed record FramingOptions(
    FramingMode Mode = FramingMode.Auto,
    int IdleTimeoutMs = 20,
    int TextFallbackTimeoutMs = 100,
    byte DelimiterByte = (byte)'\n',
    int MaxFrameBytes = 4096);

public sealed record SendRequest(
    string RawInput,
    PayloadFormat Format,
    TextEncodingKind Encoding = TextEncodingKind.Utf8,
    LineEndingKind LineEnding = LineEndingKind.None,
    string? ChecksumProviderId = null,
    FrameOrigin Origin = FrameOrigin.User);

public readonly record struct TrafficSnapshot(
    long RxBytes,
    long TxBytes,
    long RxFrames,
    long TxFrames,
    double RxBytesPerSecond,
    double TxBytesPerSecond);
