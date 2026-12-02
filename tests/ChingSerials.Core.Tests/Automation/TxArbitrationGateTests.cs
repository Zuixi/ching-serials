using ChingSerials.Core.Automation;
using Xunit;

namespace ChingSerials.Core.Tests.Automation;

public sealed class TxArbitrationGateTests
{
    [Fact]
    public async Task TryEnterAsync_IsMutuallyExclusive()
    {
        await using var gate = new TxArbitrationGate();

        using var first = await gate.TryEnterAsync();
        Assert.NotNull(first);

        var second = gate.TryEnterAsync();
        await Task.Delay(50);
        Assert.False(second.IsCompleted);

        first.Dispose();
        using var secondLease = await second.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.NotNull(secondLease);
    }

    [Fact]
    public async Task TryEnterAsync_AfterDispose_ReturnsNullWithoutThrowing()
    {
        var gate = new TxArbitrationGate();
        await gate.DisposeAsync();

        Assert.True(gate.IsDisposed);
        Assert.Null(await gate.TryEnterAsync());
        Assert.Null(gate.TryCreateLinkedSource(CancellationToken.None));
    }

    [Fact]
    public async Task DisposeAsync_WhileWaiterQueued_ReleasesWaiterWithNull()
    {
        var gate = new TxArbitrationGate();
        var owner = await gate.TryEnterAsync();
        Assert.NotNull(owner);

        var waiter = gate.TryEnterAsync();
        await Task.Delay(50);
        Assert.False(waiter.IsCompleted);

        var dispose = gate.DisposeAsync().AsTask();
        Assert.Null(await waiter.WaitAsync(TimeSpan.FromSeconds(2)));

        // Drain completes only once the in-flight owner releases.
        await Task.Delay(50);
        Assert.False(dispose.IsCompleted);
        Assert.True(owner.Token.IsCancellationRequested);

        owner.Dispose();
        await dispose.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task TryEnterAsync_CallerCancellationOnLiveGate_Throws()
    {
        await using var gate = new TxArbitrationGate();
        using var owner = await gate.TryEnterAsync();
        using var cts = new CancellationTokenSource();

        var waiter = gate.TryEnterAsync(cts.Token);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
    }

    [Fact]
    public async Task LateCallersRacingDispose_NeverThrowOrFault()
    {
        var gate = new TxArbitrationGate();

        var callers = Enumerable.Range(0, 64).Select(async i =>
        {
            await Task.Yield();
            using var lease = await gate.TryEnterAsync();
            if (lease is not null)
            {
                await Task.Delay(1);
            }
        }).ToArray();

        await gate.DisposeAsync();
        await Task.WhenAll(callers).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.All(callers, static t => Assert.True(t.IsCompletedSuccessfully));
    }

    [Fact]
    public async Task DisposeAsync_IsIdempotent_AndLeaseDisposeIsIdempotent()
    {
        var gate = new TxArbitrationGate();
        var lease = await gate.TryEnterAsync();
        Assert.NotNull(lease);

        lease.Dispose();
        lease.Dispose();

        await gate.DisposeAsync();
        await gate.DisposeAsync();
    }
}
