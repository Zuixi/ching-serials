using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using ChingSerials.Core.Storage;

namespace ChingSerials.Core.Mcp;

internal sealed record McpSettingsDocument(McpSettings? Settings, string? ProtectedBearerToken);

/// <summary>
/// Owner of the isolated <c>mcp.json</c> file. Implements cross-process locked read-modify-write,
/// sanitization, DPAPI token protection, and the stale-write guard. It never reads or writes
/// <c>settings.json</c> and never creates <c>mcp.json</c> as a side effect of a read.
/// </summary>
public sealed class McpSettingsStore : IMcpSettingsStore, IDisposable
{
    private static readonly TimeSpan _lockTimeout = TimeSpan.FromSeconds(2);
    private static readonly McpSettingsDocument _emptyDocument = new(null, null);

    private readonly IAtomicJsonStore _jsonStore;
    private readonly string _dataDirectory;
    private readonly string _mcpFilePath;
    private readonly string _lockFilePath;
    private readonly Lock _stateLock = new();
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    private McpSettings _current = McpSettings.Default;
    private string? _protectedToken;
    private string? _decryptedToken;
    private bool _tokenDecryptFailed;
    private long _publishSequence;
    private long _lastRaisedSequence;
    private int _disposed;

    public McpSettingsStore(IStoragePaths storagePaths, IAtomicJsonStore jsonStore)
    {
        ArgumentNullException.ThrowIfNull(storagePaths);
        ArgumentNullException.ThrowIfNull(jsonStore);

        _jsonStore = jsonStore;
        _dataDirectory = storagePaths.DataDirectory;
        _mcpFilePath = storagePaths.McpSettingsFilePath;
        _lockFilePath = _mcpFilePath + ".lock";
    }

    public McpSettings Current
    {
        get
        {
            lock (_stateLock)
            {
                return _current;
            }
        }
    }

    /// <summary>True when the last token read failed DPAPI decryption (copied folder / other user).</summary>
    public bool LastTokenDecryptFailed
    {
        get
        {
            lock (_stateLock)
            {
                return _tokenDecryptFailed;
            }
        }
    }

    public event EventHandler<McpSettings>? Changed;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        McpSettings loaded;
        long sequence;
        await AcquireIoLockAsync(ct).ConfigureAwait(false);
        try
        {
            var (settings, protectedToken) = await ReadDocumentAsync(ct).ConfigureAwait(false);
            loaded = settings;
            sequence = PublishState(settings, protectedToken);
        }
        finally
        {
            ReleaseIoLockSafely();
        }

