using System.Diagnostics;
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
    private const string FileName = "mcp.json";
    private const string LockFileName = "mcp.json.lock";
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

    public McpSettingsStore(IStoragePaths storagePaths, IAtomicJsonStore jsonStore)
    {
        ArgumentNullException.ThrowIfNull(storagePaths);
        ArgumentNullException.ThrowIfNull(jsonStore);

        _jsonStore = jsonStore;
        _dataDirectory = storagePaths.DataDirectory;
        _mcpFilePath = Path.Combine(_dataDirectory, FileName);
        _lockFilePath = Path.Combine(_dataDirectory, LockFileName);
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
        McpSettings loaded;
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (settings, protectedToken) = await ReadDocumentAsync(ct).ConfigureAwait(false);
            loaded = settings;
            PublishState(settings, protectedToken);
        }
        finally
        {
            _ioLock.Release();
        }

        RaiseChanged(loaded);
    }

    public async Task<McpSettings> UpdateAsync(
        Func<McpSettings, McpSettings> update,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);

        McpSettings updated;
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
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
            PublishState(updated, diskToken);
        }
        finally
        {
            lockFile?.Dispose();
            _ioLock.Release();
        }

        RaiseChanged(updated);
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
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        FileStream? lockFile = null;
        try
        {
            lockFile = await AcquireLockFileAsync(ct).ConfigureAwait(false);

            var (diskSettings, _) = await ReadDocumentAsync(ct).ConfigureAwait(false);
            updated = Sanitize(diskSettings) with { Revision = diskSettings.Revision + 1 };
            await WriteDocumentAsync(new McpSettingsDocument(updated, protectedToken), ct).ConfigureAwait(false);
            PublishState(updated, protectedToken);
        }
        finally
        {
            lockFile?.Dispose();
            _ioLock.Release();
        }

        RaiseChanged(updated);
        return token;
    }

    public void Dispose() => _ioLock.Dispose();

    internal static McpSettings Sanitize(McpSettings settings)
    {
        var waits = Math.Clamp(settings.MaxConcurrentWaits, 1, 64);
        var perTabCap = Math.Min(16, waits);
        var scope = Enum.IsDefined(settings.Scope) ? settings.Scope : McpAccessScope.PerTab;
        var outputMode = Enum.IsDefined(settings.OutputMode) ? settings.OutputMode : McpOutputMode.Full;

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
        await _jsonStore.WriteAsync(_mcpFilePath, document, ct).ConfigureAwait(false);
        TryApplyFileDacl();
    }

    private void TryApplyFileDacl()
    {
        try
        {
            McpFileSecurity.ApplyCurrentUserOnlyDacl(_mcpFilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or PlatformNotSupportedException or InvalidOperationException)
        {
            Trace.TraceWarning(
                $"[ChingSerials.Core.Mcp] Unable to apply the current-user DACL to '{_mcpFilePath}': {ex.Message}");
        }
    }

    private void TryApplyLockFileDacl()
    {
        try
        {
            McpFileSecurity.ApplyCurrentUserOnlyDacl(_lockFilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or PlatformNotSupportedException or InvalidOperationException)
        {
            Trace.TraceWarning(
                $"[ChingSerials.Core.Mcp] Unable to apply the current-user DACL to '{_lockFilePath}': {ex.Message}");
        }
    }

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

    private void PublishState(McpSettings settings, string? protectedToken)
    {
        lock (_stateLock)
        {
            _current = settings;
            _protectedToken = protectedToken;
            _decryptedToken = null;
            _tokenDecryptFailed = false;
        }
    }

    private void RaiseChanged(McpSettings settings) => Changed?.Invoke(this, settings);
}
