using System.Collections.Concurrent;
using System.Text;
using ChingSerials.App.Blocks.ReceiveViewport;
using ChingSerials.App.Blocks.Settings;
using ChingSerials.App.Services;
using ChingSerials.App.Tests.Support;
using ChingSerials.Core;
using ChingSerials.Core.Session;
using Xunit;

namespace ChingSerials.App.Tests;

public sealed class ReceiveViewportPumpTests
{
    [Fact]
    public void FrameBatchPumpEngine_NeedsWrapReset_DetectsExactRingBoundary()
    {
        var store = new RawFrameStore(maxFrames: 10);
        var pump = new FrameBatchPumpEngine();

        Assert.False(pump.NeedsWrapReset(store));

        AppendSyntheticFrames(store, startSeq: 1, count: 10);
        Assert.False(pump.NeedsWrapReset(store));

        // Cursor at seq 5, oldest is 1 -> still incremental.
        pump.ResetCursor(sequenceId: 5, storeCount: 10);
        Assert.False(pump.NeedsWrapReset(store));

        // Append 5 more frames (seqs 11..15): oldest is now 6 == lastRendered + 1 -> exact edge, no gap yet.
        AppendSyntheticFrames(store, startSeq: 11, count: 5);
        Assert.Equal(6, store.OldestSequenceId);
        Assert.False(pump.NeedsWrapReset(store));

        // One more frame (seq 16): oldest is now 7 > lastRendered + 1 -> gap requires wrap reset.
        AppendSyntheticFrames(store, startSeq: 16, count: 1);
        Assert.Equal(7, store.OldestSequenceId);
        Assert.True(pump.NeedsWrapReset(store));

        store.Clear();
        Assert.False(pump.NeedsWrapReset(store));
    }

    [Fact]
    public async Task WrapReset_OnJumpToBottomAndConcurrentTicks_ReprojectsOffUiThreadWithoutStarving()
    {
        await using var env = new TestEnvironment();
        await env.SettingsStore.SaveAsync(env.SettingsStore.Current with { MaxBufferedFrames = 500 });
        await using var workspace = env.CreateSerialWorkspace();
        workspace.Frames.SetCapacity(500);

        var dispatcher = new QueuedUiDispatcher();
        using var dialogService = new WinUiDialogService();
        using var vm = new ReceiveViewportViewModel(
            workspace,
            env.SettingsStore,
            new SettingsWindowService(null!),
            env.Localization,
            dialogService,
            dispatcher,
            env.Messenger);

        // Seed 20 initial frames and pull them via the background delta pump.
        AppendSyntheticFrames(workspace.Frames, startSeq: 1, count: 20);
        vm.ProcessBatchTick();
        await WaitForConditionAsync(() => dispatcher.PendingCount > 0);
        dispatcher.DrainAll();
        Assert.Equal(20, vm.Frames.Count);
        Assert.Equal(20, vm.Frames.LastSequenceId);

        // Pause scroll and flood past the 500-frame ring capacity so the store wraps past seq 20.
        vm.TogglePauseScroll();
        Assert.True(vm.IsScrollPaused);
        AppendSyntheticFrames(workspace.Frames, startSeq: 21, count: 1_200);
        Assert.Equal(721, workspace.Frames.OldestSequenceId);

        // JumpToBottom must NOT synchronously project 500 frames on UI thread; it schedules async wrap catch-up.
        vm.JumpToBottom();
        Assert.False(vm.IsScrollPaused);
        Assert.True(vm.IsWrapReprojectInFlight);
        var wrapTask = vm.ActiveReprojectTask;

        // Additional ticks while wrap catch-up is in flight must NOT cancel or replace the running wrap task.
        vm.ProcessBatchTick();
        vm.ProcessBatchTick();
        Assert.Same(wrapTask, vm.ActiveReprojectTask);

        await wrapTask;
        dispatcher.DrainAll();

        Assert.False(vm.IsWrapReprojectInFlight);
        Assert.Equal(500, vm.Frames.Count);
        Assert.Equal(721, vm.Frames.FirstSequenceId);
        Assert.Equal(1_220, vm.Frames.LastSequenceId);
    }

    [Fact]
    public async Task ClearViewport_DuringQueuedWrapReproject_CancelsStaleCommitAndLeavesEmpty()
    {
        await using var env = new TestEnvironment();
        await env.SettingsStore.SaveAsync(env.SettingsStore.Current with { MaxBufferedFrames = 500 });
        await using var workspace = env.CreateSerialWorkspace();
        workspace.Frames.SetCapacity(500);

        var dispatcher = new QueuedUiDispatcher();
        using var dialogService = new WinUiDialogService();
        using var vm = new ReceiveViewportViewModel(
            workspace,
            env.SettingsStore,
            new SettingsWindowService(null!),
            env.Localization,
            dialogService,
            dispatcher,
            env.Messenger);

        AppendSyntheticFrames(workspace.Frames, startSeq: 1, count: 10);
        vm.ProcessBatchTick();
        await WaitForConditionAsync(() => dispatcher.PendingCount > 0);
        dispatcher.DrainAll();
        Assert.Equal(10, vm.Frames.Count);

        // Wrap the ring buffer and trigger wrap catch-up on tick; let background Task.Run finish into dispatcher queue.
        AppendSyntheticFrames(workspace.Frames, startSeq: 11, count: 900);
        vm.ProcessBatchTick();
        Assert.True(vm.IsWrapReprojectInFlight);
        await vm.ActiveReprojectTask;
        Assert.True(dispatcher.PendingCount > 0);

        // User clears viewport before the queued UI commit executes.
        vm.ClearViewport();
        Assert.False(vm.IsWrapReprojectInFlight);
        Assert.True(vm.Frames.IsEmpty);

        // Draining the stale commit must NOT resurrect cleared frames.
        dispatcher.DrainAll();
        Assert.True(vm.Frames.IsEmpty);
        Assert.True(vm.IsEmptyState);
    }

