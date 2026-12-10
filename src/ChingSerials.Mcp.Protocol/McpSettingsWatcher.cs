using System.Diagnostics;
using ChingSerials.Core.Mcp;

namespace ChingSerials.Mcp.Protocol;

/// <summary>Value-equality diff of two <see cref="McpSettings"/> snapshots by restart slice.</summary>
public sealed record McpSettingsChange(
    McpSettings Settings,
    bool PipeChanged,
    bool HttpChanged,
    bool PolicyChanged);

/// <summary>
/// Watches the isolated <c>mcp.json</c> file using an event-driven <see cref="FileSystemWatcher"/>
/// with zero steady-state polling (ADR-0010 Z9). A fallback poll runs only while the directory does
/// not exist yet or after a <see cref="FileSystemWatcher.Error"/> until the watcher re-attaches.
/// </summary>
public sealed class McpSettingsWatcher : IDisposable
{
    private static readonly TimeSpan _directoryPollInterval = TimeSpan.FromMilliseconds(500);

    private readonly string _filePath;
    private readonly string _directory;
    private readonly string _fileName;
    private readonly IMcpSettingsStore _store;
    private readonly TimeSpan _debounce;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _reloadLock = new(1, 1);

    private CancellationTokenSource? _stopCts;
    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _debounceCts;
    private Task? _directoryWatchTask;
    private DateTime _lastObservedWriteUtc;
    private McpSettings _lastSettings;
    private string? _lastBearerToken;
    private bool _started;
    private bool _disposed;

    public McpSettingsWatcher(
        string mcpFilePath,
        IMcpSettingsStore store,
        TimeSpan? debounce = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mcpFilePath);
        ArgumentNullException.ThrowIfNull(store);

