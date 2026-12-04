using System.Security.Cryptography;
using System.Text;

namespace ChingSerials.Core.Mcp;

/// <summary>Deterministic session-scoped Named Pipe and launch-mutex names (Spec 12 §2.3).</summary>
public static class McpPipeName
{
    public const string PipePrefix = "ChingSerials.Mcp.v1.";
    public const string LaunchMutexPrefix = @"Local\ChingSerials.Mcp.Launch.";

    /// <summary>
    /// Builds the suffix <c>s&lt;sessionId&gt;</c> plus, in Portable mode, a dot and the first 8
    /// lowercase hex characters of SHA-256 over the normalized data directory.
    /// </summary>
    public static string ComputeSuffix(int sessionId, bool isPortableMode, string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);

        var suffix = $"s{sessionId}";
        return isPortableMode
            ? $"{suffix}.{ComputePortableHash(dataDirectory)}"
            : suffix;
    }

    /// <summary>Pipe name: <c>ChingSerials.Mcp.v1.&lt;suffix&gt;</c>.</summary>
    public static string ComputePipeName(int sessionId, bool isPortableMode, string dataDirectory) =>
        PipePrefix + ComputeSuffix(sessionId, isPortableMode, dataDirectory);

    /// <summary>Launch single-flight mutex: <c>Local\ChingSerials.Mcp.Launch.&lt;suffix&gt;</c>.</summary>
    public static string ComputeLaunchMutexName(int sessionId, bool isPortableMode, string dataDirectory) =>
        LaunchMutexPrefix + ComputeSuffix(sessionId, isPortableMode, dataDirectory);

    /// <summary>First 8 lowercase hex characters of SHA-256 over the normalized data directory.</summary>
    public static string ComputePortableHash(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);

        var normalized = Normalize(dataDirectory);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(digest)[..8].ToLowerInvariant();
    }

    private static string Normalize(string path)
    {
        var full = Path.GetFullPath(path.Trim());
        var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return OperatingSystem.IsWindows() ? trimmed.ToLowerInvariant() : trimmed;
    }
}
