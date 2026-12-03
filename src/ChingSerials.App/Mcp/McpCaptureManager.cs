using System.Diagnostics;
using System.Text;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;

namespace ChingSerials.App.Mcp;

/// <summary>
/// Sandboxed per-tab MCP captures using a dedicated <c>FileRecorderTap("mcp-capture")</c>
/// (Spec 12 §6.2 row 8): files live only under <c>&lt;DataDirectory&gt;/captures/</c>, one capture per
/// tab, total-quota checked at start and during capture, UNC paths rejected, CurrentUser DACLs
/// applied, and auto-stopped at size/duration/error limits.
/// </summary>
public sealed class McpCaptureManager : IAsyncDisposable
{
    private const string CaptureTapId = "mcp-capture";
    private const int SanitizedNameMaxLength = 128;

    private static readonly HashSet<string> _reservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private readonly IStoragePaths _storagePaths;
    private readonly IMcpSettingsStore _settingsStore;
    private readonly ITabShellCoordinator _coordinator;
    private readonly Action? _onAutoStopped;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, CaptureHandle> _captures = [];
    private readonly Dictionary<Guid, int> _startingTabs = [];
    private bool _disposed;

    public McpCaptureManager(
        IStoragePaths storagePaths,
        IMcpSettingsStore settingsStore,
        ITabShellCoordinator coordinator,
        Action? onAutoStopped = null)
    {
        ArgumentNullException.ThrowIfNull(storagePaths);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(coordinator);

        _storagePaths = storagePaths;
        _settingsStore = settingsStore;
        _coordinator = coordinator;
        _onAutoStopped = onAutoStopped;
    }

    public bool IsActive(Guid tabId)
    {
        lock (_gate)
        {
            return _captures.ContainsKey(tabId);
        }
    }

    public IReadOnlyList<Guid> ActiveTabIds
    {
        get
        {
            lock (_gate)
            {
                return _captures.Keys.ToList();
            }
        }
    }

    public async Task<AgentResult<McpLogResult>> StartAsync(McpLogRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!TryParseFormat(request.Format, out var recordingFormat))
        {
            return AgentResult<McpLogResult>.Fail(
                McpErrorCodes.InvalidArgument,
                "format must be one of raw, text, or hex.");
        }

        if (McpFileSecurity.IsUncOrRemotePath(_storagePaths.CapturesDirectory))
        {
            return AgentResult<McpLogResult>.Fail(
                McpErrorCodes.StorageError,
                "MCP captures are blocked on UNC or remote storage paths.");
        }

        var tab = FindTab(request.TabId);
        if (tab is null)
        {
            return AgentResult<McpLogResult>.Fail(McpErrorCodes.TabNotFound, "The requested tab does not exist.");
        }

        if (tab is IBusMonitorWorkspace && recordingFormat == RecordingFormat.RawBinary)
        {
            return AgentResult<McpLogResult>.Fail(
                McpErrorCodes.InvalidArgument,
                "Bus Monitor captures require format 'text' or 'hex' (raw binary is not supported).");
        }

        var maxMb = Math.Clamp(request.MaxMb, 1, 1_024);
        var maxDurationSeconds = Math.Clamp(request.MaxDurationSeconds, 10, 86_400);

        var existingBytes = MeasureCapturesDirectoryBytes();
        if (existingBytes < 0)
        {
            return AgentResult<McpLogResult>.Fail(
                McpErrorCodes.CaptureLimitExceeded,
                "Unable to measure the MCP captures directory quota.");
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return AgentResult<McpLogResult>.Fail(McpErrorCodes.Cancelled, "Capture manager is shutting down.");
            }

            if (_captures.ContainsKey(request.TabId) || _startingTabs.ContainsKey(request.TabId))
            {
                return AgentResult<McpLogResult>.Fail(
                    McpErrorCodes.CaptureAlreadyActive,
                    "An MCP capture is already active on this tab.");
            }

            // Reserve quota atomically with the in-flight check so two concurrent starts cannot both
            // pass a stale TOCTOU quota check and overshoot MaxCaptureMegabytes.
            var quotaBytes = GetQuotaBytes();
            long reservedBytes = 0;
            foreach (var active in _captures.Values)
            {
                reservedBytes += (long)active.MaxMb * 1024 * 1024;
            }

