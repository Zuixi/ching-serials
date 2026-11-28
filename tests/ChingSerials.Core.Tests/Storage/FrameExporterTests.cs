using System.Text;
using ChingSerials.Core.Storage;
using Xunit;

namespace ChingSerials.Core.Tests.Storage;

public sealed class FrameExporterTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "ChingSerialsTests", Guid.NewGuid().ToString("N"));
    private readonly FrameExporter _exporter = new();

    public FrameExporterTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task ExportPlainTextAndTimestampedLog_StripsAnsiAndRespectsIncludeTx()
    {
        var ts = new DateTimeOffset(2026, 11, 28, 10, 15, 1, 24, TimeSpan.Zero);
        var frames = new[]
        {
            new DataFrame(1, ts, FrameDirection.Rx, Encoding.UTF8.GetBytes("\x1b[32mOK\x1b[0m")),
            new DataFrame(2, ts.AddMilliseconds(5), FrameDirection.Tx, Encoding.UTF8.GetBytes("AT")),
            new DataFrame(3, ts.AddMilliseconds(10), FrameDirection.Marker, Encoding.UTF8.GetBytes("marker:connected:COM5")),
        };

        var txtPath = Path.Combine(_tempRoot, "out.txt");
        await _exporter.ExportAsync(frames, txtPath, new ExportOptions(ExportFormat.PlainText, IncludeTx: false, StripAnsi: true));
        var txtLines = await File.ReadAllLinesAsync(txtPath);
        Assert.Equal(["OK", "marker:connected:COM5"], txtLines);

        var logPath = Path.Combine(_tempRoot, "out.log");
        await _exporter.ExportAsync(frames, logPath, new ExportOptions(ExportFormat.TimestampedLog, IncludeTx: true, StripAnsi: true));
        var logLines = await File.ReadAllLinesAsync(logPath);
        Assert.Equal(3, logLines.Length);
        Assert.Contains("[RX] OK", logLines[0], StringComparison.Ordinal);
        Assert.Contains("[TX] AT", logLines[1], StringComparison.Ordinal);
        Assert.Contains("[SYS] marker:connected:COM5", logLines[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExportCsv_ProperlyEscapesCommasQuotesAndNewlines()
    {
        var ts = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var frames = new[]
        {
            new DataFrame(1, ts, FrameDirection.Rx, Encoding.UTF8.GetBytes("a, \"b\"\nline2")),
        };

        var csvPath = Path.Combine(_tempRoot, "out.csv");
        await _exporter.ExportAsync(frames, csvPath, new ExportOptions(ExportFormat.Csv));

        var content = await File.ReadAllTextAsync(csvPath);
        Assert.StartsWith("SequenceId,Timestamp,Direction,ByteLength,Payload", content, StringComparison.Ordinal);
        Assert.Contains("\"a, \"\"b\"\"\nline2\"", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExportRawBinary_WritesExactBytesAndSkipsMarkers()
    {
        var ts = DateTimeOffset.UtcNow;
        var payload1 = new byte[] { 0x00, 0x01, 0xFE, 0xFF };
        var payload2 = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        var frames = new[]
        {
            new DataFrame(1, ts, FrameDirection.Marker, Encoding.UTF8.GetBytes("marker:connected:COM5")),
            new DataFrame(2, ts, FrameDirection.Rx, payload1),
            new DataFrame(3, ts, FrameDirection.Tx, payload2),
        };

        var binPath = Path.Combine(_tempRoot, "out.bin");
        await _exporter.ExportAsync(frames, binPath, new ExportOptions(ExportFormat.RawBinary, IncludeTx: true));
        var bytes = await File.ReadAllBytesAsync(binPath);
        Assert.Equal([0x00, 0x01, 0xFE, 0xFF, 0xDE, 0xAD, 0xBE, 0xEF], bytes);

        var rxOnlyPath = Path.Combine(_tempRoot, "rx-only.bin");
        await _exporter.ExportAsync(frames, rxOnlyPath, new ExportOptions(ExportFormat.RawBinary, IncludeTx: false));
        Assert.Equal(payload1, await File.ReadAllBytesAsync(rxOnlyPath));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
