using System.Buffers;

namespace ChingSerials.Core.Updates;

/// <summary>
/// Compile-time HTTPS host, path, ETag, SHA-256, and artifact filename validation policy.
/// Enforces Spec 14 invariant U2/U3 with zero user-configurable mirror override.
/// </summary>
public static class UpdateHostPolicy
{
    public const string ManifestHost = "zuixi.github.io";
    public const string ManifestPath = "/ching-serials/updates/latest.json";
    public const string GitHubHost = "github.com";
    public const string RepoPathPrefix = "/Zuixi/ching-serials/";
    public const string ReleaseDownloadPathPrefix = "/Zuixi/ching-serials/releases/download/";

    public static readonly Uri ManifestUri = new("https://zuixi.github.io/ching-serials/updates/latest.json");
    public static readonly Uri PrivacyPolicyUri = new("https://zuixi.github.io/ching-serials/privacy.html");
    public static readonly Uri StoreDownloadsAndUpdatesUri = new("ms-windows-store://downloadsandupdates");
    public static readonly Uri RepositoryPageUri = new("https://github.com/Zuixi/ching-serials");
    public static readonly Uri ReleasesPageUri = new("https://github.com/Zuixi/ching-serials/releases");
    public static readonly Uri DocsPageUri = new("https://github.com/Zuixi/ching-serials#readme");
    public static readonly Uri IssuesPageUri = new("https://github.com/Zuixi/ching-serials/issues");

    /// <summary>
    /// Builds a Microsoft Store protocol URI for the app's product page when a valid Store
    /// ProductId is configured, falling back to the Store Downloads &amp; Updates view.
    /// </summary>
    public static Uri BuildStoreUpdatesUri(string? storeProductId)
    {
        if (!string.IsNullOrWhiteSpace(storeProductId))
        {
            var trimmed = storeProductId.Trim();
            if (trimmed.Length is >= 8 and <= 32 && trimmed.All(static c => char.IsAsciiLetterOrDigit(c)))
            {
                return new Uri($"ms-windows-store://pdp/?productid={trimmed}");
            }
        }

        return StoreDownloadsAndUpdatesUri;
    }

    private static readonly string[] _allowedRedirectArtifactHosts =
    [
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com",
    ];

    private static readonly HashSet<string> _reservedWindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly SearchValues<char> _forbiddenFileNameChars =
        SearchValues.Create([':', '*', '?', '"', '<', '>', '|', '/', '\\']);

    public static bool IsAllowedManifestUri(Uri? uri) =>
        IsSafeHttpsDnsUri(uri)
        && string.Equals(uri.Host, ManifestHost, StringComparison.OrdinalIgnoreCase)
        && string.Equals(uri.AbsolutePath, ManifestPath, StringComparison.OrdinalIgnoreCase);

    public static bool IsAllowedInitialArtifactUri(Uri? uri) =>
        IsSafeHttpsDnsUri(uri)
        && string.Equals(uri.Host, GitHubHost, StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.StartsWith(ReleaseDownloadPathPrefix, StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.Length > ReleaseDownloadPathPrefix.Length;

    public static bool IsAllowedRedirectArtifactUri(Uri? uri)
    {
        if (!IsSafeHttpsDnsUri(uri))
        {
            return false;
        }

        for (var i = 0; i < _allowedRedirectArtifactHosts.Length; i++)
        {
            if (string.Equals(uri.Host, _allowedRedirectArtifactHosts[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsAllowedReleasePageUri(Uri? uri) =>
        IsSafeHttpsDnsUri(uri)
        && string.Equals(uri.Host, GitHubHost, StringComparison.OrdinalIgnoreCase)
        && (string.Equals(uri.AbsolutePath, "/Zuixi/ching-serials", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.StartsWith(RepoPathPrefix, StringComparison.OrdinalIgnoreCase));

    public static bool IsValidSha256Hex(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != 64)
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            var isHex = (ch is >= '0' and <= '9')
                || (ch is >= 'a' and <= 'f')
                || (ch is >= 'A' and <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Validates RFC 9110 ETag syntax (<c>"..."</c> or <c>W/"..."</c>, &lt;= 128 printable ASCII chars)
    /// so malformed stored/server headers never throw <see cref="FormatException"/>.
    /// </summary>
    public static bool IsValidETag(string? etag)
    {
        if (string.IsNullOrEmpty(etag) || etag.Length > 128)
        {
            return false;
        }

        var span = etag.AsSpan();
        if (span.StartsWith("W/", StringComparison.Ordinal))
        {
            span = span[2..];
        }

        if (span.Length < 2 || span[0] != '"' || span[^1] != '"')
        {
            return false;
        }

        for (var i = 1; i < span.Length - 1; i++)
        {
            var ch = span[i];
            if (ch < 0x21 || ch > 0x7E || ch == '"')
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsSafeArtifactFileName(string? fileName, string requiredExtension)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requiredExtension);

        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 128)
        {
            return false;
        }

        if (fileName[^1] == '.' || fileName[^1] == ' ' || fileName[0] == ' ')
        {
            return false;
        }

        if (fileName.Contains("..", StringComparison.Ordinal)
            || fileName.AsSpan().IndexOfAny(_forbiddenFileNameChars) >= 0)
        {
            return false;
        }

        for (var i = 0; i < fileName.Length; i++)
        {
            var ch = fileName[i];
            if (char.IsControl(ch) || ch is '\u202A' or '\u202B' or '\u202C' or '\u202D' or '\u202E' or '\u2066' or '\u2067' or '\u2068' or '\u2069')
            {
                return false;
            }
        }

        if (Path.IsPathRooted(fileName)
            || !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            return false;
        }

        if (!fileName.EndsWith(requiredExtension, StringComparison.OrdinalIgnoreCase)
            || fileName.Length <= requiredExtension.Length)
        {
            return false;
        }

        var stem = fileName[..^requiredExtension.Length];
        var baseDeviceName = stem.Split('.')[0];
        if (_reservedWindowsDeviceNames.Contains(baseDeviceName))
        {
            return false;
        }

        return true;
    }

    private static bool IsSafeHttpsDnsUri([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] Uri? uri) =>
        uri is not null
        && uri.IsAbsoluteUri
        && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && uri.HostNameType == UriHostNameType.Dns
        && uri.IsDefaultPort
        && string.IsNullOrEmpty(uri.UserInfo);
}
