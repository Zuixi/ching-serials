using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;

namespace ChingSerials.Core.Updates;

/// <summary>
/// UI-free static-manifest update service enforcing HTTPS + hop-by-hop host allow-listing,
/// streaming fail-closed SHA-256 verification, per-read stall timeouts, and multi-instance-safe cache hygiene.
/// </summary>
public sealed class UpdateService : IUpdateService
{
    private const int MoveMaxAttempts = 5;
    private static readonly int[] _moveRetryDelaysMs = [40, 80, 160, 320, 640];

    private readonly HttpClient _httpClient;
    private readonly HttpMessageHandler? _ownedHandler;
    private readonly TimeProvider _timeProvider;
    private readonly UpdateServiceOptions _options;
    private int _disposed;

    public UpdateService(TimeProvider timeProvider, UpdateServiceOptions options)
        : this(
            handler: null,
            disposeHandler: true,
            timeProvider,
            options)
    {
    }

    internal UpdateService(
        HttpMessageHandler? handler,
        bool disposeHandler,
        TimeProvider timeProvider,
        UpdateServiceOptions options)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(options);

        _timeProvider = timeProvider;
        _options = options;

        var activeHandler = handler ?? CreateDefaultHandler();
        _ownedHandler = handler is null || disposeHandler ? activeHandler : null;
        _httpClient = new HttpClient(activeHandler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

        var appVer = typeof(UpdateService).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(UpdateService).Assembly.GetName().Version?.ToString()
            ?? "0.0.0";
        var sanitizedUaVersion = appVer.Split('+')[0];
        _httpClient.DefaultRequestHeaders.UserAgent.TryParseAdd($"ChingSerials/{sanitizedUaVersion}");
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(
        UpdateCheckRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var now = _timeProvider.GetUtcNow();

        if (request.Trigger == UpdateCheckTrigger.Automatic)
        {
            if (!request.AutoCheckEnabled)
            {
                return new UpdateCheckResult(UpdateCheckStatus.Disabled, request.CurrentVersion);
            }

            if (request.LastCheckUtc is { } lastCheck)
            {
                var elapsed = now - lastCheck;
                // Negative elapsed indicates clock rollback or future timestamp -> treat as due.
                if (elapsed >= TimeSpan.Zero && elapsed < _options.AutoCheckThrottleInterval)
                {
                    return new UpdateCheckResult(UpdateCheckStatus.Throttled, request.CurrentVersion);
                }
            }
        }

        var manifestUri = UpdateHostPolicy.ManifestUri;
        if (!UpdateHostPolicy.IsAllowedManifestUri(manifestUri))
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.Failed,
                request.CurrentVersion,
                ErrorKind: UpdateErrorKind.UntrustedHost,
                ErrorDetail: "Manifest URI failed host policy validation.");
        }

