using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using Xunit;

namespace ChingSerials.Core.Tests.Mcp;

public sealed class McpOperationCoordinatorTests
{
    [Fact]
    public void CancelServer_CancelsLinkedOperations_AndReplacesTheSource()
    {
        using var coordinator = new McpOperationCoordinator();
        using var operation = coordinator.CreateLinkedOperationCts("conn-1", null, isHttp: false, CancellationToken.None);

        coordinator.CancelServer();

        Assert.True(operation.IsCancellationRequested);

        using var next = coordinator.CreateLinkedOperationCts("conn-1", null, isHttp: false, CancellationToken.None);
        Assert.False(next.IsCancellationRequested);
    }

    [Fact]
    public void CancelConnection_IsolatesOtherConnections()
    {
        using var coordinator = new McpOperationCoordinator();
        using var connectionA = coordinator.CreateLinkedOperationCts("conn-a", null, isHttp: false, CancellationToken.None);
        using var connectionB = coordinator.CreateLinkedOperationCts("conn-b", null, isHttp: false, CancellationToken.None);

        coordinator.CancelConnection("conn-a");

        Assert.True(connectionA.IsCancellationRequested);
        Assert.False(connectionB.IsCancellationRequested);

        using var reconnected = coordinator.CreateLinkedOperationCts("conn-a", null, isHttp: false, CancellationToken.None);
        Assert.False(reconnected.IsCancellationRequested);
    }

    [Fact]
    public void CancelTabOperation_OnlyAffectsTargetTab_AndRecordsConflictSource()
    {
        using var coordinator = new McpOperationCoordinator();
        var tabX = Guid.NewGuid();
        var tabY = Guid.NewGuid();
        using var operationX = coordinator.CreateLinkedOperationCts("conn-1", tabX, isHttp: false, CancellationToken.None);
        using var operationY = coordinator.CreateLinkedOperationCts("conn-1", tabY, isHttp: false, CancellationToken.None);

        coordinator.CancelTabOperation(tabX, "user_periodic");

        Assert.True(operationX.IsCancellationRequested);
        Assert.False(operationY.IsCancellationRequested);
        Assert.Equal("user_periodic", coordinator.GetTabConflictSource(tabX));

        using var nextForTabX = coordinator.CreateLinkedOperationCts("conn-1", tabX, isHttp: false, CancellationToken.None);
        Assert.False(nextForTabX.IsCancellationRequested);
    }

    [Fact]
    public async Task CancelTabOperation_RunsRegisterCallbacksOutsideTheGate()
    {
        using var coordinator = new McpOperationCoordinator();
        var tabX = Guid.NewGuid();
        using var operation = coordinator.CreateLinkedOperationCts("conn-1", tabX, isHttp: false, CancellationToken.None);

        string? observedConflict = null;
        var nestedOperationCreated = false;
        using var registration = operation.Token.Register(() =>
        {
            // A synchronous callback that re-enters the coordinator must not deadlock.
            observedConflict = coordinator.GetTabConflictSource(tabX);
            using var nested = coordinator.CreateLinkedOperationCts(
                "conn-2",
                null,
                isHttp: false,
                CancellationToken.None);
            nestedOperationCreated = !nested.IsCancellationRequested;
        });

        await Task.Run(() => coordinator.CancelTabOperation(tabX, "user_sequence"))
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("user_sequence", observedConflict);
        Assert.True(nestedOperationCreated);
        Assert.True(operation.IsCancellationRequested);
    }

    [Fact]
    public void CancelHttp_OnlyAffectsHttpOperations()
    {
        using var coordinator = new McpOperationCoordinator();
        using var httpOperation = coordinator.CreateLinkedOperationCts("http-1", null, isHttp: true, CancellationToken.None);
        using var pipeOperation = coordinator.CreateLinkedOperationCts("pipe-1", null, isHttp: false, CancellationToken.None);

        coordinator.CancelHttp();

        Assert.True(httpOperation.IsCancellationRequested);
        Assert.False(pipeOperation.IsCancellationRequested);

        using var nextHttp = coordinator.CreateLinkedOperationCts("http-2", null, isHttp: true, CancellationToken.None);
        Assert.False(nextHttp.IsCancellationRequested);
    }

