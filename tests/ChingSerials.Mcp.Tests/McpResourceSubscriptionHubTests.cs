using ChingSerials.Mcp.Protocol;
using ChingSerials.Mcp.Tests.Support;
using Xunit;

namespace ChingSerials.Mcp.Tests;

public sealed class McpResourceSubscriptionHubTests
{
    [Fact]
    public void NotifyChanged_CoalescesABurstIntoOneNotificationPerSubscriber()
    {
        var time = new ManualTimeProvider();
        using var hub = new McpResourceSubscriptionHub(TimeSpan.FromMilliseconds(500), time);
        var first = new List<string>();
        var second = new List<string>();

        hub.Subscribe("session-1", McpResourceSubscriptionHub.PortsUri, Record(first));
        hub.Subscribe("session-2", McpResourceSubscriptionHub.PortsUri, Record(second));

        hub.NotifyChanged(McpResourceSubscriptionHub.PortsUri);
        hub.NotifyChanged(McpResourceSubscriptionHub.PortsUri);
        hub.NotifyChanged(McpResourceSubscriptionHub.PortsUri);

        time.Advance(TimeSpan.FromMilliseconds(499));
        Assert.Empty(first);
        Assert.Empty(second);

        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal([McpResourceSubscriptionHub.PortsUri], first);
        Assert.Equal([McpResourceSubscriptionHub.PortsUri], second);

        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Single(first);
        Assert.Single(second);
    }

    [Fact]
    public void NotifyChanged_IsIndependentPerUri()
    {
        var time = new ManualTimeProvider();
        using var hub = new McpResourceSubscriptionHub(TimeSpan.FromMilliseconds(100), time);
        var received = new List<string>();

        hub.Subscribe("session-1", McpResourceSubscriptionHub.PortsUri, Record(received));
        hub.Subscribe("session-1", McpResourceSubscriptionHub.SessionsUri, Record(received));

        hub.NotifyChanged(McpResourceSubscriptionHub.PortsUri);
        hub.NotifyChanged(McpResourceSubscriptionHub.SessionsUri);
        time.Advance(TimeSpan.FromMilliseconds(100));

        Assert.Equal(
            [McpResourceSubscriptionHub.PortsUri, McpResourceSubscriptionHub.SessionsUri],
            received);
    }

    [Fact]
    public void NotifyChanged_RespectsTheDebounceWindowBoundaries()
    {
        var time = new ManualTimeProvider();
        using var hub = new McpResourceSubscriptionHub(TimeSpan.FromMilliseconds(50), time);
        var received = new List<string>();

        hub.Subscribe("session-1", McpResourceSubscriptionHub.PortsUri, Record(received));
        hub.NotifyChanged(McpResourceSubscriptionHub.PortsUri);
        time.Advance(TimeSpan.FromMilliseconds(50));
        hub.NotifyChanged(McpResourceSubscriptionHub.PortsUri);
        time.Advance(TimeSpan.FromMilliseconds(50));

        Assert.Equal(2, received.Count);
    }

    [Fact]
    public void Unsubscribe_RemovesOnlyThatSubscription()
    {
        var time = new ManualTimeProvider();
        using var hub = new McpResourceSubscriptionHub(TimeSpan.FromMilliseconds(10), time);
        var received = new List<string>();

        hub.Subscribe("session-1", McpResourceSubscriptionHub.PortsUri, Record(received));
        hub.Subscribe("session-1", McpResourceSubscriptionHub.SessionsUri, Record(received));
        hub.Unsubscribe("session-1", McpResourceSubscriptionHub.PortsUri);

        Assert.True(hub.HasSubscription("session-1", McpResourceSubscriptionHub.SessionsUri));
        Assert.False(hub.HasSubscription("session-1", McpResourceSubscriptionHub.PortsUri));

        hub.NotifyChanged(McpResourceSubscriptionHub.PortsUri);
        hub.NotifyChanged(McpResourceSubscriptionHub.SessionsUri);
        time.Advance(TimeSpan.FromMilliseconds(10));

        Assert.Equal([McpResourceSubscriptionHub.SessionsUri], received);
    }

    [Fact]
    public void RemoveSession_ClearsEveryUriForThatSession()
    {
        var time = new ManualTimeProvider();
        using var hub = new McpResourceSubscriptionHub(TimeSpan.FromMilliseconds(10), time);
        var received = new List<string>();

        hub.Subscribe("session-1", McpResourceSubscriptionHub.PortsUri, Record(received));
        hub.Subscribe("session-2", McpResourceSubscriptionHub.SessionsUri, Record(received));
        hub.Subscribe("session-2", McpResourceSubscriptionHub.PortsUri, Record(received));

        hub.RemoveSession("session-2");

        Assert.Equal(1, hub.SubscriptionCount);
        Assert.True(hub.HasSubscription("session-1", McpResourceSubscriptionHub.PortsUri));

        hub.NotifyChanged(McpResourceSubscriptionHub.SessionsUri);
        hub.NotifyChanged(McpResourceSubscriptionHub.PortsUri);
        time.Advance(TimeSpan.FromMilliseconds(10));

        Assert.Equal([McpResourceSubscriptionHub.PortsUri], received);
    }

    [Fact]
    public void Subscribe_RejectsNonSubscribableUris()
    {
        using var hub = new McpResourceSubscriptionHub();

        Assert.Throws<ArgumentOutOfRangeException>(
            () => hub.Subscribe("session-1", "serial://sessions/abc/recent", static (_, _) => Task.CompletedTask));
    }

    [Fact]
    public void Dispose_StopsPendingNotifications()
    {
        var time = new ManualTimeProvider();
        var hub = new McpResourceSubscriptionHub(TimeSpan.FromMilliseconds(100), time);
        var received = new List<string>();

        hub.Subscribe("session-1", McpResourceSubscriptionHub.PortsUri, Record(received));
        hub.NotifyChanged(McpResourceSubscriptionHub.PortsUri);

        hub.Dispose();
        time.Advance(TimeSpan.FromMilliseconds(100));

        Assert.Empty(received);
        Assert.Equal(0, hub.SubscriptionCount);
    }

    [Fact]
    public async Task FailedSend_DropsTheSubscription()
    {
        var time = new ManualTimeProvider();
        using var hub = new McpResourceSubscriptionHub(TimeSpan.FromMilliseconds(10), time);

        hub.Subscribe(
            "session-1",
            McpResourceSubscriptionHub.PortsUri,
            static (_, _) => throw new IOException("pipe closed"));

        hub.NotifyChanged(McpResourceSubscriptionHub.PortsUri);
        time.Advance(TimeSpan.FromMilliseconds(10));

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (hub.HasSubscription("session-1", McpResourceSubscriptionHub.PortsUri) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.False(hub.HasSubscription("session-1", McpResourceSubscriptionHub.PortsUri));
    }

    private static Func<string, CancellationToken, Task> Record(List<string> received) =>
        (uri, _) =>
        {
            received.Add(uri);
            return Task.CompletedTask;
        };
}
