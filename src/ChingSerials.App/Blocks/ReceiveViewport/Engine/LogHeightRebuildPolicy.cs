namespace ChingSerials.App.Blocks.ReceiveViewport.Engine;

/// <summary>
/// Action selected for <c>LogCanvasControl.UpdateDisplayConfiguration</c> after column metrics update.
/// </summary>
public enum LogLayoutUpdateAction
{
    NonWrappingAffineZoom,
    NonWrappingGutterOnly,
    WrappingNoHeightChange,
    WrappingDeferredAsync,
    WrappingDeferUntilLoad,
    RebuildSyncKeepLayouts,
    ModeTransitionPendingReproject,
    RebuildSyncInvalidateLayouts,
}

/// <summary>
/// Pure UI-free decision policy and unload/reload convergence tracker for
/// <c>LogCanvasControl</c> height rebuilds, enabling deterministic unit testing without XAML.
/// </summary>
public sealed class LogHeightRebuildPolicy
{
    /// <summary>
    /// Minimum cumulative wrap-width delta (DIP) that triggers a full wrapped height rebuild.
    /// Intentionally wider than <c>CanvasTextLayoutCache</c>'s <c>0.05</c> DIP per-entry DirectWrite
    /// tolerance: sub-DIP changes in <c>(0.05, 1.0)</c> let visible rows re-wrap lazily and self-heal
    /// via <c>MeasuredHeightEpsilon</c> without thrashing a 100k-row height rebuild.
    /// </summary>
    public const double WrapWidthChangeThresholdDip = 1.0;

    private int _generation;
    private int _inFlightGeneration;
    private bool _hasPendingDeferredTimer;
    private bool _needsRebuildOnLoad;
    private double _lastRebuiltWrapWidth = double.NaN;

    public int CurrentGeneration => Volatile.Read(ref _generation);

    public bool HasPendingDeferredTimer => _hasPendingDeferredTimer;

    public bool HasInFlightAsync => Volatile.Read(ref _inFlightGeneration) != 0;

    public bool NeedsRebuildOnLoad => _needsRebuildOnLoad;

    public double LastRebuiltWrapWidth => _lastRebuiltWrapWidth;

    /// <summary>
    /// Compares <paramref name="currentWrapWidth"/> against the exact wrap width at which the
    /// height index was last built so sub-pixel changes or same-frame resize+toggle sequences
    /// never drift silently.
    /// </summary>
    public bool HasWrapWidthChanged(double currentWrapWidth) =>
        double.IsNaN(_lastRebuiltWrapWidth)
        || Math.Abs(currentWrapWidth - _lastRebuiltWrapWidth) >= WrapWidthChangeThresholdDip;

    public LogLayoutUpdateAction PlanDisplayConfigurationChange(
        bool wasWrapping,
        bool wrapsPayload,
        bool typographyChanged,
        bool heightsSynced,
        int bufferCount,
        int deferredThreshold,
        double currentWrapWidth,
        bool isLoaded)
    {
        if (!heightsSynced)
        {
            return LogLayoutUpdateAction.RebuildSyncInvalidateLayouts;
        }

        if (wasWrapping != wrapsPayload)
        {
            // ViewMode switches (Text <-> HEX/HEX+ASCII) always schedule a background reprojection
            // whose NotifyBufferReplaced swaps and rebuilds the buffer; skip wasting an O(N) UI-thread
            // height rebuild on the soon-to-be-discarded old rows.
            return LogLayoutUpdateAction.ModeTransitionPendingReproject;
        }

        if (!wrapsPayload)
        {
            return typographyChanged
                ? LogLayoutUpdateAction.NonWrappingAffineZoom
                : LogLayoutUpdateAction.NonWrappingGutterOnly;
        }

        var wrapWidthChanged = HasWrapWidthChanged(currentWrapWidth);
        if (!typographyChanged && !wrapWidthChanged)
        {
            return LogLayoutUpdateAction.WrappingNoHeightChange;
        }

        if (bufferCount > deferredThreshold)
        {
            return isLoaded
                ? LogLayoutUpdateAction.WrappingDeferredAsync
                : LogLayoutUpdateAction.WrappingDeferUntilLoad;
        }

        return LogLayoutUpdateAction.RebuildSyncKeepLayouts;
    }

