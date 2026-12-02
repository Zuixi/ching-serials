using ChingSerials.Core.Session;
using Xunit;

namespace ChingSerials.Core.Tests.Session;

public sealed class PortLeaseRegistryTests
{
    [Fact]
    public void TryAcquire_NormalizesPortNamesAndBlocksOtherTabs()
    {
        var registry = new PortLeaseRegistry();
        var tab1 = Guid.NewGuid();
        var tab2 = Guid.NewGuid();

        Assert.True(registry.TryAcquire("com5", tab1, "COM5 · 115200", SessionState.Connecting, out _));

        // Alternate spellings of the same port must collide with Tab 1.
        Assert.False(registry.TryAcquire(@"\\.\COM5", tab2, "New Session", SessionState.Connecting, out var owner));
        Assert.Equal("COM5", owner.PortName);
        Assert.Equal(tab1, owner.OwnerTabId);
        Assert.Equal("COM5 · 115200", owner.OwnerTabTitle);
        Assert.Equal(SessionState.Connecting, owner.State);

        var queried = registry.TryGetOwner("COM5");
        Assert.NotNull(queried);
        Assert.Equal(owner, queried.Value);
    }

    [Fact]
    public void TryAcquire_SameTabReacquireIsIdempotentAndUpdatesInPlace()
    {
        var registry = new PortLeaseRegistry();
        var tab1 = Guid.NewGuid();
        var changeCount = 0;
        registry.Changed += (_, _) =>
        {
            changeCount++;
            // Re-entering registry from Changed handler must not deadlock.
            _ = registry.GetAll();
        };

        Assert.True(registry.TryAcquire("COM3", tab1, "Tab 1", SessionState.Connecting, out _));
        Assert.True(registry.TryAcquire("com3", tab1, "COM3 · 921600", SessionState.Connected, out _));

        var owner = registry.TryGetOwner("COM3");
        Assert.NotNull(owner);
        Assert.Equal("COM3 · 921600", owner.Value.OwnerTabTitle);
        Assert.Equal(SessionState.Connected, owner.Value.State);
        Assert.Equal(2, changeCount);
        Assert.Single(registry.GetAll());
    }

    [Theory]
    [InlineData("DEMO-LOOPBACK")]
    [InlineData("demo-bus-a")]
    [InlineData(@"\\.\DEMO-BUS-B")]
    public void TryAcquire_VirtualDemoPortsBypassExclusivity(string demoPort)
    {
        var registry = new PortLeaseRegistry();
        var tab1 = Guid.NewGuid();
        var tab2 = Guid.NewGuid();
        var changed = false;
        registry.Changed += (_, _) => changed = true;

        Assert.True(registry.TryAcquire(demoPort, tab1, "Tab 1", SessionState.Connected, out _));
        Assert.True(registry.TryAcquire(demoPort, tab2, "Tab 2", SessionState.Connected, out _));

        Assert.Null(registry.TryGetOwner(demoPort));
        Assert.Empty(registry.GetAll());
        Assert.False(changed);
    }

    [Fact]
    public void ReleaseAndReleaseAllForTab_OnlyAffectOwningTab()
    {
        var registry = new PortLeaseRegistry();
        var tab1 = Guid.NewGuid();
        var tab2 = Guid.NewGuid();

        Assert.True(registry.TryAcquire("COM4", tab1, "Tab 1", SessionState.Connected, out _));
        Assert.True(registry.TryAcquire("COM6", tab1, "Tab 1", SessionState.Connected, out _));
        Assert.True(registry.TryAcquire("COM8", tab2, "Tab 2", SessionState.Connected, out _));

        // Tab 2 cannot release or mutate Tab 1's lease.
        registry.UpdateState("COM4", tab2, "Hijack", SessionState.Disconnected);
        registry.Release("COM4", tab2);
        Assert.Equal(tab1, registry.TryGetOwner("COM4")?.OwnerTabId);
        Assert.Equal(SessionState.Connected, registry.TryGetOwner("COM4")?.State);

        // UpdateState by owner succeeds.
        registry.UpdateState("COM4", tab1, "COM4 · Reconnecting", SessionState.Reconnecting);
        Assert.Equal(SessionState.Reconnecting, registry.TryGetOwner("COM4")?.State);

        // ReleaseAllForTab clears both COM4 and COM6 while leaving Tab 2's COM8 intact.
        registry.ReleaseAllForTab(tab1);
        Assert.Null(registry.TryGetOwner("COM4"));
        Assert.Null(registry.TryGetOwner("COM6"));
        Assert.Equal(tab2, registry.TryGetOwner("COM8")?.OwnerTabId);
    }

    [Fact]
    public async Task TryAcquire_ConcurrentRaceHasSingleWinner()
    {
        var registry = new PortLeaseRegistry();
        const int contenders = 32;
        using var startGate = new ManualResetEventSlim(false);
        var winners = 0;

        var tasks = Enumerable.Range(0, contenders)
            .Select(i => Task.Run(() =>
            {
                var tabId = Guid.NewGuid();
                startGate.Wait();
                if (registry.TryAcquire("COM7", tabId, $"Tab {i}", SessionState.Connecting, out _))
                {
                    Interlocked.Increment(ref winners);
                }
            }))
            .ToArray();

        startGate.Set();
        await Task.WhenAll(tasks);

        Assert.Equal(1, winners);
        Assert.Single(registry.GetAll());
        Assert.NotNull(registry.TryGetOwner("COM7"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"\\.\")]
    [InlineData(@"\\.\   ")]
    public void TryAcquire_RejectsInvalidPortNamesAfterNormalization(string badPort)
    {
        var registry = new PortLeaseRegistry();
        var tabId = Guid.NewGuid();

        Assert.Throws<ArgumentException>(() =>
            registry.TryAcquire(badPort, tabId, "Tab", SessionState.Connecting, out _));
        Assert.Null(registry.TryGetOwner(badPort));
        Assert.Empty(registry.GetAll());
    }

    [Fact]
    public void TryAcquire_RejectsEmptyTabId()
    {
        var registry = new PortLeaseRegistry();

        Assert.Throws<ArgumentException>(() =>
            registry.TryAcquire("COM5", Guid.Empty, "Tab", SessionState.Connecting, out _));
        Assert.Empty(registry.GetAll());
    }
}
