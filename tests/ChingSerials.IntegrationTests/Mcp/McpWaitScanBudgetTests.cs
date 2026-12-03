using System.Text;
using ChingSerials.Core;
using ChingSerials.Core.Mcp;
using Xunit;

namespace ChingSerials.IntegrationTests.Mcp;

/// <summary>
/// Acceptance group 5: wait-tap overflow and scan budgets. Both limits must surface deterministic
/// error codes instead of silently returning partial data.
/// </summary>
public sealed class McpWaitScanBudgetTests
{
    [Fact]
    public async Task WaitOverflow_WhenADataLossMarkerArrivesBeforeAMatch_FailsWithWaitOverflow()
    {
        var session = new TestReadableSession();
        var engine = new FrameReadQueryEngine();

        var readTask = engine.ReadAsync(
            session,
            new McpReadRequest
            {
                WaitTimeoutMs = 10_000,
                Direction = McpReadDirection.Rx,
                WaitPattern = "NEVER-MATCHES-THIS",
                MaxFrames = 10,
                MaxBytes = 1_024,
            });

        await WaitHelpers.UntilAsync(() => session.AttachedTapCount == 1);

        session.Emit(TestFrames.Marker(session.Frames.LatestSequenceId + 1, "marker:data_loss:7"));

        var result = await readTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.WaitOverflow, result.ErrorCode);
        Assert.Contains("overflow", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ScanBudget_WhenMoreThan2500FramesAreExamined_FailsWithScanBudgetExceeded()
    {
        var session = new TestReadableSession();
        var payload = Encoding.ASCII.GetBytes("hello");
        for (var sequence = 1; sequence <= 3_000; sequence++)
        {
            session.Frames.Append(TestFrames.Rx(sequence, payload));
        }

        var engine = new FrameReadQueryEngine();

        // Tail mode scans newest-first; a filter that matches nothing forces the engine to walk the
        // whole budget without ever returning a page.
        var result = await engine.ReadAsync(
            session,
            new McpReadRequest
            {
                Direction = McpReadDirection.Rx,
                Format = ReceiveViewMode.Text,
                MaxFrames = 100,
                MaxBytes = 16_384,
                FilterRegex = "^THIS-NEVER-MATCHES$",
            });

        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.ScanBudgetExceeded, result.ErrorCode);
    }

    [Fact]
    public async Task ForwardScan_WithSinceSeq_RespectsTheSameScanBudget()
    {
        var session = new TestReadableSession();
        for (var sequence = 1; sequence <= 3_000; sequence++)
        {
            session.Frames.Append(TestFrames.Rx(sequence, Encoding.ASCII.GetBytes("hello")));
        }

        var engine = new FrameReadQueryEngine();
        var result = await engine.ReadAsync(
            session,
            new McpReadRequest
            {
                SinceSeq = 0,
                Direction = McpReadDirection.Rx,
                MaxFrames = 100,
                MaxBytes = 16_384,
                FilterRegex = "^THIS-NEVER-MATCHES$",
            });

        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.ScanBudgetExceeded, result.ErrorCode);
    }

    [Fact]
    public async Task DataLossMarker_AfterAMatch_IsReportedAsOverflowWithoutLosingTheResult()
    {
        var session = new TestReadableSession();
        var engine = new FrameReadQueryEngine();

        var readTask = engine.ReadAsync(
            session,
            new McpReadRequest
            {
                WaitTimeoutMs = 10_000,
                Direction = McpReadDirection.Rx,
                WaitPattern = "BOOT OK",
                SettleIdleMs = 100,
                MaxFrames = 10,
                MaxBytes = 1_024,
            });

        await WaitHelpers.UntilAsync(() => session.AttachedTapCount == 1);

        var next = session.Frames.LatestSequenceId + 1;
        session.Emit(TestFrames.Rx(next, Encoding.ASCII.GetBytes("BOOT OK")));
        session.Emit(TestFrames.Marker(next + 1, "marker:data_loss:3"));

        var result = await readTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.Success);
        Assert.True(result.Value!.Matched);
        Assert.True(result.Value.Overflowed);
        Assert.True(result.Value.DroppedFrames >= 1);
    }
}