    [Fact]
    public void RequestTokenCancellation_PropagatesToTheOperationToken()
    {
        using var coordinator = new McpOperationCoordinator();
        using var requestCts = new CancellationTokenSource();
        using var operation = coordinator.CreateLinkedOperationCts("conn-1", null, isHttp: false, requestCts.Token);

        requestCts.Cancel();

        Assert.True(operation.IsCancellationRequested);
    }

    [Fact]
    public async Task TriggerEmergencyPause_CancelsSynchronously_EvenWhenPersistenceFails()
    {
        using var coordinator = new McpOperationCoordinator();
        using var operation = coordinator.CreateLinkedOperationCts("conn-1", null, isHttp: false, CancellationToken.None);
        var store = new FakeMcpSettingsStore { ThrowOnUpdate = true };

        await Assert.ThrowsAsync<StorageException>(() => coordinator.TriggerEmergencyPauseAsync(store));

        Assert.True(coordinator.IsEmergencyPaused);
        Assert.True(operation.IsCancellationRequested);
        Assert.True(store.UpdateCalled);
    }

    [Fact]
    public async Task TriggerEmergencyPause_PersistsThePauseFlag()
    {
        using var coordinator = new McpOperationCoordinator();
        var store = new FakeMcpSettingsStore();

        await coordinator.TriggerEmergencyPauseAsync(store);

        Assert.True(coordinator.IsEmergencyPaused);
        Assert.NotNull(store.LastPersisted);
        Assert.True(store.LastPersisted!.IsEmergencyPaused);
    }

    [Fact]
    public async Task TriggerEmergencyPause_SetsThePauseFlagBeforeCancelling()
    {
        using var coordinator = new McpOperationCoordinator();
        var tab = Guid.NewGuid();
        using var operation = coordinator.CreateLinkedOperationCts("conn-1", tab, isHttp: false, CancellationToken.None);

        var pauseObservedInCallback = false;
        using var registration = operation.Token.Register(() =>
        {
            // Cancellation callbacks run synchronously; they must observe PAUSED (not CANCELLED)
            // and must be able to re-enter the coordinator without deadlocking.
            pauseObservedInCallback = coordinator.IsEmergencyPaused;
            _ = coordinator.GetTabConflictSource(tab);
        });

        var store = new FakeMcpSettingsStore();
        await coordinator.TriggerEmergencyPauseAsync(store).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(pauseObservedInCallback);
        Assert.True(coordinator.IsEmergencyPaused);
        Assert.True(operation.IsCancellationRequested);
        Assert.True(store.UpdateCalled);
    }

    [Fact]
    public void ClearEmergencyPause_LowersTheInMemoryFlag()
    {
        using var coordinator = new McpOperationCoordinator();
        coordinator.CancelServer();

        coordinator.ClearEmergencyPause();

        Assert.False(coordinator.IsEmergencyPaused);
    }

    [Fact]
    public void Dispose_CancelsEveryOutstandingSource()
    {
        var coordinator = new McpOperationCoordinator();
        using var operation = coordinator.CreateLinkedOperationCts("conn-1", Guid.NewGuid(), isHttp: true, CancellationToken.None);

        coordinator.Dispose();

        Assert.True(operation.IsCancellationRequested);
    }

    [Fact]
    public void CreateLinkedOperationCts_AfterDispose_Throws()
    {
        var coordinator = new McpOperationCoordinator();
        coordinator.Dispose();

        Assert.Throws<ObjectDisposedException>(
            () => coordinator.CreateLinkedOperationCts("conn-1", null, isHttp: false, CancellationToken.None));
    }
}
