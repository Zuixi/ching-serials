using System.Buffers;
using System.Globalization;
using System.Text;

namespace ChingSerials.Core.Waveform;

/// <summary>
/// Exports multi-channel waveform snapshots as an RFC 4180 wide CSV via K-way merge over SampleSequenceId.
/// </summary>
internal static class WaveformCsvExporter
{
    private static readonly SearchValues<char> _csvSpecialChars = SearchValues.Create(",\"\r\n");

    public static async Task ExportAsync(
        string filePath,
        IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<WaveformSamplePoint>> snapshots,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        await using var stream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.Read, 65536, useAsync: true);
        await using var writer = new StreamWriter(stream, utf8NoBom);

        var headerLine = new StringBuilder("SampleSequenceId,TimestampSeconds");
        for (var i = 0; i < headers.Count; i++)
        {
            headerLine.Append(',');
            AppendCsvField(headerLine, headers[i]);
        }

        await writer.WriteLineAsync(headerLine.ToString().AsMemory(), ct);

        if (snapshots.Count == 0)
        {
            await writer.FlushAsync(ct);
            return;
        }

        var cursors = new int[snapshots.Count];
        var rowBuilder = new StringBuilder(128);

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var minSeq = long.MaxValue;
            var rowTimestamp = 0.0;
            for (var i = 0; i < snapshots.Count; i++)
            {
                if (cursors[i] < snapshots[i].Count)
                {
                    var sample = snapshots[i][cursors[i]];
                    if (sample.SampleSequenceId < minSeq)
                    {
                        minSeq = sample.SampleSequenceId;
                        rowTimestamp = sample.TimestampSeconds;
                    }
                }
            }

            if (minSeq == long.MaxValue)
            {
                break;
            }

            rowBuilder.Clear();
            rowBuilder.Append(minSeq.ToString(CultureInfo.InvariantCulture));
            rowBuilder.Append(',');
            rowBuilder.Append(rowTimestamp.ToString("R", CultureInfo.InvariantCulture));

            for (var i = 0; i < snapshots.Count; i++)
            {
                rowBuilder.Append(',');
                if (cursors[i] < snapshots[i].Count && snapshots[i][cursors[i]].SampleSequenceId == minSeq)
                {
                    rowBuilder.Append(snapshots[i][cursors[i]].Value.ToString("R", CultureInfo.InvariantCulture));
                    cursors[i]++;
                }
            }

            await writer.WriteLineAsync(rowBuilder.ToString().AsMemory(), ct);
        }

        await writer.FlushAsync(ct);
    }

    private static void AppendCsvField(StringBuilder sb, string value)
    {
        if (value.AsSpan().IndexOfAny(_csvSpecialChars) < 0)
        {
            sb.Append(value);
            return;
        }

        sb.Append('"');
        sb.Append(value.Replace("\"", "\"\"", StringComparison.Ordinal));
        sb.Append('"');
    }
}
