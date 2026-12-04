using System.Text.Json;
using System.Text.Json.Serialization;
using ChingSerials.Core.Storage;

namespace ChingSerials.Cli.Cli.Targets;

/// <summary>
/// Standalone read-only <see cref="IAtomicJsonStore"/> for the CLI. It implements its own read path and
/// never calls or wraps <c>AtomicJsonStore</c> (which renames zero-length or corrupt files to
/// <c>.corrupt.*</c>); it creates, trims, renames, and deletes nothing (C3). Files are opened with
/// <see cref="FileShare.ReadWrite"/> | <see cref="FileShare.Delete"/> so a concurrent GUI atomic
/// write/rename is never blocked (C11). Reading is the only supported operation.
/// </summary>
internal sealed class ReadOnlyJsonStore : IAtomicJsonStore
{
    private const int MaxRetryDelays = 3;
    private const int InitialRetryDelayMs = 15;

    private static readonly JsonSerializerOptions _serializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public async Task<T> ReadOrDefaultAsync<T>(string filePath, Func<T> defaultFactory, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(defaultFactory);

        for (var attempt = 0; ; attempt++)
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
                    return defaultFactory();
                }

                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                return Deserialize(document.RootElement, defaultFactory);
            }
            catch (FileNotFoundException)
            {
                return defaultFactory();
            }
            catch (DirectoryNotFoundException)
            {
                return defaultFactory();
            }
            catch (JsonException)
            {
                return defaultFactory();
            }
            catch (IOException) when (attempt < MaxRetryDelays)
            {
                await Task.Delay(InitialRetryDelayMs << attempt, ct);
            }
            catch (UnauthorizedAccessException) when (attempt < MaxRetryDelays)
            {
                await Task.Delay(InitialRetryDelayMs << attempt, ct);
            }
            catch (IOException)
            {
                return defaultFactory();
            }
            catch (UnauthorizedAccessException)
            {
                return defaultFactory();
            }
        }
    }

    public Task WriteAsync<T>(string filePath, T value, CancellationToken ct = default) =>
        throw new NotSupportedException("The CLI uses a read-only JSON store and never writes to disk.");

    private static T Deserialize<T>(JsonElement root, Func<T> defaultFactory)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            var hasSchemaVersion = root.TryGetProperty("schemaVersion", out _);
            var hasData = root.TryGetProperty("data", out var dataElement);

            if (hasSchemaVersion && hasData)
            {
                var unwrapped = dataElement.Deserialize<T>(_serializerOptions);
                return unwrapped is not null ? unwrapped : defaultFactory();
            }

            if (hasSchemaVersion || hasData)
            {
                return defaultFactory();
            }
        }

        var direct = root.Deserialize<T>(_serializerOptions);
        return direct is not null ? direct : defaultFactory();
    }
}
