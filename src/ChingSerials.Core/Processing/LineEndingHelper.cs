namespace ChingSerials.Core.Processing;

public static class LineEndingHelper
{
    private static readonly byte[] _lf = [(byte)'\n'];
    private static readonly byte[] _cr = [(byte)'\r'];
    private static readonly byte[] _crlf = [(byte)'\r', (byte)'\n'];

    public static ReadOnlyMemory<byte> GetBytes(LineEndingKind kind) =>
        kind switch
        {
            LineEndingKind.None => ReadOnlyMemory<byte>.Empty,
            LineEndingKind.Lf => _lf,
            LineEndingKind.Cr => _cr,
            LineEndingKind.CrLf => _crlf,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), $"Unsupported line ending: {kind}."),
        };

    public static byte[] Append(ReadOnlySpan<byte> payload, LineEndingKind kind)
    {
        var suffix = GetBytes(kind).Span;
        if (suffix.IsEmpty)
        {
            return payload.ToArray();
        }

        var combined = new byte[payload.Length + suffix.Length];
        payload.CopyTo(combined);
        suffix.CopyTo(combined.AsSpan(payload.Length));
        return combined;
    }
}
