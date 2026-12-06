using Microsoft.UI.Dispatching;

namespace ChingSerials.App.Services;

public interface IUiDispatcher
{
    bool HasThreadAccess { get; }

    void Initialize(DispatcherQueue dispatcherQueue);

    void Enqueue(Action action);

    bool TryEnqueueLowPriority(Action action);

    Task EnqueueAsync(Func<Task> action);
}

public sealed class WinUiDispatcher : IUiDispatcher
{
    private DispatcherQueue? _dispatcherQueue;

    public bool HasThreadAccess => _dispatcherQueue?.HasThreadAccess ?? false;

    public void Initialize(DispatcherQueue dispatcherQueue)
    {
        ArgumentNullException.ThrowIfNull(dispatcherQueue);
        _dispatcherQueue = dispatcherQueue;
    }

    public void Enqueue(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        var queue = _dispatcherQueue;
        if (queue is null)
        {
            action();
            return;
        }

        if (queue.HasThreadAccess)
        {
            action();
            return;
        }

        queue.TryEnqueue(() => action());
    }

    public bool TryEnqueueLowPriority(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        var queue = _dispatcherQueue;
        if (queue is null)
        {
            return false;
        }

        return queue.TryEnqueue(DispatcherQueuePriority.Low, () => action());
    }

    public Task EnqueueAsync(Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);

        var queue = _dispatcherQueue;
        if (queue is null || queue.HasThreadAccess)
        {
            return action();
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.TryEnqueue(async () =>
        {
            try
            {
                await action();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }))
        {
            tcs.TrySetCanceled();
        }

        return tcs.Task;
    }
}
