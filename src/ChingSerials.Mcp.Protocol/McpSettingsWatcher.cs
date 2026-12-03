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
/// Watches the isolated <c>mcp.json</c> file and raises a debounced change notification whose
/// slice flags tell listeners which subsystem must restart (Spec 12 §2.1).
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

    private readonly CancellationTokenSource _stopCts = new();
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
    /// Starts watching. Safe when the data directory does not exist yet: a background poll creates
    /// the watcher as soon as the directory appears.
    /// </summary>
    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
            {
                return;
            }

            _started = true;
            _lastSettings = _store.Current;
            _lastBearerToken = _store.GetBearerToken();
            _lastObservedWriteUtc = TryGetLastWriteUtc();
        }

        TryCreateWatcher();
        _directoryWatchTask = Task.Run(() => EnsureDirectoryWatcherAsync(_stopCts.Token));
    }

    public void Stop()
    {
        FileSystemWatcher? watcher;
        CancellationTokenSource? debounce;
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
        }

        try
        {
            debounce?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // A reload already completed and released this debounce.
        }

        DisposeWatcher(watcher);
        _stopCts.Cancel();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        Stop();
        _stopCts.Dispose();
        _reloadLock.Dispose();
    }

    private async Task EnsureDirectoryWatcherAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (Directory.Exists(_directory))
                {
                    TryCreateWatcher();

                    // Fallback for FileSystemWatcher races (atomic rename, buffer overflow):
                    // a changed timestamp re-triggers the same debounced reload.
                    var lastWrite = TryGetLastWriteUtc();
                    var changed = false;
                    if (lastWrite != default)
                    {
                        lock (_gate)
                        {
                            if (lastWrite != _lastObservedWriteUtc)
                            {
                                _lastObservedWriteUtc = lastWrite;
                                changed = true;
                            }
                        }
                    }

                    if (changed)
                    {
                        TriggerDebounce();
                    }
                }

                await Task.Delay(_directoryPollInterval, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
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

    private void TryCreateWatcher()
    {
        if (!Directory.Exists(_directory))
        {
            return;
        }

        lock (_gate)
        {
            if (_watcher is not null || _disposed || !_started)
            {
                return;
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
                watcher.Renamed += OnFileEvent;
                watcher.EnableRaisingEvents = true;
                _watcher = watcher;
                watcher = null;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
            {
                Trace.TraceWarning($"[MCP] Unable to watch '{_filePath}': {ex.Message}");
            }
            finally
            {
                watcher?.Dispose();
            }
        }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e) => TriggerDebounce();

    private void TriggerDebounce()
    {
        CancellationTokenSource debounce;
        lock (_gate)
        {
            if (!_started || _disposed)
            {
                return;
            }

            _debounceCts?.Cancel();
            debounce = new CancellationTokenSource();
            _debounceCts = debounce;
        }

        _ = DebouncedReloadAsync(debounce);
    }

    private async Task DebouncedReloadAsync(CancellationTokenSource debounce)
    {
        try
        {
            await Task.Delay(_debounce, debounce.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            debounce.Dispose();
            return;
        }

        try
        {
            await ReloadAsync().ConfigureAwait(false);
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

    private async Task ReloadAsync()
    {
        await _reloadLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await ReloadCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _lastObservedWriteUtc = TryGetLastWriteUtc();
            }

            _reloadLock.Release();
        }
    }

    private async Task ReloadCoreAsync()
    {
        try
        {
            await _store.LoadAsync().ConfigureAwait(false);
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

    private static void DisposeWatcher(FileSystemWatcher? watcher)
    {
        if (watcher is null)
        {
            return;
        }

        watcher.EnableRaisingEvents = false;
        watcher.Dispose();
    }
}
