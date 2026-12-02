using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace ChingSerials.App;

internal static class TaskExtensions
{
    /// <summary>
    /// Explicit fire-and-forget for UI event glue: faults are observed and traced instead of
    /// surfacing as unobserved task exceptions; cancellation is ignored.
    /// </summary>
    public static void Forget(this Task task, [CallerMemberName] string? caller = null)
    {
        ArgumentNullException.ThrowIfNull(task);

        if (task.IsCompletedSuccessfully)
        {
            return;
        }

        _ = ObserveAsync(task, caller);
    }

    private static async Task ObserveAsync(Task task, string? caller)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected during teardown or user cancellation.
        }
        catch (Exception ex)
        {
            Trace.TraceError($"[ChingSerials.App] Unobserved fault in '{caller}': {ex}");
        }
    }
}