        var canSendETag = request.InMemoryManifest is not null
            && UpdateHostPolicy.IsValidETag(request.InMemoryETag);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_options.ManifestRequestTimeout);

        HttpResponseMessage? response = null;
        try
        {
            var sendResult = await SendGetWithValidatedRedirectsAsync(
                manifestUri,
                isManifest: true,
                ifNoneMatch: canSendETag ? request.InMemoryETag : null,
                timeoutCts.Token).ConfigureAwait(false);

            if (sendResult.ErrorKind != UpdateErrorKind.None)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.Failed,
                    request.CurrentVersion,
                    ErrorKind: sendResult.ErrorKind,
                    ErrorDetail: sendResult.ErrorDetail);
            }

            response = sendResult.Response!;
            var responseETag = ExtractValidETag(response.Headers.ETag);

            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                if (request.InMemoryManifest is not null)
                {
                    return EvaluateManifest(
                        request.InMemoryManifest,
                        request,
                        responseETag ?? request.InMemoryETag,
                        wasNotModified: true);
                }

                return new UpdateCheckResult(
                    UpdateCheckStatus.Failed,
                    request.CurrentVersion,
                    ErrorKind: UpdateErrorKind.InvalidManifest,
                    ErrorDetail: "Received 304 Not Modified without a cached manifest.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.Failed,
                    request.CurrentVersion,
                    ErrorKind: UpdateErrorKind.HttpError,
                    ErrorDetail: $"Manifest request failed with HTTP {(int)response.StatusCode}.");
            }

            if (response.Content.Headers.ContentLength is { } contentLen && contentLen > _options.MaxManifestBytes)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.Failed,
                    request.CurrentVersion,
                    ErrorKind: UpdateErrorKind.InvalidManifest,
                    ErrorDetail: $"Manifest Content-Length ({contentLen} bytes) exceeds limit ({_options.MaxManifestBytes} bytes).");
            }

            var (bytes, overflowed) = await ReadBoundedBytesAsync(
                response.Content,
                _options.MaxManifestBytes,
                timeoutCts.Token).ConfigureAwait(false);

            if (overflowed)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.Failed,
                    request.CurrentVersion,
                    ErrorKind: UpdateErrorKind.InvalidManifest,
                    ErrorDetail: $"Manifest body exceeded {_options.MaxManifestBytes} bytes.");
            }

            if (!UpdateManifestParser.TryParse(bytes, _options.MaxArtifactBytes, out var manifest, out var parseError)
                || manifest is null)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.Failed,
                    request.CurrentVersion,
                    ErrorKind: UpdateErrorKind.InvalidManifest,
                    ErrorDetail: parseError ?? "Manifest parsing failed.");
            }

            return EvaluateManifest(manifest, request, responseETag, wasNotModified: false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.Failed,
                request.CurrentVersion,
                ErrorKind: UpdateErrorKind.Cancelled,
                ErrorDetail: "Update check was cancelled.");
        }
        catch (OperationCanceledException)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.Failed,
                request.CurrentVersion,
                ErrorKind: UpdateErrorKind.Timeout,
                ErrorDetail: "Update manifest request timed out.");
        }
        catch (HttpRequestException ex)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.Failed,
                request.CurrentVersion,
                ErrorKind: UpdateErrorKind.Network,
                ErrorDetail: ex.Message);
        }
        finally
        {
            response?.Dispose();
        }
    }

    public async Task<UpdateDownloadResult> DownloadArtifactAsync(
        UpdateArtifact artifact,
        string destinationFilePath,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationFilePath);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var requiredExtension = Path.GetExtension(destinationFilePath);
        if (string.IsNullOrWhiteSpace(requiredExtension)
            || (!string.Equals(requiredExtension, ".exe", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(requiredExtension, ".zip", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("Destination file path must end in .exe or .zip.", nameof(destinationFilePath));
        }

        if (!UpdateHostPolicy.IsSafeArtifactFileName(artifact.FileName, requiredExtension))
        {
            return FailDownload(UpdateErrorKind.InvalidManifest, "Artifact file name failed safety validation.");
        }

        if (!UpdateHostPolicy.IsAllowedInitialArtifactUri(artifact.DownloadUri))
        {
            return FailDownload(UpdateErrorKind.UntrustedHost, "Artifact download URI is not allow-listed.");
        }

        if (!UpdateHostPolicy.IsValidSha256Hex(artifact.Sha256))
        {
            return FailDownload(UpdateErrorKind.HashMismatch, "Artifact SHA-256 digest is missing or malformed.");
        }

        if (artifact.SizeBytes <= 0 || artifact.SizeBytes > _options.MaxArtifactBytes)
        {
            return FailDownload(UpdateErrorKind.SizeLimitExceeded, "Artifact declared size exceeds allowed maximum.");
        }

        var fullDestination = Path.GetFullPath(destinationFilePath);
        var destinationDirectory = Path.GetDirectoryName(fullDestination);
        if (string.IsNullOrWhiteSpace(destinationDirectory))
        {
            throw new ArgumentException("Destination file path must include a valid parent directory.", nameof(destinationFilePath));
        }

        var expectedSha = artifact.Sha256.ToLowerInvariant();

        // Reuse an already-downloaded file if its on-disk SHA-256 already matches cleanly.
        if (File.Exists(fullDestination))
        {
            var alreadyValid = await VerifyArtifactAsync(fullDestination, expectedSha, deleteOnMismatch: true, ct)
                .ConfigureAwait(false);
            if (alreadyValid)
            {
                var existingLength = new FileInfo(fullDestination).Length;
                progress?.Report(new UpdateDownloadProgress(
                    UpdateDownloadStage.Completed,
                    existingLength,
                    existingLength,
                    0,
                    100.0));
                return new UpdateDownloadResult(true, false, fullDestination, expectedSha);
            }
        }

        Directory.CreateDirectory(destinationDirectory);

        var tempFilePath = Path.Combine(
            destinationDirectory,
            $"{Path.GetFileName(fullDestination)}.{Environment.ProcessId}.{Guid.NewGuid():N}.download");

        progress?.Report(new UpdateDownloadProgress(UpdateDownloadStage.Connecting, 0, artifact.SizeBytes, 0, null));

        HttpResponseMessage? response = null;
        try
        {
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connectCts.CancelAfter(_options.DownloadStallTimeout);
                var sendResult = await SendGetWithValidatedRedirectsAsync(
                    artifact.DownloadUri,
                    isManifest: false,
                    ifNoneMatch: null,
                    connectCts.Token).ConfigureAwait(false);

                if (sendResult.ErrorKind != UpdateErrorKind.None)
                {
                    progress?.Report(new UpdateDownloadProgress(UpdateDownloadStage.Failed, 0, artifact.SizeBytes, 0, null));
                    return FailDownload(sendResult.ErrorKind, sendResult.ErrorDetail);
                }

                response = sendResult.Response!;
            }

            if (!response.IsSuccessStatusCode)
            {
                progress?.Report(new UpdateDownloadProgress(UpdateDownloadStage.Failed, 0, artifact.SizeBytes, 0, null));
                return FailDownload(
                    UpdateErrorKind.HttpError,
                    $"Artifact download failed with HTTP {(int)response.StatusCode}.");
            }

            var contentLength = response.Content.Headers.ContentLength;
            if (contentLength is > 0 && contentLength.Value > _options.MaxArtifactBytes)
            {
                progress?.Report(new UpdateDownloadProgress(UpdateDownloadStage.Failed, 0, contentLength, 0, null));
                return FailDownload(UpdateErrorKind.SizeLimitExceeded, "Response Content-Length exceeds safety cap.");
            }

            var totalBytes = contentLength is > 0 ? contentLength.Value : artifact.SizeBytes;
            var buffer = new byte[Math.Clamp(_options.StreamBufferBytes, 4096, 262_144)];

            string actualSha;
            long downloadedBytes = 0;

            using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                await using (var remoteStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var fileStream = new FileStream(
                    tempFilePath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    buffer.Length,
                    FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    var downloadStart = _timeProvider.GetTimestamp();
                    var lastReport = downloadStart;
                    var reportedDownloading = false;

                    while (true)
                    {
                        int bytesRead;
                        using (var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                        {
                            readTimeoutCts.CancelAfter(_options.DownloadStallTimeout);
                            bytesRead = await remoteStream
                                .ReadAsync(buffer.AsMemory(), readTimeoutCts.Token)
                                .ConfigureAwait(false);
                        }

                        if (bytesRead == 0)
                        {
                            break;
                        }

                        downloadedBytes += bytesRead;
                        if (downloadedBytes > _options.MaxArtifactBytes)
                        {
                            progress?.Report(new UpdateDownloadProgress(UpdateDownloadStage.Failed, downloadedBytes, totalBytes, 0, null));
                            throw new SizeLimitExceededException($"Downloaded payload exceeded {_options.MaxArtifactBytes} bytes.");
                        }

                        var chunk = buffer.AsMemory(0, bytesRead);
                        await fileStream.WriteAsync(chunk, ct).ConfigureAwait(false);
                        hasher.AppendData(buffer, 0, bytesRead);

                        var nowStamp = _timeProvider.GetTimestamp();
                        if (!reportedDownloading
                            || _timeProvider.GetElapsedTime(lastReport, nowStamp) >= _options.ProgressReportInterval)
                        {
                            reportedDownloading = true;
                            lastReport = nowStamp;
                            var elapsedSeconds = Math.Max(0.001, _timeProvider.GetElapsedTime(downloadStart, nowStamp).TotalSeconds);
                            var bytesPerSec = downloadedBytes / elapsedSeconds;
                            double? percent = totalBytes > 0
                                ? Math.Clamp((double)downloadedBytes * 100.0 / totalBytes, 0.0, 100.0)
                                : null;

                            progress?.Report(new UpdateDownloadProgress(
                                UpdateDownloadStage.Downloading,
                                downloadedBytes,
                                totalBytes,
                                bytesPerSec,
                                percent));
                        }
                    }

                    await fileStream.FlushAsync(ct).ConfigureAwait(false);
                    fileStream.Flush(flushToDisk: true);
                }

                progress?.Report(new UpdateDownloadProgress(
                    UpdateDownloadStage.Verifying,
                    downloadedBytes,
                    totalBytes,
                    0,
                    null));

                actualSha = Convert.ToHexStringLower(hasher.GetHashAndReset());
            }

            if (!CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.ASCII.GetBytes(actualSha),
                System.Text.Encoding.ASCII.GetBytes(expectedSha)))
            {
                TryDeleteFile(tempFilePath);
                progress?.Report(new UpdateDownloadProgress(UpdateDownloadStage.Failed, downloadedBytes, totalBytes, 0, null));
                return FailDownload(
                    UpdateErrorKind.HashMismatch,
                    $"SHA-256 mismatch: expected {expectedSha}, got {actualSha}.");
            }

            await MoveWithRetryAsync(tempFilePath, fullDestination, ct).ConfigureAwait(false);

            progress?.Report(new UpdateDownloadProgress(
                UpdateDownloadStage.Completed,
                downloadedBytes,
                downloadedBytes,
                0,
                100.0));

            return new UpdateDownloadResult(true, false, fullDestination, actualSha);
        }
        catch (SizeLimitExceededException ex)
        {
            TryDeleteFile(tempFilePath);
            return FailDownload(UpdateErrorKind.SizeLimitExceeded, ex.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDeleteFile(tempFilePath);
            progress?.Report(new UpdateDownloadProgress(UpdateDownloadStage.Cancelled, 0, artifact.SizeBytes, 0, null));
            return new UpdateDownloadResult(false, true, null, null, UpdateErrorKind.Cancelled, "Download cancelled by user.");
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(tempFilePath);
            progress?.Report(new UpdateDownloadProgress(UpdateDownloadStage.Failed, 0, artifact.SizeBytes, 0, null));
            return FailDownload(UpdateErrorKind.Timeout, "Download timed out waiting for data.");
        }
        catch (HttpRequestException ex)
        {
            TryDeleteFile(tempFilePath);
            progress?.Report(new UpdateDownloadProgress(UpdateDownloadStage.Failed, 0, artifact.SizeBytes, 0, null));
            return FailDownload(UpdateErrorKind.Network, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDeleteFile(tempFilePath);
            progress?.Report(new UpdateDownloadProgress(UpdateDownloadStage.Failed, 0, artifact.SizeBytes, 0, null));
            return FailDownload(UpdateErrorKind.IoError, ex.Message);
        }
        finally
        {
            response?.Dispose();
        }
    }

    public async Task<bool> VerifyArtifactAsync(
        string filePath,
        string expectedSha256,
        bool deleteOnMismatch = true,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath)
            || !UpdateHostPolicy.IsValidSha256Hex(expectedSha256)
            || !File.Exists(filePath))
        {
            return false;
        }

        var normalizedExpected = expectedSha256.ToLowerInvariant();
        try
        {
            var buffer = new byte[Math.Clamp(_options.StreamBufferBytes, 4096, 262_144)];
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                buffer.Length,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                while (true)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    hasher.AppendData(buffer, 0, read);
                }
            }

            var actualSha = Convert.ToHexStringLower(hasher.GetHashAndReset());
            var matched = CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.ASCII.GetBytes(actualSha),
                System.Text.Encoding.ASCII.GetBytes(normalizedExpected));

            if (!matched && deleteOnMismatch)
            {
                TryDeleteFile(filePath);
            }

            return matched;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public Task CleanupStaleCacheAsync(
        string cacheDirectory,
        SemanticVersion currentVersion,
        string? protectedFilePath = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cacheDirectory) || !Directory.Exists(cacheDirectory))
        {
            return Task.CompletedTask;
        }

        return Task.Run(() =>
        {
            var now = _timeProvider.GetUtcNow();
            string? canonicalProtected = null;
            if (!string.IsNullOrWhiteSpace(protectedFilePath))
            {
                try
                {
                    canonicalProtected = UpdatePathHelper.CanonicalizeFilePath(protectedFilePath);
                }
                catch (Exception ex) when (ex is ArgumentException or IOException)
                {
                    // Ignore malformed protected path.
                }
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(cacheDirectory, "*", SearchOption.TopDirectoryOnly).ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return;
            }

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    if (canonicalProtected is not null
                        && string.Equals(
                            UpdatePathHelper.CanonicalizeFilePath(file),
                            canonicalProtected,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var info = new FileInfo(file);
                    if (!info.Exists)
                    {
                        continue;
                    }

                    var age = now - new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
                    var name = info.Name;

                    if (name.EndsWith(".download", StringComparison.OrdinalIgnoreCase))
                    {
                        if (age >= _options.StaleDownloadAge)
                        {
                            TryDeleteFile(file);
                        }

                        continue;
                    }

                    if (age >= _options.StaleArtifactAge)
                    {
                        TryDeleteFile(file);
                        continue;
                    }

                    if (TryExtractInstallerVersion(name, out var cachedVersion) && cachedVersion <= currentVersion)
                    {
                        TryDeleteFile(file);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Another instance may hold a lock on this file; skip cleanly.
                }
            }
        }, ct);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _httpClient.Dispose();
        _ownedHandler?.Dispose();
    }

    private static SocketsHttpHandler CreateDefaultHandler() =>
        new()
        {
            AllowAutoRedirect = false,
            UseProxy = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli | DecompressionMethods.Deflate,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };

    private static UpdateCheckResult EvaluateManifest(
        UpdateManifest manifest,
        UpdateCheckRequest request,
        string? etag,
        bool wasNotModified)
    {
        var candidate = manifest.SelectCandidate(request.IncludePreReleases);
        if (candidate is null || candidate.Version <= request.CurrentVersion)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.UpToDate,
                request.CurrentVersion,
                AvailableRelease: null,
                Manifest: manifest,
                ResponseETag: etag,
                WasNotModified: wasNotModified);
        }

        if (request.Trigger == UpdateCheckTrigger.Automatic
            && !string.IsNullOrWhiteSpace(request.SkippedVersion)
            && SemanticVersion.TryParse(request.SkippedVersion, out var skippedSemVer)
            && candidate.Version == skippedSemVer)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.Skipped,
                request.CurrentVersion,
                AvailableRelease: candidate,
                Manifest: manifest,
                ResponseETag: etag,
                WasNotModified: wasNotModified);
        }

        return new UpdateCheckResult(
            UpdateCheckStatus.UpdateAvailable,
            request.CurrentVersion,
            AvailableRelease: candidate,
            Manifest: manifest,
            ResponseETag: etag,
            WasNotModified: wasNotModified);
    }

    private async Task<(HttpResponseMessage? Response, UpdateErrorKind ErrorKind, string? ErrorDetail)>
        SendGetWithValidatedRedirectsAsync(
            Uri initialUri,
            bool isManifest,
            string? ifNoneMatch,
            CancellationToken ct)
    {
        var currentUri = initialUri;
        for (var hop = 0; hop <= _options.MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            if (isManifest)
            {
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (hop == 0 && !string.IsNullOrEmpty(ifNoneMatch))
                {
                    request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
                }
            }

            var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (!IsRedirectStatus(response.StatusCode))
            {
                return (response, UpdateErrorKind.None, null);
            }

            var location = response.Headers.Location;
            response.Dispose();

            if (hop == _options.MaxRedirects)
            {
                return (null, UpdateErrorKind.HttpError, $"Exceeded maximum redirect hops ({_options.MaxRedirects}).");
            }

            if (location is null)
            {
                return (null, UpdateErrorKind.HttpError, "HTTP redirect response is missing a Location header.");
            }

            Uri nextUri;
            try
            {
                nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
            }
            catch (UriFormatException ex)
            {
                return (null, UpdateErrorKind.UntrustedHost, $"Malformed redirect Location: {ex.Message}");
            }

            var allowed = isManifest
                ? UpdateHostPolicy.IsAllowedManifestUri(nextUri)
                : UpdateHostPolicy.IsAllowedRedirectArtifactUri(nextUri);

            if (!allowed)
            {
                return (null, UpdateErrorKind.UntrustedHost, $"Redirect target '{nextUri.Host}' is not on the HTTPS allow-list.");
            }

            currentUri = nextUri;
        }

        return (null, UpdateErrorKind.HttpError, "Redirect resolution failed unexpectedly.");
    }

    private static bool IsRedirectStatus(HttpStatusCode code) =>
        code is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static string? ExtractValidETag(EntityTagHeaderValue? header)
    {
        var raw = header?.ToString();
        return UpdateHostPolicy.IsValidETag(raw) ? raw : null;
    }

    private static async Task<(byte[] Bytes, bool Overflowed)> ReadBoundedBytesAsync(
        HttpContent content,
        long maxBytes,
        CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[16_384];
        long total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                return ([], true);
            }

            ms.Write(buffer, 0, read);
        }

        return (ms.ToArray(), false);
    }

    private static async Task MoveWithRetryAsync(string sourcePath, string destinationPath, CancellationToken ct)
    {
        for (var attempt = 0; attempt < MoveMaxAttempts; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt + 1 < MoveMaxAttempts)
            {
                await Task.Delay(_moveRetryDelaysMs[attempt], ct).ConfigureAwait(false);
            }
        }

        File.Move(sourcePath, destinationPath, overwrite: true);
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"[ChingSerials.Core.Updates] Failed deleting temp file '{path}': {ex.Message}");
        }
    }

    private static bool TryExtractInstallerVersion(string fileName, out SemanticVersion version)
    {
        version = default;
        const string Prefix = "ChingSerials-";
        const string Suffix = "-win-x64-setup.exe";

        if (!fileName.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            || !fileName.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase)
            || fileName.Length <= Prefix.Length + Suffix.Length)
        {
            return false;
        }

        var versionSlice = fileName.Substring(Prefix.Length, fileName.Length - Prefix.Length - Suffix.Length);
        return SemanticVersion.TryParse(versionSlice, out version);
    }

    private static UpdateDownloadResult FailDownload(UpdateErrorKind errorKind, string? detail) =>
        new(false, false, null, null, errorKind, detail);

    private sealed class SizeLimitExceededException(string message) : Exception(message);
}
