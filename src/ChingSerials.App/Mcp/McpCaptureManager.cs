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
/// tab, total-quota checked at start, and auto-stopped at the size/duration limits.
/// </summary>
public sealed class McpCaptureManager : IAsyncDisposable
{
    private const string CaptureTapId = "mcp-capture";
    private const int SanitizedNameMaxLength = 128;

    private readonly IStoragePaths _storagePaths;
    private readonly IMcpSettingsStore _settingsStore;
    private readonly ITabShellCoordinator _coordinator;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, CaptureHandle> _captures = [];
    private bool _disposed;

    public McpCaptureManager(
        IStoragePaths storagePaths,
        IMcpSettingsStore settingsStore,
        ITabShellCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(storagePaths);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(coordinator);

        _storagePaths = storagePaths;
        _settingsStore = settingsStore;
        _coordinator = coordinator;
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

        if (IsActive(request.TabId))
        {
            return AgentResult<McpLogResult>.Fail(
                McpErrorCodes.CaptureAlreadyActive,
                "An MCP capture is already active on this tab.");
        }

        var tab = FindTab(request.TabId);
        if (tab is null)
        {
            return AgentResult<McpLogResult>.Fail(McpErrorCodes.TabNotFound, "The requested tab does not exist.");
        }

        string filePath;
        try
        {
            Directory.CreateDirectory(_storagePaths.CapturesDirectory);
            filePath = BuildFilePath(request.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return AgentResult<McpLogResult>.Fail(McpErrorCodes.StorageError, ex.Message);
        }

        var maxMb = Math.Clamp(request.MaxMb, 1, 1_024);
        var maxDurationSeconds = Math.Clamp(request.MaxDurationSeconds, 10, 86_400);
        if (ExceedsQuota(maxMb))
        {
            return AgentResult<McpLogResult>.Fail(
                McpErrorCodes.CaptureLimitExceeded,
                "The MCP capture quota would be exceeded.");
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
                    .StartAsync(filePath, recordingFormat, TextEncodingKind.Utf8, bus.AliasA, bus.AliasB, ct)
                    .ConfigureAwait(false);
            }
            else
            {
                await recorder
                    .StartAsync(filePath, recordingFormat, TextEncodingKind.Utf8, ct)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            DetachTab(tab, recorder.Id);
            await SafeDisposeAsync(recorder).ConfigureAwait(false);
            return ex is StorageException storage
                ? AgentResult<McpLogResult>.Fail(McpErrorCodes.StorageError, storage.Message)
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
        lock (_gate)
        {
            _captures[request.TabId] = handle;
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
            CaptureActive: true,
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

                var tooLarge = handle.Recorder.WrittenBytes >= (long)handle.MaxMb * 1024 * 1024;
                var tooLong = DateTimeOffset.UtcNow - handle.StartedAt
                    >= TimeSpan.FromSeconds(handle.MaxDurationSeconds);
                if (!tooLarge && !tooLong)
                {
                    continue;
                }

                var removed = RemoveHandle(handle.TabId);
                if (removed is not null)
                {
                    await FinishAsync(removed, "capture_stop", CancellationToken.None).ConfigureAwait(false);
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

    private string BuildFilePath(string? requestedName)
    {
        var name = SanitizeName(requestedName);
        if (string.IsNullOrWhiteSpace(name))
        {
            name = $"mcp-capture-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.log";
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

        return builder.ToString().Trim('.', '_', '-');
    }

    private bool ExceedsQuota(int maxMb)
    {
        var quotaBytes = (long)Math.Clamp(_settingsStore.Current.MaxCaptureMegabytes, 16, 8_192) * 1024 * 1024;
        var existingBytes = 0L;

        try
        {
            foreach (var file in Directory.EnumerateFiles(_storagePaths.CapturesDirectory))
            {
                existingBytes += new FileInfo(file).Length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }

        return existingBytes + ((long)maxMb * 1024 * 1024) > quotaBytes;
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
