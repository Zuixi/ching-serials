using System.Net;
using System.Text;
using ChingSerials.Core.Updates;
using Xunit;

namespace ChingSerials.Core.Tests.Updates;

public sealed class UpdateServiceTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "ChingSerialsUpdateTests", Guid.NewGuid().ToString("N"));

    public UpdateServiceTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task CheckForUpdates_RespectsDisabledThrottleClockRollbackAndSkippedVersion()
    {
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeUpdateTimeProvider(now);
        var manifestBytes = UpdateTestFixtures.BuildManifestJson(stableVersion: "2.3.0");
        using var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(UpdateTestFixtures.JsonResponse(manifestBytes, etag: "\"v230\"")));
        using var service = new UpdateService(handler, disposeHandler: false, clock, new UpdateServiceOptions());

        // Auto disabled -> Disabled without HTTP call.
        var disabled = await service.CheckForUpdatesAsync(new UpdateCheckRequest(
            new SemanticVersion(2, 2, 0), false, null, UpdateCheckTrigger.Automatic, null, AutoCheckEnabled: false));
        Assert.Equal(UpdateCheckStatus.Disabled, disabled.Status);
        Assert.Empty(handler.RequestedUris);

        // Throttled (< 24h) -> Throttled without HTTP call.
        var throttled = await service.CheckForUpdatesAsync(new UpdateCheckRequest(
            new SemanticVersion(2, 2, 0), false, null, UpdateCheckTrigger.Automatic, now - TimeSpan.FromHours(12), AutoCheckEnabled: true));
        Assert.Equal(UpdateCheckStatus.Throttled, throttled.Status);
        Assert.Empty(handler.RequestedUris);

        // Future timestamp (clock rollback) -> treated as due.
        var rollbackDue = await service.CheckForUpdatesAsync(new UpdateCheckRequest(
            new SemanticVersion(2, 2, 0), false, null, UpdateCheckTrigger.Automatic, now + TimeSpan.FromHours(1), AutoCheckEnabled: true));
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, rollbackDue.Status);
        Assert.Single(handler.RequestedUris);

        // Skipped version suppresses Automatic check, NOT Manual check.
        var skipped = await service.CheckForUpdatesAsync(new UpdateCheckRequest(
            new SemanticVersion(2, 2, 0), false, "2.3.0", UpdateCheckTrigger.Automatic, now - TimeSpan.FromHours(25), AutoCheckEnabled: true));
        Assert.Equal(UpdateCheckStatus.Skipped, skipped.Status);

        var manualAfterSkip = await service.CheckForUpdatesAsync(new UpdateCheckRequest(
            new SemanticVersion(2, 2, 0), false, "2.3.0", UpdateCheckTrigger.Manual, now, AutoCheckEnabled: false));
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, manualAfterSkip.Status);
        Assert.Equal(new SemanticVersion(2, 3, 0), manualAfterSkip.AvailableRelease!.Version);
    }

    [Fact]
    public async Task CheckForUpdates_InMemoryETagAnd304_ReevaluatesBothChannelsWithoutEmptyRelease()
    {
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeUpdateTimeProvider(now);
        var manifestBytes = UpdateTestFixtures.BuildManifestJson(stableVersion: "2.3.0", preReleaseVersion: "2.4.0-rc.1");

        var call = 0;
        using var handler = new StubHttpMessageHandler((_, _) =>
        {
            call++;
            if (call == 1)
            {
                return Task.FromResult(UpdateTestFixtures.JsonResponse(manifestBytes, HttpStatusCode.OK, etag: "\"etag-1\""));
            }

            var notMod = new HttpResponseMessage(HttpStatusCode.NotModified);
            notMod.Headers.TryAddWithoutValidation("ETag", "\"etag-1\"");
            return Task.FromResult(notMod);
        });

        using var service = new UpdateService(handler, disposeHandler: false, clock, new UpdateServiceOptions());

        // First call with invalid ETag ignores it safely and returns 200.
        var first = await service.CheckForUpdatesAsync(new UpdateCheckRequest(
            new SemanticVersion(2, 3, 0),
            IncludePreReleases: false,
            SkippedVersion: null,
            UpdateCheckTrigger.Manual,
            LastCheckUtc: null,
            AutoCheckEnabled: true,
            InMemoryETag: "malformed-unquoted-etag",
            InMemoryManifest: null));

        Assert.Equal(UpdateCheckStatus.UpToDate, first.Status);
        Assert.Null(handler.SentIfNoneMatch[0]);
        Assert.Equal("\"etag-1\"", first.ResponseETag);
        Assert.NotNull(first.Manifest);

        // Second call toggles IncludePreReleases=true with cached manifest + valid ETag -> 304 still surfaces 2.4.0-rc.1!
        var second = await service.CheckForUpdatesAsync(new UpdateCheckRequest(
            new SemanticVersion(2, 3, 0),
            IncludePreReleases: true,
            SkippedVersion: null,
            UpdateCheckTrigger.Manual,
            LastCheckUtc: null,
            AutoCheckEnabled: true,
            InMemoryETag: first.ResponseETag,
            InMemoryManifest: first.Manifest));

        Assert.True(second.WasNotModified);
        Assert.Equal("\"etag-1\"", handler.SentIfNoneMatch[1]);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, second.Status);
        Assert.Equal(new SemanticVersion(2, 4, 0, "rc.1"), second.AvailableRelease!.Version);
    }

    [Fact]
    public async Task CheckForUpdates_RejectsOversizedManifest()
    {
        var clock = new FakeUpdateTimeProvider(DateTimeOffset.UtcNow);
        var oversized = new byte[4096];
        Array.Fill(oversized, (byte)' ');
        using var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(UpdateTestFixtures.JsonResponse(oversized)));
        using var service = new UpdateService(handler, disposeHandler: false, clock, new UpdateServiceOptions { MaxManifestBytes = 1024 });

        var result = await service.CheckForUpdatesAsync(new UpdateCheckRequest(
            new SemanticVersion(2, 2, 0), false, null, UpdateCheckTrigger.Manual, null, true));

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Equal(UpdateErrorKind.InvalidManifest, result.ErrorKind);
    }

    [Fact]
    public async Task DownloadArtifact_FollowsAllowedRedirectsVerifiesSha256AndThrottlesProgress()
    {
        var payload = new byte[120_000];
        Random.Shared.NextBytes(payload);
        var sha = UpdateTestFixtures.Sha256Hex(payload);
        var artifact = new UpdateArtifact(
            "ChingSerials-2.3.0-win-x64-setup.exe",
            new Uri("https://github.com/Zuixi/ching-serials/releases/download/v2.3.0/ChingSerials-2.3.0-win-x64-setup.exe"),
            sha,
            payload.Length);

        var clock = new FakeUpdateTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://objects.githubusercontent.com/assets/setup.exe");
                return Task.FromResult(redirect);
            }

            if (req.RequestUri.Host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
                && req.RequestUri.AbsolutePath.Equals("/assets/setup.exe", StringComparison.Ordinal))
            {
                var redirect2 = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
                redirect2.Headers.Location = new Uri("/final/setup.exe", UriKind.Relative);
                return Task.FromResult(redirect2);
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new ChunkedClockStream(payload, chunkSize: 16_384, clock, TimeSpan.FromMilliseconds(50))),
            };
            response.Content.Headers.ContentLength = payload.Length;
            return Task.FromResult(response);
        });

        using var service = new UpdateService(
            handler,
            disposeHandler: false,
            clock,
            new UpdateServiceOptions
            {
                StreamBufferBytes = 16_384,
                ProgressReportInterval = TimeSpan.FromMilliseconds(150),
            });

        var reported = new List<UpdateDownloadProgress>();
        var syncProgress = new CapturingSyncProgress<UpdateDownloadProgress>(p => reported.Add(p));
        var dest = Path.Combine(_tempRoot, "ChingSerials-2.3.0-win-x64-setup.exe");

        var result = await service.DownloadArtifactAsync(artifact, dest, syncProgress);

        Assert.True(result.Succeeded);
        Assert.Equal(dest, result.LocalFilePath);
        Assert.Equal(sha, result.VerifiedSha256);
        Assert.True(File.Exists(dest));
        Assert.Empty(Directory.GetFiles(_tempRoot, "*.download"));
        Assert.Contains(reported, static p => p.Stage == UpdateDownloadStage.Connecting);
        Assert.Contains(reported, static p => p.Stage == UpdateDownloadStage.Downloading);
        Assert.Contains(reported, static p => p.Stage == UpdateDownloadStage.Verifying);
        Assert.Contains(reported, static p => p.Stage == UpdateDownloadStage.Completed);

        var downloadReports = reported.Count(static p => p.Stage == UpdateDownloadStage.Downloading);
        Assert.InRange(downloadReports, 1, 5);
    }

    [Fact]
    public async Task DownloadArtifact_RejectsUntrustedRedirectAndTooManyRedirects()
    {
        var payload = Encoding.UTF8.GetBytes("installer-bytes");
        var artifact = new UpdateArtifact(
            "ChingSerials-2.3.0-win-x64-setup.exe",
            new Uri("https://github.com/Zuixi/ching-serials/releases/download/v2.3.0/ChingSerials-2.3.0-win-x64-setup.exe"),
            UpdateTestFixtures.Sha256Hex(payload),
            payload.Length);

        var clock = new FakeUpdateTimeProvider(DateTimeOffset.UtcNow);
        using var badHostHandler = new StubHttpMessageHandler((_, _) =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Found);
            r.Headers.Location = new Uri("https://evil.example/setup.exe");
            return Task.FromResult(r);
        });
        using var svc1 = new UpdateService(badHostHandler, false, clock, new UpdateServiceOptions());
        var res1 = await svc1.DownloadArtifactAsync(artifact, Path.Combine(_tempRoot, "a.exe"));
        Assert.False(res1.Succeeded);
        Assert.Equal(UpdateErrorKind.UntrustedHost, res1.ErrorKind);

        using var loopHandler = new StubHttpMessageHandler((_, _) =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Found);
            r.Headers.Location = new Uri("https://github-releases.githubusercontent.com/loop");
            return Task.FromResult(r);
        });
        using var svc2 = new UpdateService(loopHandler, false, clock, new UpdateServiceOptions { MaxRedirects = 2 });
        var res2 = await svc2.DownloadArtifactAsync(artifact, Path.Combine(_tempRoot, "b.exe"));
        Assert.False(res2.Succeeded);
        Assert.Equal(UpdateErrorKind.HttpError, res2.ErrorKind);
    }

    [Fact]
    public async Task DownloadArtifact_DeletesTempOnHashMismatchOverflowAndCancel_AndVerifyDeletesTamperedFinal()
    {
        var payload = Encoding.UTF8.GetBytes("actual-bytes");
        var wrongSha = new string('f', 64);
        var artifact = new UpdateArtifact(
            "ChingSerials-2.3.0-win-x64-setup.exe",
            new Uri("https://github.com/Zuixi/ching-serials/releases/download/v2.3.0/ChingSerials-2.3.0-win-x64-setup.exe"),
            wrongSha,
            payload.Length);

        var clock = new FakeUpdateTimeProvider(DateTimeOffset.UtcNow);
        using var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) }));
        using var service = new UpdateService(handler, false, clock, new UpdateServiceOptions());

        var dest = Path.Combine(_tempRoot, "mismatch.exe");
        var mismatch = await service.DownloadArtifactAsync(artifact, dest);
        Assert.False(mismatch.Succeeded);
        Assert.Equal(UpdateErrorKind.HashMismatch, mismatch.ErrorKind);
        Assert.False(File.Exists(dest));
        Assert.Empty(Directory.GetFiles(_tempRoot, "*.download"));

        // VerifyArtifactAsync deletes tampered final file when deleteOnMismatch=true.
        await File.WriteAllBytesAsync(dest, payload);
        var valid = await service.VerifyArtifactAsync(dest, wrongSha, deleteOnMismatch: true);
        Assert.False(valid);
        Assert.False(File.Exists(dest));

        // SizeLimitExceeded cleans up temp file.
        using var smallCapService = new UpdateService(handler, false, clock, new UpdateServiceOptions { MaxArtifactBytes = 4 });
        var overCap = await smallCapService.DownloadArtifactAsync(
            artifact with { SizeBytes = 4 },
            Path.Combine(_tempRoot, "overcap.exe"));
        Assert.False(overCap.Succeeded);
        Assert.Equal(UpdateErrorKind.SizeLimitExceeded, overCap.ErrorKind);
        Assert.Empty(Directory.GetFiles(_tempRoot, "*.download"));
    }

    [Fact]
    public async Task DownloadArtifact_DistinguishesStallTimeoutFromUserCancel()
    {
        var artifact = new UpdateArtifact(
            "ChingSerials-2.3.0-win-x64-setup.exe",
            new Uri("https://github.com/Zuixi/ching-serials/releases/download/v2.3.0/ChingSerials-2.3.0-win-x64-setup.exe"),
            new string('a', 64),
            1024);

        var clock = new FakeUpdateTimeProvider(DateTimeOffset.UtcNow);
        using var stallHandler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new HangingStream()) }));

        using var timeoutService = new UpdateService(
            stallHandler,
            false,
            clock,
            new UpdateServiceOptions { DownloadStallTimeout = TimeSpan.FromMilliseconds(80) });

        var timedOut = await timeoutService.DownloadArtifactAsync(artifact, Path.Combine(_tempRoot, "stall.exe"));
        Assert.False(timedOut.Succeeded);
        Assert.False(timedOut.WasCancelled);
        Assert.Equal(UpdateErrorKind.Timeout, timedOut.ErrorKind);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        using var cancelService = new UpdateService(
            stallHandler,
            false,
            clock,
            new UpdateServiceOptions { DownloadStallTimeout = TimeSpan.FromSeconds(10) });

        var cancelled = await cancelService.DownloadArtifactAsync(artifact, Path.Combine(_tempRoot, "cancel.exe"), ct: cts.Token);
        Assert.False(cancelled.Succeeded);
        Assert.True(cancelled.WasCancelled);
        Assert.Equal(UpdateErrorKind.Cancelled, cancelled.ErrorKind);
    }

    [Fact]
    public async Task CleanupStaleCacheAsync_DeletesOldFilesWhilePreservingProtectedAndRecentDownloads()
    {
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeUpdateTimeProvider(now);
        using var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var service = new UpdateService(handler, false, clock, new UpdateServiceOptions());

        var oldInstaller = Path.Combine(_tempRoot, "ChingSerials-2.1.0-win-x64-setup.exe");
        var newerProtected = Path.Combine(_tempRoot, "ChingSerials-2.3.0-win-x64-setup.exe");
        var oldDownload = Path.Combine(_tempRoot, "ChingSerials-2.3.0-win-x64-setup.exe.1.abc.download");
        var activeDownload = Path.Combine(_tempRoot, "ChingSerials-2.3.0-win-x64-setup.exe.2.def.download");
        var ancientFile = Path.Combine(_tempRoot, "ChingSerials-2.4.0-win-x64-setup.exe");

        await File.WriteAllTextAsync(oldInstaller, "old");
        await File.WriteAllTextAsync(newerProtected, "ready");
        await File.WriteAllTextAsync(oldDownload, "stale-dl");
        await File.WriteAllTextAsync(activeDownload, "active-dl");
        await File.WriteAllTextAsync(ancientFile, "ancient");

        File.SetLastWriteTimeUtc(oldInstaller, now.AddMinutes(-5).UtcDateTime);
        File.SetLastWriteTimeUtc(newerProtected, now.AddDays(-20).UtcDateTime);
        File.SetLastWriteTimeUtc(oldDownload, now.AddHours(-2).UtcDateTime);
        File.SetLastWriteTimeUtc(activeDownload, now.AddMinutes(-2).UtcDateTime);
        File.SetLastWriteTimeUtc(ancientFile, now.AddDays(-15).UtcDateTime);

        await service.CleanupStaleCacheAsync(_tempRoot, new SemanticVersion(2, 2, 0), protectedFilePath: newerProtected);

        Assert.False(File.Exists(oldInstaller));
        Assert.False(File.Exists(oldDownload));
        Assert.False(File.Exists(ancientFile));
        Assert.True(File.Exists(newerProtected));
        Assert.True(File.Exists(activeDownload));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private sealed class CapturingSyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private sealed class ChunkedClockStream(byte[] data, int chunkSize, FakeUpdateTimeProvider clock, TimeSpan step) : Stream
    {
        private int _offset;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => data.Length;

        public override long Position
        {
            get => _offset;
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_offset >= data.Length)
            {
                return ValueTask.FromResult(0);
            }

            var toCopy = Math.Min(Math.Min(chunkSize, buffer.Length), data.Length - _offset);
            data.AsSpan(_offset, toCopy).CopyTo(buffer.Span);
            _offset += toCopy;
            clock.Advance(step);
            return ValueTask.FromResult(toCopy);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class HangingStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => 1024;

        public override long Position
        {
            get => 0;
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
