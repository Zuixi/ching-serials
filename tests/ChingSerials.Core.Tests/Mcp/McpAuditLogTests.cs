using ChingSerials.Core.Mcp;
using Xunit;

namespace ChingSerials.Core.Tests.Mcp;

public sealed class McpAuditLogTests
{
    private static readonly string[] _newestTwo = ["op-3", "op-2"];

    [Fact]
    public void Ring_KeepsAtMostTenThousandEntries_AndReturnsNewestFirst()
    {
        var log = new McpAuditLog();

        for (var i = 0; i < McpAuditLog.Capacity + 50; i++)
        {
            log.Record(Entry($"op-{i}"));
        }

        var recent = log.GetRecent(int.MaxValue);

        Assert.Equal(McpAuditLog.Capacity, recent.Count);
        Assert.Equal("op-10049", recent[0].OperationName);
        Assert.Equal("op-50", recent[^1].OperationName);
    }

    [Fact]
    public void GetRecent_RespectsMaxCount_AndZeroReturnsEmpty()
    {
        var log = new McpAuditLog();
        log.Record(Entry("op-1"));
        log.Record(Entry("op-2"));
        log.Record(Entry("op-3"));

        var two = log.GetRecent(2);

        Assert.Equal(_newestTwo, two.Select(static e => e.OperationName).ToArray());
        Assert.Empty(log.GetRecent(0));
        Assert.Empty(log.GetRecent(-5));
    }

    [Fact]
    public void Record_RaisesChanged()
    {
        var log = new McpAuditLog();
        var changes = 0;
        log.Changed += (_, _) => changes++;

        log.Record(Entry("op-1"));
        log.Record(Entry("op-2"));

        Assert.Equal(2, changes);
    }

    [Fact]
    public void Record_IsThreadSafe()
    {
        var log = new McpAuditLog();

        Parallel.For(0, 8, worker =>
        {
            for (var i = 0; i < 500; i++)
            {
                log.Record(Entry($"w{worker}-{i}"));
            }
        });

        Assert.Equal(4_000, log.GetRecent(int.MaxValue).Count);
    }

    private static McpAuditEntry Entry(string operationName) => new(
        Timestamp: new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero),
        Transport: McpTransportKind.NamedPipe,
        ConnectionId: "conn-1",
        ClientProcessId: 1234,
        OperationName: operationName,
        TabId: null,
        Succeeded: true,
        ErrorCode: McpErrorCodes.None,
        ElapsedMs: 0,
        BytesTransferred: null);
}
