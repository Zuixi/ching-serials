using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace ChingSerials.Core.Mcp;

/// <summary>DPAPI <c>CurrentUser</c> protection for the MCP Bearer token.</summary>
internal static class McpSecretProtector
{
    internal static readonly byte[] Entropy = "ChingSerials.Mcp.v1"u8.ToArray();

    internal static string GenerateToken()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Base64UrlEncode(bytes);
    }

    internal static string Protect(string token)
    {
        var plain = Encoding.UTF8.GetBytes(token);
        var protectedBytes = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(protectedBytes);
    }

    internal static bool TryUnprotect(string protectedBase64, out string? token)
    {
        token = null;
        if (string.IsNullOrWhiteSpace(protectedBase64))
        {
            return false;
        }

        try
        {
            var protectedBytes = Convert.FromBase64String(protectedBase64);
            var plain = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
            token = Encoding.UTF8.GetString(plain);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static string Base64UrlEncode(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
}

/// <summary>Current-user-only ACL and remote-path helpers for MCP-owned files and folders.</summary>
public static class McpFileSecurity
{
    /// <summary>
    /// True when <paramref name="path"/> points at a UNC/network location (for example
    /// <c>\\server\share\...</c>, <c>//server/share/...</c>, <c>/\server\share\...</c>,
    /// <c>\\?\UNC\...</c>, or a mapped SMB/network drive such as <c>Z:\...</c>). DPAPI
    /// <c>CurrentUser</c> protection does not travel with a folder copied to another machine, so MCP
    /// HTTP and capture must treat such a data directory as unsupported.
    /// </summary>
    public static bool IsUncOrRemotePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var trimmed = path.Trim();
        var normalizedSlashes = trimmed.Replace('/', '\\');

        if (normalizedSlashes.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            || normalizedSlashes.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string candidateForDriveCheck;
        if ((normalizedSlashes.StartsWith(@"\\?\", StringComparison.Ordinal)
                || normalizedSlashes.StartsWith(@"\\.\", StringComparison.Ordinal))
            && normalizedSlashes.Length >= 6
            && char.IsAsciiLetter(normalizedSlashes[4])
            && normalizedSlashes[5] == ':')
        {
            // Local extended-length/device drive path (e.g. \\?\C:\Users\...): strip prefix and check drive type.
            candidateForDriveCheck = normalizedSlashes[4..];
        }
        else if (normalizedSlashes.StartsWith(@"\\", StringComparison.Ordinal))
        {
            // Regular UNC path (including mixed-slash /\server\share) or non-drive device path.
            return true;
        }
        else
        {
            candidateForDriveCheck = trimmed;
        }

        try
        {
            var fullPath = Path.GetFullPath(candidateForDriveCheck);
            if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return true;
            }

            var root = Path.GetPathRoot(fullPath);
            if (!string.IsNullOrWhiteSpace(root)
                && root.Length >= 2
                && char.IsAsciiLetter(root[0])
                && root[1] == ':')
            {
                var drive = new DriveInfo(root);
                return drive.DriveType == DriveType.Network;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Malformed or inaccessible path: fall back to syntax-only classification.
        }

        return false;
    }

    /// <summary>Replaces the file DACL with owner + current user full control (inheritance disabled).</summary>
    public static void ApplyCurrentUserOnlyDacl(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var sid = GetCurrentUserSid();
        var fileInfo = new FileInfo(filePath);
        try
        {
            var security = CreateFileSecurity(sid, includeOwner: true);
            fileInfo.SetAccessControl(security);
        }
        catch (PrivilegeNotHeldException)
        {
            // When the file is owned by another SID (e.g. BUILTIN\Administrators from a prior elevated run)
            // and the current process lacks SeRestorePrivilege, apply the DACL without changing owner.
            var daclOnly = CreateFileSecurity(sid, includeOwner: false);
            fileInfo.SetAccessControl(daclOnly);
        }
    }

    /// <summary>Replaces the directory DACL with owner + current user full control (inheritance disabled).</summary>
    public static void ApplyCurrentUserOnlyDaclToDirectory(string directoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var sid = GetCurrentUserSid();
        var directoryInfo = new DirectoryInfo(directoryPath);
        try
        {
            var security = CreateDirectorySecurity(sid, includeOwner: true);
            directoryInfo.SetAccessControl(security);
        }
        catch (PrivilegeNotHeldException)
        {
            var daclOnly = CreateDirectorySecurity(sid, includeOwner: false);
            directoryInfo.SetAccessControl(daclOnly);
        }
    }

    private static FileSecurity CreateFileSecurity(SecurityIdentifier sid, bool includeOwner)
    {
        var security = new FileSecurity();
        if (includeOwner)
        {
            security.SetOwner(sid);
        }

        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            sid,
            FileSystemRights.FullControl,
            InheritanceFlags.None,
            PropagationFlags.None,
            AccessControlType.Allow));
        return security;
    }

    private static DirectorySecurity CreateDirectorySecurity(SecurityIdentifier sid, bool includeOwner)
    {
        var security = new DirectorySecurity();
        if (includeOwner)
        {
            security.SetOwner(sid);
        }

        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            sid,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        return security;
    }

    private static SecurityIdentifier GetCurrentUserSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User
            ?? throw new InvalidOperationException("The current Windows identity has no user SID.");
    }
}