        _filePath = Path.GetFullPath(mcpFilePath);
        _directory = Path.GetDirectoryName(_filePath)
            ?? throw new ArgumentException("The MCP settings path has no directory.", nameof(mcpFilePath));
        _fileName = Path.GetFileName(_filePath);
        _store = store;
        _debounce = debounce ?? TimeSpan.FromMilliseconds(200);
        _lastSettings = store.Current;
        _lastBearerToken = store.GetBearerToken();
    }

    public event EventHandler<McpSettingsChange>? Changed;

    /// <summary>
    /// Starts watching. When the directory already exists, only an event-driven
    /// <see cref="FileSystemWatcher"/> is created (no polling timer). When the directory does not
    /// exist yet, a fallback loop waits until the directory appears, attaches the watcher, and exits.
    /// </summary>
    public void Start()
    {
        CancellationToken stopToken;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
            {
                return;
            }

            // Retire the previous stop source only after its recovery task has finished. Disposing it
            // eagerly can surface ObjectDisposedException inside a still-running Task.Delay.
            RetireStopSource(_stopCts, _directoryWatchTask);
            _directoryWatchTask = null;
            _stopCts = new CancellationTokenSource();
            stopToken = _stopCts.Token;
            _started = true;
            _lastSettings = _store.Current;
            _lastBearerToken = _store.GetBearerToken();
            _lastObservedWriteUtc = TryGetLastWriteUtc();
        }

        if (!TryCreateWatcher())
        {
            StartRecoveryPoll(stopToken);
        }
    }

    public void Stop()
    {
        FileSystemWatcher? watcher;
        CancellationTokenSource? debounce;
        CancellationTokenSource? stopCts;
        lock (_gate)
        {
            if (!_started)
            {
                return;
            }

            _started = false;
            watcher = _watcher;
            _watcher = null;
            debounce = _debounceCts;
            _debounceCts = null;
            stopCts = _stopCts;
        }

        CancelSafe(debounce);
        DisposeWatcher(watcher);
        CancelSafe(stopCts);
    }

    public void Dispose()
    {
        Task? watchTask;
        CancellationTokenSource? stopCts;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            watchTask = _directoryWatchTask;
            stopCts = _stopCts;
        }

        Stop();

        if (watchTask is not null)
        {
            try
            {
                watchTask.Wait(TimeSpan.FromMilliseconds(250));
            }
            catch (AggregateException)
            {
                // Expected on cancellation.
            }
        }

        // Let the recovery task own its stop source when it is still unwinding; otherwise dispose now.
        RetireStopSource(stopCts, watchTask);
        _reloadLock.Dispose();
    }

    private void StartRecoveryPoll(CancellationToken token)
    {
        lock (_gate)
        {
            if (!_started || _disposed || (_directoryWatchTask is { IsCompleted: false }))
            {
                return;
            }

            var task = Task.Run(() => EnsureDirectoryWatcherAsync(token), CancellationToken.None);
            _directoryWatchTask = task;
            ObserveTask(task);
        }
    }

    private async Task EnsureDirectoryWatcherAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (Directory.Exists(_directory) && TryCreateWatcher())
                {
                    // Catch up any change that happened before the watcher attached, then exit:
                    // steady-state operation uses zero polling.
                    CheckTimestampChangedAndTrigger();
                    return;
                }

                await Task.Delay(_directoryPollInterval, token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Normal shutdown, including a stop source disposed concurrently by Start/Dispose.
        }
    }

    private void CheckTimestampChangedAndTrigger()
    {
        var lastWrite = TryGetLastWriteUtc();
        var changed = false;
        lock (_gate)
        {
            if (lastWrite != _lastObservedWriteUtc)
            {
                _lastObservedWriteUtc = lastWrite;
                changed = true;
            }
        }

        if (changed)
        {
            TriggerDebounce();
        }
    }

    private DateTime TryGetLastWriteUtc()
    {
        try
        {
            return File.Exists(_filePath) ? File.GetLastWriteTimeUtc(_filePath) : default;
        }
        catch (IOException)
        {
            return default;
        }
        catch (UnauthorizedAccessException)
        {
            return default;
        }
    }

    private bool TryCreateWatcher()
    {
        if (!Directory.Exists(_directory))
        {
            return false;
        }

        lock (_gate)
        {
            if (_disposed || !_started)
            {
                return false;
            }

            if (_watcher is not null)
            {
                return true;
            }

            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(_directory, _fileName)
                {
                    NotifyFilter = NotifyFilters.LastWrite
                        | NotifyFilters.FileName
                        | NotifyFilters.Size
                        | NotifyFilters.CreationTime,
                    IncludeSubdirectories = false,
                };
                watcher.Changed += OnFileEvent;
                watcher.Created += OnFileEvent;
                watcher.Deleted += OnFileEvent;
                watcher.Renamed += OnFileEvent;
                watcher.Error += OnWatcherError;
                watcher.EnableRaisingEvents = true;
                _watcher = watcher;
                watcher = null;
                return true;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
            {
                Trace.TraceWarning($"[MCP] Unable to watch '{_filePath}': {ex.Message}");
                return false;
            }
            finally
            {
                watcher?.Dispose();
            }
        }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e) => TriggerDebounce();

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        Trace.TraceWarning($"[MCP] FileSystemWatcher error for '{_filePath}': {e.GetException().Message}");

        FileSystemWatcher? broken;
        CancellationToken stopToken;
        lock (_gate)
        {
            if (!_started || _disposed || _stopCts is null)
            {
                return;
            }

            broken = _watcher;
            _watcher = null;
            stopToken = _stopCts.Token;
        }

        DisposeWatcher(broken);
        TriggerDebounce();

        if (!TryCreateWatcher())
        {
            StartRecoveryPoll(stopToken);
        }
    }

    private void TriggerDebounce()
    {
        CancellationTokenSource debounce;
        CancellationToken stopToken;
        lock (_gate)
        {
            if (!_started || _disposed || _stopCts is null)
            {
                return;
            }

            stopToken = _stopCts.Token;
            CancelSafe(_debounceCts);
            debounce = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
            _debounceCts = debounce;
        }

        _ = DebouncedReloadAsync(debounce, stopToken);
    }

    private async Task DebouncedReloadAsync(CancellationTokenSource debounce, CancellationToken stopToken)
    {
        try
        {
            await Task.Delay(_debounce, debounce.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            debounce.Dispose();
            return;
        }

        try
        {
            await ReloadAsync(stopToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_debounceCts, debounce))
                {
                    _debounceCts = null;
                }
            }

            debounce.Dispose();
        }
    }

    private async Task ReloadAsync(CancellationToken stopToken)
    {
        try
        {
            await _reloadLock.WaitAsync(stopToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (!stopToken.IsCancellationRequested)
            {
                await ReloadCoreAsync(stopToken).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_gate)
            {
                _lastObservedWriteUtc = TryGetLastWriteUtc();
            }

            try
            {
                _reloadLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // Disposed concurrently.
            }
        }
    }

    private async Task ReloadCoreAsync(CancellationToken stopToken)
    {
        try
        {
            await _store.LoadAsync(stopToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Trace.TraceWarning($"[MCP] Debounced settings reload failed: {ex.Message}");
            return;
        }

        var settings = _store.Current;
        var bearerToken = _store.GetBearerToken();

        McpSettings previous;
        string? previousToken;
        lock (_gate)
        {
            previous = _lastSettings;
            previousToken = _lastBearerToken;
            _lastSettings = settings;
            _lastBearerToken = bearerToken;
        }

        var pipeChanged = previous.IsEnabled != settings.IsEnabled
            || previous.IsEmergencyPaused != settings.IsEmergencyPaused;

        var httpChanged = previous.IsEnabled != settings.IsEnabled
            || previous.EnableHttpTransport != settings.EnableHttpTransport
            || previous.HttpPort != settings.HttpPort
            || previous.HttpBindMode != settings.HttpBindMode
            || !string.Equals(previousToken, bearerToken, StringComparison.Ordinal);

        var policyChanged = previous.Scope != settings.Scope
            || previous.AllowRead != settings.AllowRead
            || previous.AllowWrite != settings.AllowWrite
            || previous.AllowHardwareControl != settings.AllowHardwareControl
            || previous.AllowCapture != settings.AllowCapture
            || previous.OutputMode != settings.OutputMode
            || previous.AutoLaunchGui != settings.AutoLaunchGui
            || previous.AutoLaunchGuiMinimized != settings.AutoLaunchGuiMinimized
            || previous.DefaultMaxReadBytes != settings.DefaultMaxReadBytes
            || previous.MaxCallsPerSecond != settings.MaxCallsPerSecond
            || previous.MaxConcurrentWaits != settings.MaxConcurrentWaits
            || previous.MaxConcurrentWaitsPerTab != settings.MaxConcurrentWaitsPerTab
            || previous.MaxSendPayloadBytes != settings.MaxSendPayloadBytes
            || previous.MaxCaptureMegabytes != settings.MaxCaptureMegabytes;

        if (pipeChanged || httpChanged || policyChanged)
        {
            Changed?.Invoke(this, new McpSettingsChange(settings, pipeChanged, httpChanged, policyChanged));
        }
    }

    private static void CancelSafe(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }
    }

    /// <summary>
    /// Cancels a stop source and disposes it only once the recovery task that uses it has completed
    /// (or immediately when no task is running), so a concurrent <c>Task.Delay</c> never observes a
    /// disposed <see cref="CancellationTokenSource"/>.
    /// </summary>
    private static void RetireStopSource(CancellationTokenSource? cts, Task? watchTask)
    {
        if (cts is null)
        {
            return;
        }

        CancelSafe(cts);

        if (watchTask is null || watchTask.IsCompleted)
        {
            cts.Dispose();
            return;
        }

        _ = watchTask.ContinueWith(
            static (_, state) => ((CancellationTokenSource)state!).Dispose(),
            cts,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>Marks a faulted recovery task observed so no unobserved exception can escape.</summary>
    private static void ObserveTask(Task task)
    {
        _ = task.ContinueWith(
            static faulted => _ = faulted.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void DisposeWatcher(FileSystemWatcher? watcher)
    {
        if (watcher is null)
        {
            return;
        }

        try
        {
            watcher.EnableRaisingEvents = false;
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        watcher.Dispose();
    }
}