        RaiseChanged(loaded, sequence);
    }

    public async Task<McpSettings> UpdateAsync(
        Func<McpSettings, McpSettings> update,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        McpSettings updated;
        long sequence;
        await AcquireIoLockAsync(ct).ConfigureAwait(false);
        FileStream? lockFile = null;
        try
        {
            lockFile = await AcquireLockFileAsync(ct).ConfigureAwait(false);

            var (diskSettings, diskToken) = await ReadDocumentAsync(ct).ConfigureAwait(false);
            var baselineRevision = diskSettings.Revision;

            var proposed = update(diskSettings)
                ?? throw new InvalidOperationException("The MCP settings update callback returned null.");

            if (proposed.Revision != baselineRevision)
            {
                throw new InvalidOperationException(
                    "The MCP settings update callback must not modify Revision; the store owns the monotonic revision.");
            }

            updated = Sanitize(proposed) with { Revision = baselineRevision + 1 };
            await WriteDocumentAsync(new McpSettingsDocument(updated, diskToken), ct).ConfigureAwait(false);
            sequence = PublishState(updated, diskToken);
        }
        finally
        {
            lockFile?.Dispose();
            ReleaseIoLockSafely();
        }

        RaiseChanged(updated, sequence);
        return updated;
    }

    public string? GetBearerToken()
    {
        lock (_stateLock)
        {
            if (_decryptedToken is not null)
            {
                return _decryptedToken;
            }

            if (string.IsNullOrWhiteSpace(_protectedToken))
            {
                return null;
            }

            if (McpSecretProtector.TryUnprotect(_protectedToken, out var token) && !string.IsNullOrEmpty(token))
            {
                _decryptedToken = token;
                _tokenDecryptFailed = false;
                return token;
            }

            _tokenDecryptFailed = true;
            return null;
        }
    }

    public async Task<string> RegenerateBearerTokenAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var token = McpSecretProtector.GenerateToken();
        string protectedToken;
        try
        {
            protectedToken = McpSecretProtector.Protect(token);
        }
        catch (CryptographicException ex)
        {
            throw new StorageException(
                StorageErrorKind.IoFailure,
                "Failed to protect the MCP Bearer token with DPAPI.",
                _mcpFilePath,
                ex);
        }

        McpSettings updated;
        long sequence;
        await AcquireIoLockAsync(ct).ConfigureAwait(false);
        FileStream? lockFile = null;
        try
        {
            lockFile = await AcquireLockFileAsync(ct).ConfigureAwait(false);

            var (diskSettings, _) = await ReadDocumentAsync(ct).ConfigureAwait(false);
            updated = Sanitize(diskSettings) with { Revision = diskSettings.Revision + 1 };
            await WriteDocumentAsync(new McpSettingsDocument(updated, protectedToken), ct).ConfigureAwait(false);
            sequence = PublishState(updated, protectedToken);
        }
        finally
        {
            lockFile?.Dispose();
            ReleaseIoLockSafely();
        }

        RaiseChanged(updated, sequence);
        return token;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Wait briefly for an in-flight I/O operation so Dispose does not throw ObjectDisposedException
        // from Release(). Only dispose the semaphore when this call actually owns it: disposing it while
        // a holder/waiter is still active would surface a raw ObjectDisposedException into that caller.
        var acquired = false;
        try
        {
            acquired = _ioLock.Wait(TimeSpan.FromSeconds(2));
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (!acquired)
        {
            return;
        }

        try
        {
            _ioLock.Release();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed by a concurrent Dispose call.
        }

        _ioLock.Dispose();
    }

    internal static McpSettings Sanitize(McpSettings settings)
    {
        var waits = Math.Clamp(settings.MaxConcurrentWaits, 1, 64);
        var perTabCap = Math.Min(16, waits);
        var scope = Enum.IsDefined(settings.Scope) ? settings.Scope : McpAccessScope.PerTab;
        var outputMode = Enum.IsDefined(settings.OutputMode) ? settings.OutputMode : McpOutputMode.Full;
        var httpBindMode = Enum.IsDefined(settings.HttpBindMode) ? settings.HttpBindMode : McpHttpBindMode.Loopback;

        return settings with
        {
            HttpPort = settings.HttpPort is >= 1024 and <= 65_535 ? settings.HttpPort : 11228,
            Revision = Math.Max(0, settings.Revision),
            Scope = scope,
            OutputMode = outputMode,
            DefaultMaxReadBytes = Math.Clamp(settings.DefaultMaxReadBytes, 1_024, 65_536),
            MaxCallsPerSecond = Math.Clamp(settings.MaxCallsPerSecond, 1, 100),
            MaxConcurrentWaits = waits,
            MaxConcurrentWaitsPerTab = Math.Clamp(settings.MaxConcurrentWaitsPerTab, 1, perTabCap),
            MaxSendPayloadBytes = Math.Clamp(settings.MaxSendPayloadBytes, 256, 65_536),
            MaxCaptureMegabytes = Math.Clamp(settings.MaxCaptureMegabytes, 16, 8_192),
            HttpBindMode = httpBindMode,
        };
    }

    private async Task<(McpSettings Settings, string? ProtectedToken)> ReadDocumentAsync(CancellationToken ct)
    {
        var document = await _jsonStore.ReadOrDefaultAsync(
            _mcpFilePath,
            static () => _emptyDocument,
            ct).ConfigureAwait(false);

        var settings = Sanitize(document.Settings ?? McpSettings.Default);
        var protectedToken = string.IsNullOrWhiteSpace(document.ProtectedBearerToken)
            ? null
            : document.ProtectedBearerToken;
        return (settings, protectedToken);
    }

    private async Task WriteDocumentAsync(McpSettingsDocument document, CancellationToken ct)
    {
        if (_jsonStore is AtomicJsonStore)
        {
            // Tighten the temp file's DACL BEFORE File.Move so mcp.json never briefly inherits
            // permissive directory ACLs on NTFS (eliminates post-rename DACL TOCTOU).
            await AtomicJsonStore.WriteInternalAsync(_mcpFilePath, document, TryApplyDaclToPath, ct).ConfigureAwait(false);
        }
        else
        {
            await _jsonStore.WriteAsync(_mcpFilePath, document, ct).ConfigureAwait(false);
            TryApplyDaclToPath(_mcpFilePath);
        }
    }

    private static void TryApplyDaclToPath(string path)
    {
        try
        {
            McpFileSecurity.ApplyCurrentUserOnlyDacl(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or PlatformNotSupportedException or NotSupportedException
            or InvalidOperationException or PrivilegeNotHeldException)
        {
            Trace.TraceWarning(
                $"[ChingSerials.Core.Mcp] Unable to apply the current-user DACL to '{path}': {ex.Message}");
        }
    }

    private void TryApplyLockFileDacl() => TryApplyDaclToPath(_lockFilePath);

    private async Task<FileStream> AcquireLockFileAsync(CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                Directory.CreateDirectory(_dataDirectory);
                var stream = new FileStream(
                    _lockFilePath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 4096,
                    FileOptions.DeleteOnClose);

                // Best-effort: a lock file left behind by a crash could carry a permissive inherited
                // DACL. Tighten it via the path (the handle is open with FileShare.None, but a
                // path-based ACL update still works) without failing the acquisition if that fails.
                TryApplyLockFileDacl();
                return stream;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (Stopwatch.GetElapsedTime(start) >= _lockTimeout)
                {
                    throw new StorageException(
                        StorageErrorKind.IoFailure,
                        $"Timed out after {_lockTimeout.TotalSeconds:0.#}s acquiring the MCP settings lock '{_lockFilePath}'.",
                        _lockFilePath,
                        ex);
                }

                var jitterMs = Random.Shared.Next(5, 26);
                await Task.Delay(jitterMs, ct).ConfigureAwait(false);
            }
        }
    }

    private long PublishState(McpSettings settings, string? protectedToken)
    {
        lock (_stateLock)
        {
            _current = settings;
            _protectedToken = protectedToken;
            _decryptedToken = null;
            _tokenDecryptFailed = false;
            return ++_publishSequence;
        }
    }

    private void RaiseChanged(McpSettings settings, long sequence)
    {
        lock (_stateLock)
        {
            if (sequence < _lastRaisedSequence)
            {
                return;
            }

            _lastRaisedSequence = sequence;
        }

        Changed?.Invoke(this, settings);
    }

    private void ReleaseIoLockSafely()
    {
        try
        {
            _ioLock.Release();
        }
        catch (ObjectDisposedException)
        {
            // Store was disposed concurrently while this call was unwinding.
        }
    }

    /// <summary>
    /// Acquires the serialized I/O lock. A concurrent <see cref="Dispose"/> that disposes the
    /// semaphore while this call waits is translated into <see cref="OperationCanceledException"/>
    /// so shutdown never leaks a raw <see cref="ObjectDisposedException"/> to callers.
    /// </summary>
    private async Task AcquireIoLockAsync(CancellationToken ct)
    {
        try
        {
            await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            throw new OperationCanceledException("The MCP settings store was disposed.");
        }
    }
}