            foreach (var pendingMb in _startingTabs.Values)
            {
                reservedBytes += (long)pendingMb * 1024 * 1024;
            }

            if (existingBytes + reservedBytes + ((long)maxMb * 1024 * 1024) > quotaBytes)
            {
                return AgentResult<McpLogResult>.Fail(
                    McpErrorCodes.CaptureLimitExceeded,
                    "The MCP capture quota would be exceeded.");
            }

            _startingTabs[request.TabId] = maxMb;
        }

        try
        {
            string filePath;
            try
            {
                filePath = BuildFilePath(request.FileName, request.TabId, recordingFormat);
                if (File.Exists(filePath))
                {
                    return AgentResult<McpLogResult>.Fail(
                        McpErrorCodes.StorageError,
                        "A capture file with that name already exists.");
                }

                Directory.CreateDirectory(_storagePaths.CapturesDirectory);
                McpFileSecurity.ApplyCurrentUserOnlyDaclToDirectory(_storagePaths.CapturesDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return AgentResult<McpLogResult>.Fail(McpErrorCodes.StorageError, ex.Message);
            }

#pragma warning disable CA2000 // Ownership transfers to the CaptureHandle that owns the recorder lifetime.
            var recorder = new FileRecorderTap(CaptureTapId);
#pragma warning restore CA2000
            try
            {
                AttachTab(tab, recorder);
                if (tab is IBusMonitorWorkspace bus)
                {
                    await recorder
                        .StartAsync(
                            filePath,
                            recordingFormat,
                            TextEncodingKind.Utf8,
                            bus.AliasA,
                            bus.AliasB,
                            createNew: true,
                            ct)
                        .ConfigureAwait(false);
                }
                else
                {
                    await recorder
                        .StartAsync(filePath, recordingFormat, TextEncodingKind.Utf8, createNew: true, ct)
                        .ConfigureAwait(false);
                }

                McpFileSecurity.ApplyCurrentUserOnlyDacl(filePath);
            }
            catch (Exception ex)
            {
                DetachTab(tab, recorder.Id);
                await SafeDisposeAsync(recorder).ConfigureAwait(false);
                return ex is OperationCanceledException
                    ? AgentResult<McpLogResult>.Fail(McpErrorCodes.Cancelled, "Capture start was cancelled.")
                    : AgentResult<McpLogResult>.Fail(McpErrorCodes.StorageError, ex.Message);
            }

            var handle = new CaptureHandle(
                request.TabId,
                recorder,
                filePath,
                DateTimeOffset.UtcNow,
                maxMb,
                maxDurationSeconds);
            handle.MonitorCts = new CancellationTokenSource();

            var disposedMidStart = false;
            lock (_gate)
            {
                _startingTabs.Remove(request.TabId);
                if (_disposed)
                {
                    disposedMidStart = true;
                }
                else
                {
                    _captures[request.TabId] = handle;
                }
            }

            if (disposedMidStart)
            {
                await FinishAsync(handle, "capture_stop", CancellationToken.None).ConfigureAwait(false);
                return AgentResult<McpLogResult>.Fail(McpErrorCodes.Cancelled, "Capture manager is shutting down.");
            }

            handle.MonitorTask = Task.Run(() => MonitorAsync(handle), CancellationToken.None);

            return AgentResult<McpLogResult>.Ok(new McpLogResult(
                request.TabId,
                "capture_start",
                CaptureActive: true,
                FilePath: filePath,
                CaptureBytes: 0,
                CaptureDurationMs: 0));
        }
        finally
        {
            lock (_gate)
            {
                _startingTabs.Remove(request.TabId);
            }
        }
    }

    public async Task<AgentResult<McpLogResult>> StopAsync(Guid tabId, CancellationToken ct)
    {
        var handle = RemoveHandle(tabId);
        if (handle is null)
        {
            return AgentResult<McpLogResult>.Fail(
                McpErrorCodes.CaptureNotActive,
                "No MCP capture is active on this tab.");
        }

        return AgentResult<McpLogResult>.Ok(await FinishAsync(handle, "capture_stop", ct).ConfigureAwait(false));
    }

    public AgentResult<McpLogResult> GetStatus(Guid tabId)
    {
        CaptureHandle? handle;
        lock (_gate)
        {
            _captures.TryGetValue(tabId, out handle);
        }

        if (handle is null)
        {
            return AgentResult<McpLogResult>.Ok(new McpLogResult(
                tabId,
                "capture_status",
                CaptureActive: false));
        }

        return AgentResult<McpLogResult>.Ok(new McpLogResult(
            tabId,
            "capture_status",
            CaptureActive: handle.Recorder.IsRecording,
            FilePath: handle.FilePath,
            CaptureBytes: handle.Recorder.WrittenBytes,
            CaptureDurationMs: (long)(DateTimeOffset.UtcNow - handle.StartedAt).TotalMilliseconds));
    }

    public async Task StopAllAsync(CancellationToken ct = default)
    {
        CaptureHandle[] handles;
        lock (_gate)
        {
            handles = [.. _captures.Values];
            _captures.Clear();
        }

        foreach (var handle in handles)
        {
            await FinishAsync(handle, "capture_stop", ct).ConfigureAwait(false);
        }
    }

    public async Task StopForTabAsync(Guid tabId, CancellationToken ct = default)
    {
        var handle = RemoveHandle(tabId);
        if (handle is not null)
        {
            await FinishAsync(handle, "capture_stop", ct).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        await StopAllAsync().ConfigureAwait(false);
    }

    private async Task<McpLogResult> FinishAsync(CaptureHandle handle, string action, CancellationToken ct)
    {
        CancelMonitor(handle);
        try
        {
            await handle.Recorder.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Trace.TraceWarning($"[MCP] Capture stop failed for '{handle.FilePath}': {ex.Message}");
        }

        var tab = FindTab(handle.TabId);
        if (tab is not null)
        {
            DetachTab(tab, handle.Recorder.Id);
        }

        var bytes = handle.Recorder.WrittenBytes;
        await SafeDisposeAsync(handle.Recorder).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        return new McpLogResult(
            handle.TabId,
            action,
            CaptureActive: false,
            FilePath: handle.FilePath,
            CaptureBytes: bytes,
            CaptureDurationMs: (long)(DateTimeOffset.UtcNow - handle.StartedAt).TotalMilliseconds);
    }

    private async Task MonitorAsync(CaptureHandle handle)
    {
        var token = handle.MonitorCts?.Token ?? CancellationToken.None;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), token).ConfigureAwait(false);

                var quotaBytes = GetQuotaBytes();
                var stoppedOnError = !handle.Recorder.IsRecording;
                var tooLarge = handle.Recorder.WrittenBytes >= (long)handle.MaxMb * 1024 * 1024;
                var tooLong = DateTimeOffset.UtcNow - handle.StartedAt
                    >= TimeSpan.FromSeconds(handle.MaxDurationSeconds);
                var dirQuotaHit = MeasureCapturesDirectoryBytes() >= quotaBytes;

                if (!stoppedOnError && !tooLarge && !tooLong && !dirQuotaHit)
                {
                    continue;
                }

                var removed = RemoveHandle(handle.TabId);
                if (removed is not null)
                {
                    await FinishAsync(removed, "capture_stop", CancellationToken.None).ConfigureAwait(false);
                    _onAutoStopped?.Invoke();
                }

                return;
            }
        }
        catch (OperationCanceledException)
        {
            // Normal stop.
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[MCP] Capture monitor for '{handle.FilePath}' failed: {ex.Message}");
        }
    }

    private CaptureHandle? RemoveHandle(Guid tabId)
    {
        lock (_gate)
        {
            if (!_captures.Remove(tabId, out var handle))
            {
                return null;
            }

            return handle;
        }
    }

    private static void CancelMonitor(CaptureHandle handle)
    {
        try
        {
            handle.MonitorCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }
        finally
        {
            handle.MonitorCts?.Dispose();
            handle.MonitorCts = null;
        }
    }

    private string BuildFilePath(string? requestedName, Guid tabId, RecordingFormat format)
    {
        var name = SanitizeName(requestedName);
        if (string.IsNullOrWhiteSpace(name))
        {
            var ext = format switch
            {
                RecordingFormat.TimestampedTextLog => ".txt",
                RecordingFormat.TimestampedHexLog => ".hex",
                _ => ".bin",
            };
            name = $"mcp-capture-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss-fff}-{tabId.ToString("N")[..4]}{ext}";
        }

        var capturesRoot = Path.GetFullPath(_storagePaths.CapturesDirectory);
        var fullPath = Path.GetFullPath(Path.Combine(capturesRoot, name));
        var prefix = capturesRoot.EndsWith(Path.DirectorySeparatorChar)
            ? capturesRoot
            : capturesRoot + Path.DirectorySeparatorChar;

        if (!fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("The capture file name escapes the captures directory.");
        }

        return fullPath;
    }

    private static string SanitizeName(string? requestedName)
    {
        if (string.IsNullOrWhiteSpace(requestedName))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(Math.Min(requestedName.Length, SanitizedNameMaxLength));
        foreach (var character in requestedName)
        {
            if (builder.Length >= SanitizedNameMaxLength)
            {
                break;
            }

            builder.Append(char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-'
                ? character
                : '_');
        }

        var sanitized = builder.ToString().Trim('.', '_', '-');
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return string.Empty;
        }

        var stem = Path.GetFileNameWithoutExtension(sanitized);
        if (_reservedWindowsNames.Contains(sanitized) || _reservedWindowsNames.Contains(stem))
        {
            sanitized = "_" + sanitized;
        }

        return sanitized;
    }

    private long GetQuotaBytes() =>
        (long)Math.Clamp(_settingsStore.Current.MaxCaptureMegabytes, 16, 8_192) * 1024 * 1024;

    private long MeasureCapturesDirectoryBytes()
    {
        if (!Directory.Exists(_storagePaths.CapturesDirectory))
        {
            return 0;
        }

        var total = 0L;
        try
        {
            foreach (var file in Directory.EnumerateFiles(_storagePaths.CapturesDirectory))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch (IOException)
                {
                    // File disappeared mid-scan.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return -1;
        }

        return total;
    }

    private static bool TryParseFormat(string? format, out RecordingFormat recordingFormat)
    {
        switch (format?.Trim().ToLowerInvariant())
        {
            case "raw" or null or "":
                recordingFormat = RecordingFormat.RawBinary;
                return true;
            case "text":
                recordingFormat = RecordingFormat.TimestampedTextLog;
                return true;
            case "hex":
                recordingFormat = RecordingFormat.TimestampedHexLog;
                return true;
            default:
                recordingFormat = default;
                return false;
        }
    }

    private ITabWorkspaceBase? FindTab(Guid tabId)
    {
        try
        {
            return _coordinator.OpenTabs.FirstOrDefault(tab => tab.TabId == tabId);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    private static void AttachTab(ITabWorkspaceBase tab, FileRecorderTap recorder)
    {
        switch (tab)
        {
            case ISessionWorkspace serial:
                serial.Session.AttachTap(recorder);
                break;
            case IBusMonitorWorkspace bus:
                bus.MonitorSession.AttachTap(recorder);
                break;
            default:
                throw new InvalidOperationException("The tab cannot host a capture recorder.");
        }
    }

    private static void DetachTab(ITabWorkspaceBase tab, string tapId)
    {
        try
        {
            switch (tab)
            {
                case ISessionWorkspace serial:
                    serial.Session.DetachTap(tapId);
                    break;
                case IBusMonitorWorkspace bus:
                    bus.MonitorSession.DetachTap(tapId);
                    break;
            }
        }
        catch (ObjectDisposedException)
        {
            // The tab was closed while the capture was stopping.
        }
    }

    private static async Task SafeDisposeAsync(FileRecorderTap recorder)
    {
        try
        {
            await recorder.DisposeAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }
    }

    private sealed class CaptureHandle(
        Guid tabId,
        FileRecorderTap recorder,
        string filePath,
        DateTimeOffset startedAt,
        int maxMb,
        int maxDurationSeconds)
    {
        public Guid TabId { get; } = tabId;

        public FileRecorderTap Recorder { get; } = recorder;

        public string FilePath { get; } = filePath;

        public DateTimeOffset StartedAt { get; } = startedAt;

        public int MaxMb { get; } = maxMb;

        public int MaxDurationSeconds { get; } = maxDurationSeconds;

        public CancellationTokenSource? MonitorCts { get; set; }

        public Task? MonitorTask { get; set; }
    }
}
