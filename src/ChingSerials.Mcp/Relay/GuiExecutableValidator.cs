using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;

namespace ChingSerials.Mcp.Relay;

internal sealed record GuiExecutableValidatorOptions
{
    /// <summary>Explicit executable path; defaults to the sibling of the current process.</summary>
    public string? ExplicitPath { get; init; }

    public string ExecutableName { get; init; } = "ChingSerials.App.exe";

    /// <summary>When true, the directory ACL check is skipped (temp test fixtures only).</summary>
    public bool SkipDirectoryAclCheck { get; init; }

    /// <summary>When true, the Authenticode probe is skipped (temp test fixtures only).</summary>
    public bool SkipSignatureCheck { get; init; }
}

/// <summary>
/// Resolves the sibling <c>ChingSerials.App.exe</c> and applies the binary-planting defenses from
/// Spec 12 §7.4 / ADR-0011 §2.6: absolute path, reparse-point rejection, other-user-writable
/// directory rejection, and a best-effort Authenticode check.
/// </summary>
internal sealed class GuiExecutableValidator : IGuiExecutableValidator
{
    private const FileSystemRights DangerousRights =
        FileSystemRights.WriteData
        | FileSystemRights.AppendData
        | FileSystemRights.WriteExtendedAttributes
        | FileSystemRights.Delete
        | FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.ChangePermissions
        | FileSystemRights.TakeOwnership;

    private static readonly SecurityIdentifier _trustedInstaller =
        new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    private readonly GuiExecutableValidatorOptions _options;

    public GuiExecutableValidator(GuiExecutableValidatorOptions? options = null) =>
        _options = options ?? new GuiExecutableValidatorOptions();

    public GuiExecutableValidation Validate()
    {
        string path;
        try
        {
            path = ResolveExecutablePath();
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return GuiExecutableValidation.Invalid(
                "Unable to resolve the sibling Ching Serials executable path.");
        }

        if (!Path.IsPathFullyQualified(path))
        {
            return GuiExecutableValidation.Invalid(
                "The Ching Serials executable path must be absolute.");
        }

        if (!File.Exists(path))
        {
            return GuiExecutableValidation.Invalid(
                $"The Ching Serials executable was not found at '{path}'.");
        }

        if (!string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            return GuiExecutableValidation.Invalid(
                "The Ching Serials executable must have an .exe extension.");
        }

        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                return GuiExecutableValidation.Invalid(
                    "The Ching Serials executable is a reparse point, which is not trusted for auto-launch.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return GuiExecutableValidation.Invalid(
                "Unable to inspect the Ching Serials executable attributes.");
        }

        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory))
        {
            return GuiExecutableValidation.Invalid(
                "The Ching Serials executable has no parent directory.");
        }

        try
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            {
                return GuiExecutableValidation.Invalid(
                    "The Ching Serials installation directory is a reparse point, which is not trusted for auto-launch.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return GuiExecutableValidation.Invalid(
                "Unable to inspect the Ching Serials installation directory.");
        }

        if (!_options.SkipDirectoryAclCheck && !IsDirectoryTrusted(directory))
        {
            return GuiExecutableValidation.Invalid(
                "The Ching Serials installation directory is writable by another user; refusing to auto-launch.");
        }

        if (!_options.SkipSignatureCheck)
        {
            var signatureError = CheckAuthenticode(path);
            if (signatureError is not null)
            {
                return GuiExecutableValidation.Invalid(signatureError);
            }
        }

        return GuiExecutableValidation.Valid(path);
    }

    private string ResolveExecutablePath()
    {
        if (!string.IsNullOrWhiteSpace(_options.ExplicitPath))
        {
            return Path.GetFullPath(_options.ExplicitPath);
        }

        var processDirectory = Path.GetDirectoryName(Environment.ProcessPath);
        if (string.IsNullOrEmpty(processDirectory))
        {
            throw new IOException("The current process has no executable directory.");
        }

        return Path.GetFullPath(Path.Combine(processDirectory, _options.ExecutableName));
    }

    private static bool IsDirectoryTrusted(string directory)
    {
        try
        {
            var security = new DirectoryInfo(directory).GetAccessControl(
                AccessControlSections.Access | AccessControlSections.Owner);

            foreach (FileSystemAccessRule rule in security.GetAccessRules(
                includeExplicit: true,
                includeInherited: true,
                targetType: typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow)
                {
                    continue;
                }

                if (IsTrustedSid((SecurityIdentifier)rule.IdentityReference))
                {
                    continue;
                }

                if ((rule.FileSystemRights & DangerousRights) != 0)
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException
            or IOException
            or PlatformNotSupportedException
            or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsTrustedSid(SecurityIdentifier sid)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User is { } user && sid.Equals(user))
        {
            return true;
        }

        return sid.IsWellKnown(WellKnownSidType.LocalSystemSid)
            || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)
            || sid.IsWellKnown(WellKnownSidType.CreatorOwnerSid)
            || sid.IsWellKnown(WellKnownSidType.LocalServiceSid)
            || sid.IsWellKnown(WellKnownSidType.NetworkServiceSid)
            || sid.Equals(_trustedInstaller);
    }

    private static string? CheckAuthenticode(string path)
    {
        X509Certificate? certificate = null;
        try
        {
#pragma warning disable SYSLIB0057 // Authenticode extraction has no non-obsolete replacement yet.
            certificate = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057

            using var certificate2 = new X509Certificate2(certificate);
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
            chain.ChainPolicy.VerificationTime = DateTime.UtcNow;

            return chain.Build(certificate2)
                ? null
                : "The Ching Serials executable's Authenticode signature is invalid.";
        }
        catch (CryptographicException) when (certificate is null)
        {
            // Unsigned local/dev builds are allowed; the ACL and reparse checks remain mandatory.
            return null;
        }
        catch (CryptographicException)
        {
            return "The Ching Serials executable's Authenticode signature could not be verified.";
        }
        finally
        {
            certificate?.Dispose();
        }
    }
}
