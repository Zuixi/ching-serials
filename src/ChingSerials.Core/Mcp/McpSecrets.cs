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
    /// <c>\\server\share\...</c>, <c>//server/share/...</c>, or <c>\\?\UNC\...</c>). DPAPI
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
        return trimmed.StartsWith(@"\\", StringComparison.Ordinal)
            || trimmed.StartsWith("//", StringComparison.Ordinal);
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
        var security = new FileSecurity();
        security.SetOwner(sid);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            sid,
            FileSystemRights.FullControl,
            InheritanceFlags.None,
            PropagationFlags.None,
            AccessControlType.Allow));
        fileInfo.SetAccessControl(security);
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
        var security = new DirectorySecurity();
        security.SetOwner(sid);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            sid,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        directoryInfo.SetAccessControl(security);
    }

    private static SecurityIdentifier GetCurrentUserSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User
            ?? throw new InvalidOperationException("The current Windows identity has no user SID.");
    }
}
