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

    [Fact]
    public async Task ExportDualChannelAliases_RendersChannelLabelsInLogAndCsv()
    {
        var ts = new DateTimeOffset(2026, 12, 2, 9, 30, 0, TimeSpan.Zero);
        var frames = new[]
        {
            new DataFrame(1, ts, FrameDirection.Rx, Encoding.UTF8.GetBytes("host-request"), BusChannelIds.ChannelA),
            new DataFrame(2, ts.AddMilliseconds(3), FrameDirection.Rx, Encoding.UTF8.GetBytes("mcu-reply"), BusChannelIds.ChannelB),
            new DataFrame(3, ts.AddMilliseconds(4), FrameDirection.Marker, Encoding.UTF8.GetBytes("marker:device_removed:COM5"), BusChannelIds.ChannelA),
        };

        var options = new ExportOptions(
            ExportFormat.TimestampedLog,
            ChannelAAlias: "Host",
            ChannelBAlias: "MCU");
        var logPath = Path.Combine(_tempRoot, "bus.log");
        await _exporter.ExportAsync(frames, logPath, options);

        var logLines = await File.ReadAllLinesAsync(logPath);
        Assert.Contains("[RX] [Host] host-request", logLines[0], StringComparison.Ordinal);
        Assert.Contains("[RX] [MCU] mcu-reply", logLines[1], StringComparison.Ordinal);
        Assert.Contains("[SYS] [Host] marker:device_removed:COM5", logLines[2], StringComparison.Ordinal);

        var csvPath = Path.Combine(_tempRoot, "bus.csv");
        await _exporter.ExportAsync(frames, csvPath, options with { Format = ExportFormat.Csv });

        var csvLines = await File.ReadAllLinesAsync(csvPath);
        Assert.Equal("SequenceId,Timestamp,Direction,Channel,ByteLength,Payload", csvLines[0]);
        Assert.StartsWith("1,", csvLines[1], StringComparison.Ordinal);
        Assert.Contains(",RX,Host,12,host-request", csvLines[1], StringComparison.Ordinal);
        Assert.Contains(",RX,MCU,9,mcu-reply", csvLines[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExportRawBinaryWithDualChannelAliases_ThrowsArgumentException()
    {
        var frames = new[]
        {
            new DataFrame(1, DateTimeOffset.UtcNow, FrameDirection.Rx, new byte[] { 0x01 }, BusChannelIds.ChannelA),
        };
        var binPath = Path.Combine(_tempRoot, "bus.bin");

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            _exporter.ExportAsync(
                frames,
                binPath,
                new ExportOptions(ExportFormat.RawBinary, ChannelAAlias: "Host", ChannelBAlias: "MCU")));

        Assert.Equal("options", ex.ParamName);
        Assert.False(File.Exists(binPath));
    }

    [Fact]
    public async Task ExportNormalizesAliasesAndFallsBackForMissingChannel()
    {
        var ts = new DateTimeOffset(2026, 12, 2, 9, 30, 0, TimeSpan.Zero);
        var frames = new[]
        {
            new DataFrame(1, ts, FrameDirection.Rx, Encoding.UTF8.GetBytes("host-request"), BusChannelIds.ChannelA),
            new DataFrame(2, ts.AddMilliseconds(1), FrameDirection.Rx, Encoding.UTF8.GetBytes("mcu-reply"), BusChannelIds.ChannelB),
        };

        var logPath = Path.Combine(_tempRoot, "normalized.log");
        await _exporter.ExportAsync(
            frames,
            logPath,
            new ExportOptions(ExportFormat.TimestampedLog, ChannelAAlias: "  Host  ", ChannelBAlias: "   "));

        var logLines = await File.ReadAllLinesAsync(logPath);
        Assert.Contains("[RX] [Host] host-request", logLines[0], StringComparison.Ordinal);
        Assert.Contains("[RX] [CH-B] mcu-reply", logLines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task FrameOriginIsNotPersisted_ExportBytesAreIdentical()
    {
        var ts = new DateTimeOffset(2026, 12, 3, 8, 0, 0, TimeSpan.Zero);
        var baseline = new[]
        {
            new DataFrame(1, ts, FrameDirection.Rx, Encoding.UTF8.GetBytes("hello")),
            new DataFrame(2, ts.AddMilliseconds(1), FrameDirection.Tx, Encoding.UTF8.GetBytes("AT")),
            new DataFrame(3, ts.AddMilliseconds(2), FrameDirection.Marker, Encoding.UTF8.GetBytes("marker:agent_note:flash started")),
        };
        var withOrigin = new[]
        {
            baseline[0] with { Origin = FrameOrigin.Unknown },
            baseline[1] with { Origin = FrameOrigin.Mcp },
            baseline[2] with { Origin = FrameOrigin.Automation },
        };

        foreach (var format in new[]
                 {
                     ExportFormat.PlainText,
                     ExportFormat.TimestampedLog,
                     ExportFormat.Csv,
                     ExportFormat.RawBinary,
                 })
        {
            var legacyPath = Path.Combine(_tempRoot, $"z6-legacy-{format}.dat");
            var originPath = Path.Combine(_tempRoot, $"z6-origin-{format}.dat");

            await _exporter.ExportAsync(baseline, legacyPath, new ExportOptions(format));
            await _exporter.ExportAsync(withOrigin, originPath, new ExportOptions(format));

            Assert.Equal(
                await File.ReadAllBytesAsync(legacyPath),
                await File.ReadAllBytesAsync(originPath));
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
