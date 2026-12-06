using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using ChingSerials.Core.Mcp;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;

namespace ChingSerials.Core.Updates;

/// <summary>
/// Windows path canonicalization, private update-cache directory hardening, and Known Folder resolution.
/// </summary>
public static class UpdatePathHelper
{
    public const string UpdatesSubdirectoryName = "Updates";
    public const string AppFolderName = "ChingSerials";

    /// <summary>
    /// Canonicalizes a directory path (expanding 8.3 short paths, resolving symlinks when possible,
    /// and trimming trailing separators) for safe case-insensitive directory equality/containment checks.
    /// </summary>
    public static string CanonicalizeDirectoryPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var full = Path.GetFullPath(path.Trim());
        if (OperatingSystem.IsWindows())
        {
            full = TryExpandLongPath(full);
            full = TryResolveLinkTarget(full);
        }

        return TrimTrailingSeparators(full);
    }

    /// <summary>
    /// Canonicalizes a file path (expanding 8.3 short names on Windows) without failing if the file does not exist.
    /// </summary>
    public static string CanonicalizeFilePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var full = Path.GetFullPath(path.Trim());
        if (OperatingSystem.IsWindows())
        {
            full = TryExpandLongPath(full);
        }

        return full;
    }

    public static bool IsUncPath(string path) =>
        !string.IsNullOrWhiteSpace(path)
        && (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal));

    /// <summary>
    /// Returns true if <paramref name="filePath"/> resides strictly inside <paramref name="directoryPath"/>
    /// (preventing <c>C:\App</c> from matching <c>C:\App2\file.exe</c>).
    /// </summary>
    public static bool IsFileUnderDirectory(string filePath, string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(directoryPath))
        {
            return false;
        }

        var canonicalDir = CanonicalizeDirectoryPath(directoryPath);
        var canonicalFile = CanonicalizeFilePath(filePath);
        var prefix = canonicalDir.EndsWith(Path.DirectorySeparatorChar)
            ? canonicalDir
            : canonicalDir + Path.DirectorySeparatorChar;

        return canonicalFile.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolves and prepares the private per-user update cache directory
    /// (<c>%LOCALAPPDATA%\ChingSerials\Updates</c>), verifying it is non-UNC, not a reparse point,
    /// and hardened with a current-user-only DACL (Spec 14 U12).
    /// </summary>
    public static string EnsurePrivateUpdateCacheDirectory(string? localAppDataOverride = null)
    {
        var localAppData = string.IsNullOrWhiteSpace(localAppDataOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localAppDataOverride;

        if (string.IsNullOrWhiteSpace(localAppData) || IsUncPath(localAppData))
        {
            throw new IOException("LocalApplicationData is unavailable or points to a UNC path.");
        }

        var appRoot = Path.Combine(localAppData, AppFolderName);
        var updatesDir = Path.Combine(appRoot, UpdatesSubdirectoryName);

        EnsureNotReparsePointIfExists(appRoot);
        EnsureNotReparsePointIfExists(updatesDir);

        Directory.CreateDirectory(updatesDir);

        EnsureNotReparsePointIfExists(updatesDir);
        TryApplyCurrentUserDacl(updatesDir);
        return updatesDir;
    }

    /// <summary>
    /// Resolves a writable destination directory for Portable ZIP downloads using the Spec 14 §5.3
    /// fallback chain: Windows Known Folder Downloads -&gt; <c>&lt;DataDirectory&gt;\updates</c> -&gt;
    /// private <c>%LOCALAPPDATA%\ChingSerials\Updates</c>.
    /// </summary>
    public static string ResolvePortableDownloadDirectory(string dataDirectory, string? localAppDataOverride = null)
    {
        var candidates = new List<string>(3);

        var downloads = TryGetWindowsDownloadsFolder();
        if (!string.IsNullOrWhiteSpace(downloads))
        {
            candidates.Add(downloads);
        }

        if (!string.IsNullOrWhiteSpace(dataDirectory))
        {
            candidates.Add(Path.Combine(dataDirectory, "updates"));
        }

        var localAppData = string.IsNullOrWhiteSpace(localAppDataOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localAppDataOverride;
        if (!string.IsNullOrWhiteSpace(localAppData) && !IsUncPath(localAppData))
        {
            candidates.Add(Path.Combine(localAppData, AppFolderName, UpdatesSubdirectoryName));
        }

        foreach (var candidate in candidates)
        {
            if (TryProbeWritableDirectory(candidate))
            {
                return candidate;
            }
        }

        throw new IOException("No writable download directory is available for the portable update archive.");
    }

    public static string? TryGetWindowsDownloadsFolder()
    {
        if (OperatingSystem.IsWindows())
        {
            var known = TryQueryKnownFolderDownloads();
            if (!string.IsNullOrWhiteSpace(known))
            {
                return known;
            }
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            return Path.Combine(profile, "Downloads");
        }

        return null;
    }

    private static unsafe string? TryQueryKnownFolderDownloads()
    {
        PWSTR ppszPath = default;
        try
        {
            var folderId = PInvoke.FOLDERID_Downloads;
            var hr = PInvoke.SHGetKnownFolderPath(in folderId, (uint)KNOWN_FOLDER_FLAG.KF_FLAG_DEFAULT, hToken: null, out ppszPath);
            if (hr.Succeeded && ppszPath.Value is not null)
            {
                return ppszPath.ToString();
            }

            return null;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or SEHException)
        {
            return null;
        }
        finally
        {
            if (ppszPath.Value is not null)
            {
                PInvoke.CoTaskMemFree(ppszPath.Value);
            }
        }
    }

    private static unsafe string TryExpandLongPath(string path)
    {
        try
        {
            var buffer = new char[Math.Max(260, path.Length + 64)];
            fixed (char* srcPtr = path)
            fixed (char* dstPtr = buffer)
            {
                var required = PInvoke.GetLongPathName(new PCWSTR(srcPtr), new PWSTR(dstPtr), (uint)buffer.Length);
                if (required == 0)
                {
                    return path;
                }

                if (required < buffer.Length)
                {
                    return new string(dstPtr, 0, (int)required);
                }

                var larger = new char[required + 1];
                fixed (char* largePtr = larger)
                {
                    var written = PInvoke.GetLongPathName(new PCWSTR(srcPtr), new PWSTR(largePtr), (uint)larger.Length);
                    if (written > 0 && written < larger.Length)
                    {
                        return new string(largePtr, 0, (int)written);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or IOException)
        {
            // Keep original full path when GetLongPathName cannot resolve (e.g. path doesn't exist yet).
        }

        return path;
    }

    private static string TryResolveLinkTarget(string directoryPath)
    {
        try
        {
            var info = new DirectoryInfo(directoryPath);
            if (info.Exists && info.LinkTarget is not null)
            {
                var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
                if (resolved is not null)
                {
                    return resolved.FullName;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep un-resolved path if link inspection fails.
        }

        return directoryPath;
    }

    private static string TrimTrailingSeparators(string path)
    {
        var root = Path.GetPathRoot(path);
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!string.IsNullOrEmpty(root) && trimmed.Length < root.Length)
        {
            return root;
        }

        return trimmed;
    }

    private static void EnsureNotReparsePointIfExists(string directoryPath)
    {
        if (!Directory.Exists(directoryPath))
        {
            return;
        }

        var attrs = File.GetAttributes(directoryPath);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"Refusing to use reparse point as update cache directory: '{directoryPath}'.");
        }
    }

    private static void TryApplyCurrentUserDacl(string directoryPath)
    {
        try
        {
            McpFileSecurity.ApplyCurrentUserOnlyDaclToDirectory(directoryPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or PlatformNotSupportedException or NotSupportedException
            or InvalidOperationException or PrivilegeNotHeldException)
        {
            Trace.TraceWarning(
                $"[ChingSerials.Core.Updates] Unable to apply current-user DACL to '{directoryPath}': {ex.Message}");
        }
    }

    private static bool TryProbeWritableDirectory(string directoryPath)
    {
        try
        {
            Directory.CreateDirectory(directoryPath);
            var probeFile = Path.Combine(directoryPath, $".chingserials-write-probe-{Guid.NewGuid():N}.tmp");
            using (new FileStream(probeFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                // Creation + DeleteOnClose confirms write permissions without leaving residue.
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }
}
