using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace ChingSerials.Core.Storage;

public sealed class AtomicJsonStore : IAtomicJsonStore
{
    private const int CurrentSchemaVersion = 1;
    private const int MaxRetryAttempts = 5;
    private const int InitialRetryDelayMs = 20;

    private static readonly JsonSerializerOptions _serializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
        TypeInfoResolver = JsonTypeInfoResolver.Combine(
            StorageJsonContext.Default,
            new DefaultJsonTypeInfoResolver()),
    };

    public async Task<T> ReadOrDefaultAsync<T>(string filePath, Func<T> defaultFactory, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(defaultFactory);

        if (!File.Exists(filePath))
        {
            return defaultFactory();
        }

        for (var attempt = 0; attempt < MaxRetryAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                await using var stream = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 4096,
                    useAsync: true);

                if (stream.Length == 0)
                {
                    BackupCorruptFile(filePath);
                    return defaultFactory();
                }

                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                var root = document.RootElement;

                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("schemaVersion", out _)
                    && root.TryGetProperty("data", out var dataElement))
                {
                    var unwrapped = dataElement.Deserialize<T>(_serializerOptions);
                    return unwrapped is not null ? unwrapped : defaultFactory();
                }

                var direct = root.Deserialize<T>(_serializerOptions);
                return direct is not null ? direct : defaultFactory();
            }
            catch (FileNotFoundException)
            {
                return defaultFactory();
            }
            catch (DirectoryNotFoundException)
            {
                return defaultFactory();
            }
            catch (JsonException ex)
            {
                Trace.TraceWarning($"[ChingSerials.Core.Storage] Corrupt JSON in '{filePath}': {ex.Message}");
                BackupCorruptFile(filePath);
                return defaultFactory();
            }
            catch (IOException) when (attempt < MaxRetryAttempts - 1)
            {
                await Task.Delay(InitialRetryDelayMs << attempt, ct);
            }
            catch (UnauthorizedAccessException) when (attempt < MaxRetryAttempts - 1)
            {
                await Task.Delay(InitialRetryDelayMs << attempt, ct);
            }
        }

        return defaultFactory();
    }

    public Task WriteAsync<T>(string filePath, T value, CancellationToken ct = default) =>
        WriteInternalAsync(filePath, value, beforeMove: null, ct);

    internal static async Task WriteInternalAsync<T>(
        string filePath,
        T value,
        Action<string>? beforeMove,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(value);

        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{filePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        var envelope = new VersionedEnvelope<T>(CurrentSchemaVersion, value);

        try
        {
            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true))
            {
                await JsonSerializer.SerializeAsync(stream, envelope, _serializerOptions, ct);
                await stream.FlushAsync(ct);
            }

            beforeMove?.Invoke(tempPath);

            Exception? lastError = null;
            for (var attempt = 0; attempt < MaxRetryAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    File.Move(tempPath, filePath, overwrite: true);
                    return;
                }
                catch (IOException ex) when (attempt < MaxRetryAttempts - 1)
                {
                    lastError = ex;
                    await Task.Delay(InitialRetryDelayMs << attempt, ct);
                }
                catch (UnauthorizedAccessException ex) when (attempt < MaxRetryAttempts - 1)
                {
                    lastError = ex;
                    await Task.Delay(InitialRetryDelayMs << attempt, ct);
                }
            }

            throw CreateStorageException(lastError, filePath);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (StorageException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw CreateStorageException(ex, filePath);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    internal static StorageErrorKind ClassifyIoException(Exception? ex)
    {
        if (ex is UnauthorizedAccessException)
        {
            return StorageErrorKind.AccessDenied;
        }

        if (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return StorageErrorKind.PathNotFound;
        }

        if (ex is JsonException)
        {
            return StorageErrorKind.InvalidFormat;
        }

        if (ex is IOException ioEx)
        {
            var win32Code = ioEx.HResult & 0xFFFF;
            if (win32Code is 39 or 112)
            {
                return StorageErrorKind.DiskFull;
            }

            return StorageErrorKind.IoFailure;
        }

        return ex is null ? StorageErrorKind.Unknown : StorageErrorKind.IoFailure;
    }

    private static StorageException CreateStorageException(Exception? ex, string filePath)
    {
        var kind = ClassifyIoException(ex);
        var message = ex is null
            ? $"Failed to persist '{filePath}'."
            : $"Failed to persist '{filePath}': {ex.Message}";
        return new StorageException(kind, message, filePath, ex);
    }

    private static void BackupCorruptFile(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return;
            }

            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
            var backupPath = $"{filePath}.corrupt.{stamp}";
            File.Move(filePath, backupPath, overwrite: true);
        }
        catch (IOException ex)
        {
            Trace.TraceWarning($"[ChingSerials.Core.Storage] Unable to back up corrupt file '{filePath}': {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            Trace.TraceWarning($"[ChingSerials.Core.Storage] Access denied backing up corrupt file '{filePath}': {ex.Message}");
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of orphaned temp file.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of orphaned temp file.
        }
    }

    internal sealed record VersionedEnvelope<T>(int SchemaVersion, T Data);
}
