using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace ChingSerials.Core.Tests.Updates;

internal sealed class FakeUpdateTimeProvider(DateTimeOffset initialUtc) : TimeProvider
{
    private DateTimeOffset _utcNow = initialUtc;
    private long _timestampTicks = initialUtc.UtcTicks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public override long GetTimestamp() => _timestampTicks;

    public void Advance(TimeSpan delta)
    {
        _utcNow += delta;
        _timestampTicks += delta.Ticks;
    }

    public void SetUtcNow(DateTimeOffset utcNow)
    {
        _utcNow = utcNow;
        _timestampTicks = utcNow.UtcTicks;
    }
}

internal sealed class StubHttpMessageHandler(
    Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
{
    public List<Uri> RequestedUris { get; } = [];

    public List<string?> SentIfNoneMatch { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is not null)
        {
            RequestedUris.Add(request.RequestUri);
        }

        SentIfNoneMatch.Add(
            request.Headers.TryGetValues("If-None-Match", out var values)
                ? string.Join(", ", values)
                : null);

        return handler(request, cancellationToken);
    }
}

internal static class UpdateTestFixtures
{
    public static string Sha256Hex(byte[] payload) =>
        Convert.ToHexStringLower(SHA256.HashData(payload));

    public static byte[] BuildManifestJson(
        string? stableVersion = "2.3.0",
        string? stableSha = null,
        long stableSize = 1024,
        string? preReleaseVersion = null,
        string? preReleaseSha = null,
        long preReleaseSize = 1024,
        string notes = "Release notes",
        int schemaVersion = 1,
        bool includeBom = false)
    {
        var defaultSha = new string('a', 64);
        var stableJson = stableVersion is null
            ? "null"
            : $$"""
              {
                "version": "{{stableVersion}}",
                "tag": "v{{stableVersion}}",
                "publishedAtUtc": "2026-12-06T12:00:00Z",
                "releaseUrl": "https://github.com/Zuixi/ching-serials/releases/tag/v{{stableVersion}}",
                "notes": "{{notes}}",
                "installer": {
                  "fileName": "ChingSerials-{{stableVersion}}-win-x64-setup.exe",
                  "url": "https://github.com/Zuixi/ching-serials/releases/download/v{{stableVersion}}/ChingSerials-{{stableVersion}}-win-x64-setup.exe",
                  "sha256": "{{stableSha ?? defaultSha}}",
                  "sizeBytes": {{stableSize}}
                },
                "portable": {
                  "fileName": "ChingSerials-{{stableVersion}}-win-x64-portable.zip",
                  "url": "https://github.com/Zuixi/ching-serials/releases/download/v{{stableVersion}}/ChingSerials-{{stableVersion}}-win-x64-portable.zip",
                  "sha256": "{{stableSha ?? defaultSha}}",
                  "sizeBytes": {{stableSize}}
                }
              }
              """;

        var preJson = preReleaseVersion is null
            ? "null"
            : $$"""
              {
                "version": "{{preReleaseVersion}}",
                "tag": "v{{preReleaseVersion}}",
                "publishedAtUtc": "2026-12-06T13:00:00Z",
                "releaseUrl": "https://github.com/Zuixi/ching-serials/releases/tag/v{{preReleaseVersion}}",
                "notes": "Pre-release notes",
                "installer": {
                  "fileName": "ChingSerials-{{preReleaseVersion}}-win-x64-setup.exe",
                  "url": "https://github.com/Zuixi/ching-serials/releases/download/v{{preReleaseVersion}}/ChingSerials-{{preReleaseVersion}}-win-x64-setup.exe",
                  "sha256": "{{preReleaseSha ?? defaultSha}}",
                  "sizeBytes": {{preReleaseSize}}
                },
                "portable": {
                  "fileName": "ChingSerials-{{preReleaseVersion}}-win-x64-portable.zip",
                  "url": "https://github.com/Zuixi/ching-serials/releases/download/v{{preReleaseVersion}}/ChingSerials-{{preReleaseVersion}}-win-x64-portable.zip",
                  "sha256": "{{preReleaseSha ?? defaultSha}}",
                  "sizeBytes": {{preReleaseSize}}
                }
              }
              """;

        var json = $$"""
            {
              "schemaVersion": {{schemaVersion}},
              "generatedAtUtc": "2026-12-06T12:00:00Z",
              "stable": {{stableJson}},
              "prerelease": {{preJson}}
            }
            """;

        var utf8 = Encoding.UTF8.GetBytes(json);
        if (!includeBom)
        {
            return utf8;
        }

        var withBom = new byte[utf8.Length + 3];
        withBom[0] = 0xEF;
        withBom[1] = 0xBB;
        withBom[2] = 0xBF;
        Buffer.BlockCopy(utf8, 0, withBom, 3, utf8.Length);
        return withBom;
    }

    public static HttpResponseMessage JsonResponse(byte[] utf8, HttpStatusCode status = HttpStatusCode.OK, string? etag = null)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new ByteArrayContent(utf8),
        };
        if (etag is not null)
        {
            response.Headers.TryAddWithoutValidation("ETag", etag);
        }

        return response;
    }
}