    [Fact]
    public async Task UserSearchReproject_DoesNotBlockIncrementalLivePump()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();

        var dispatcher = new QueuedUiDispatcher();
        using var dialogService = new WinUiDialogService();
        using var vm = new ReceiveViewportViewModel(
            workspace,
            env.SettingsStore,
            new SettingsWindowService(null!),
            env.Localization,
            dialogService,
            dispatcher,
            env.Messenger);

        AppendSyntheticFrames(workspace.Frames, startSeq: 1, count: 10);
        vm.ProcessBatchTick();
        await WaitForConditionAsync(() => dispatcher.PendingCount > 0);
        dispatcher.DrainAll();
        Assert.Equal(10, vm.Frames.Count);

        // Start a user search reproject (not a wrap catch-up); hold its UI commit in the deferred dispatcher.
        vm.SearchQuery = "frame-12";
        Assert.False(vm.IsWrapReprojectInFlight);
        var searchTask = vm.ActiveReprojectTask;

        // While the search reproject is pending, live incremental frames must still pump normally.
        AppendSyntheticFrames(workspace.Frames, startSeq: 11, count: 5);
        vm.ProcessBatchTick();

        await searchTask;
        await WaitForConditionAsync(() => dispatcher.PendingCount >= 2);
        dispatcher.DrainAll();