    public void MarkDeferredTimerArmed() => _hasPendingDeferredTimer = true;

    public void MarkDeferredTimerFired() => _hasPendingDeferredTimer = false;

    public void MarkNeedsRebuildOnLoad(bool hasRows)
    {
        if (hasRows)
        {
            _needsRebuildOnLoad = true;
        }
    }

    public int BeginAsyncRebuild()
    {
        _hasPendingDeferredTimer = false;
        var nextGen = Interlocked.Increment(ref _generation);
        Volatile.Write(ref _inFlightGeneration, nextGen);
        return nextGen;
    }

    public int CancelInFlight()
    {
        Volatile.Write(ref _inFlightGeneration, 0);
        return Interlocked.Increment(ref _generation);
    }

    /// <summary>
    /// Thread-safely clears the in-flight marker if <paramref name="generation"/> is still the
    /// active rebuild (e.g. when <c>DispatcherQueue.TryEnqueue</c> returns <c>false</c> or a
    /// worker aborts before reaching the UI callback).
    /// </summary>
    public void AbortAsyncRebuild(int generation) =>
        Interlocked.CompareExchange(ref _inFlightGeneration, 0, generation);

    /// <summary>
    /// Evaluates completion of an async height rebuild callback on the UI thread.
    /// Returns <c>true</c> when the caller should apply the computed heights; when the control
    /// unloaded before completion, marks <see cref="NeedsRebuildOnLoad"/> so reload converges.
    /// </summary>
    public bool TryCompleteAsyncRebuild(int generation, bool isDisposed, bool isLoaded, bool hasRows)
    {
        if (isDisposed || generation != Volatile.Read(ref _generation))
        {
            return false;
        }

        Interlocked.CompareExchange(ref _inFlightGeneration, 0, generation);
        if (!isLoaded)
        {
            if (hasRows)
            {
                _needsRebuildOnLoad = true;
            }

            return false;
        }

        _needsRebuildOnLoad = false;
        return true;
    }

    public void RecordHeightsBuilt(double wrapWidth)
    {
        _hasPendingDeferredTimer = false;
        Volatile.Write(ref _inFlightGeneration, 0);
        _needsRebuildOnLoad = false;
        _lastRebuiltWrapWidth = wrapWidth;
    }

    public void RecordEmptyOrCleared()
    {
        _hasPendingDeferredTimer = false;
        Volatile.Write(ref _inFlightGeneration, 0);
        _needsRebuildOnLoad = false;
        _lastRebuiltWrapWidth = double.NaN;
    }

    /// <summary>
    /// Seeds <see cref="LastRebuiltWrapWidth"/> when the first rows are appended to an empty buffer
    /// (all estimated at <paramref name="wrapWidth"/>), avoiding a redundant initial rebuild on an
    /// unrelated configuration update.
    /// </summary>
    public void RecordWrapWidthIfUnset(double wrapWidth)
    {
        if (double.IsNaN(_lastRebuiltWrapWidth))
        {
            _lastRebuiltWrapWidth = wrapWidth;
        }
    }

    /// <summary>
    /// Handles control unload: preserves convergence intent when a deferred timer or async rebuild
    /// was interrupted, cancels the active generation once, and returns whether an in-flight CTS
    /// needs cancellation.
    /// </summary>
    public bool OnUnloaded(bool hasRows)
    {
        var hadInFlight = HasInFlightAsync;
        var wasPending = _hasPendingDeferredTimer || hadInFlight;
        _hasPendingDeferredTimer = false;
        if (wasPending && hasRows)
        {
            _needsRebuildOnLoad = true;
        }

        if (hadInFlight)
        {
            CancelInFlight();
        }

        return hadInFlight;
    }

    public bool ConsumeRebuildNeededOnLoad(bool hasRows)
    {
        if (!_needsRebuildOnLoad)
        {
            return false;
        }

        _needsRebuildOnLoad = false;
        return hasRows;
    }
}