        Assert.Equal(15, vm.Frames.Count);
        Assert.Equal(15, vm.Frames.LastSequenceId);
        Assert.Equal("1 / 1", vm.MatchCountText);
    }

    [Fact]
    public async Task PausedScroll_UnderWrappedFlood_NeverSpinsBackgroundReprojection()
    {
        await using var env = new TestEnvironment();
        await env.SettingsStore.SaveAsync(env.SettingsStore.Current with { MaxBufferedFrames = 500 });
        await using var workspace = env.CreateSerialWorkspace();
        workspace.Frames.SetCapacity(500);

        var dispatcher = new QueuedUiDispatcher();
        using var dialogService = new WinUiDialogService();
        using var vm = new ReceiveViewportViewModel(
            workspace,
            env.SettingsStore,
            new SettingsWindowService(null!),
            env.Localization,
            dialogService,
            dispatcher,
            env.Messenger);

        AppendSyntheticFrames(workspace.Frames, startSeq: 1, count: 10);
        vm.ProcessBatchTick();
        await WaitForConditionAsync(() => dispatcher.PendingCount > 0);
        dispatcher.DrainAll();
        Assert.Equal(10, vm.Frames.Count);

        vm.TogglePauseScroll();
        Assert.True(vm.IsScrollPaused);
        var initialTask = vm.ActiveReprojectTask;

        // Flood far past ring capacity and tick repeatedly while paused.
        AppendSyntheticFrames(workspace.Frames, startSeq: 11, count: 1_500);
        for (var i = 0; i < 10; i++)
        {
            vm.ProcessBatchTick();
        }

        Assert.False(vm.IsWrapReprojectInFlight);
        Assert.Same(initialTask, vm.ActiveReprojectTask);
        Assert.Equal(10, vm.Frames.Count);
        Assert.Equal(1_500, vm.PendingNewCount);
    }

    [Fact]
    public async Task UserReproject_SupersedesInFlightWrapCatchUpAndClearsWrapGuard()
    {
        await using var env = new TestEnvironment();
        await env.SettingsStore.SaveAsync(env.SettingsStore.Current with { MaxBufferedFrames = 500 });
        await using var workspace = env.CreateSerialWorkspace();
        workspace.Frames.SetCapacity(500);

        var dispatcher = new QueuedUiDispatcher();
        using var dialogService = new WinUiDialogService();
        using var vm = new ReceiveViewportViewModel(
            workspace,
            env.SettingsStore,
            new SettingsWindowService(null!),
            env.Localization,
            dialogService,
            dispatcher,
            env.Messenger);

        AppendSyntheticFrames(workspace.Frames, startSeq: 1, count: 10);
        vm.ProcessBatchTick();
        await WaitForConditionAsync(() => dispatcher.PendingCount > 0);
        dispatcher.DrainAll();

        // Trigger a wrap catch-up, then supersede it with a user search reprojection before wrap commits.
        AppendSyntheticFrames(workspace.Frames, startSeq: 11, count: 900);
        vm.ProcessBatchTick();
        Assert.True(vm.IsWrapReprojectInFlight);
        var wrapTask = vm.ActiveReprojectTask;

        vm.SearchQuery = "frame-900";
        Assert.False(vm.IsWrapReprojectInFlight);
        var userTask = vm.ActiveReprojectTask;
        Assert.NotSame(wrapTask, userTask);

        await Task.WhenAll(wrapTask, userTask);
        dispatcher.DrainAll();

        Assert.False(vm.IsWrapReprojectInFlight);
        Assert.Equal(500, vm.Frames.Count);
        Assert.Equal(910, vm.Frames.LastSequenceId);
        Assert.Equal("1 / 1", vm.MatchCountText);
    }

    [Fact]
    public void PumpEngine_ToctouWrapDuringCopySince_SignalsResetWithoutSyncSnapshot()
    {
        var store = new ToctouWrapFrameStore();
        var pump = new FrameBatchPumpEngine();
        pump.ResetCursor(sequenceId: 10, storeCount: 10);

        // TryCopyIncrementalRawFrames sees OldestSequenceId == 11 (contiguous), then CopySince returns seq 50 (wrapped).
        var rawOut = new List<DataFrame>();
        var copied = pump.TryCopyIncrementalRawFrames(store, rawOut, 500, out var needsSyncReset, out _);
        Assert.False(copied);
        Assert.True(needsSyncReset);
        Assert.Empty(rawOut);
        Assert.Equal(0, store.SnapshotAllCalls);

        // PullDelta with allowSyncWrapReset: false must signal WasReset without calling SnapshotAll() on UI thread.
        var renderedOut = new List<RenderedFrameItem>();
        var tick = pump.PullDelta(
            store,
            new ChingSerials.App.Shell.DisplayOptions(),
            CompiledSearchFilter.Empty,
            renderedOut,
            allowSyncWrapReset: false);
        Assert.True(tick.WasReset);
        Assert.Equal(0, tick.AddedCount);
        Assert.Empty(renderedOut);
        Assert.Equal(0, store.SnapshotAllCalls);
        Assert.Equal(10, pump.LastRenderedSequenceId);
    }

    private static void AppendSyntheticFrames(IRawFrameStore store, long startSeq, int count)
    {
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < count; i++)
        {
            var seq = startSeq + i;
            var payload = Encoding.UTF8.GetBytes($"frame-{seq}\r\n");
            var frame = new DataFrame(seq, now, FrameDirection.Rx, payload);
            store.Append(in frame);
        }
    }

    private static async Task WaitForConditionAsync(Func<bool> predicate, int timeoutMs = 5_000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("Timed out waiting for async viewport condition.");
            }

            await Task.Delay(5);
        }
    }

    private sealed class ToctouWrapFrameStore : IRawFrameStore
    {
        private int _snapshotAllCalls;

        public int SnapshotAllCalls => Volatile.Read(ref _snapshotAllCalls);

        public int MaxFrames => 500;

        public long MaxTotalBytes => 1_000_000;

        public int Count => 10;

        public long TotalBytes => 100;

        public long EvictedFrameCount => 49;

        public long LatestSequenceId => 59;

        public long ClearedThroughSequenceId => 0;

        // Reports 11 (contiguous after cursor 10) on pre-check so CopySince runs, then CopySince returns seq 50.
        public long OldestSequenceId => 11;

        public void Append(in DataFrame frame)
        {
        }

        public int CopySince(long afterSequenceId, List<DataFrame> destination, int maxCount = 2000)
        {
            destination.Add(new DataFrame(50, DateTimeOffset.UtcNow, FrameDirection.Rx, Encoding.UTF8.GetBytes("wrapped\r\n")));
            return 1;
        }

        public int CopyLatest(List<DataFrame> destination, int maxCount) => 0;

        public IReadOnlyList<DataFrame> SnapshotAll()
        {
            Interlocked.Increment(ref _snapshotAllCalls);
            return new DataFrame[] { new(50, DateTimeOffset.UtcNow, FrameDirection.Rx, Encoding.UTF8.GetBytes("wrapped\r\n")) };
        }

        public void SetCapacity(int maxFrames, long? maxTotalBytes = null)
        {
        }

        public void Clear()
        {
        }
    }

    private sealed class QueuedUiDispatcher : IUiDispatcher
    {
        private readonly ConcurrentQueue<Action> _queue = new();

        public bool HasThreadAccess => true;

        public int PendingCount => _queue.Count;

        public void Initialize(Microsoft.UI.Dispatching.DispatcherQueue dispatcherQueue)
        {
        }

        public void Enqueue(Action action) => _queue.Enqueue(action);

        public bool TryEnqueueLowPriority(Action action)
        {
            _queue.Enqueue(action);
            return true;
        }

        public Task EnqueueAsync(Func<Task> action)
        {
            _queue.Enqueue(() => action().Forget());
            return Task.CompletedTask;
        }

        public void DrainAll()
        {
            while (_queue.TryDequeue(out var action))
            {
                action();
            }
        }
    }
}
