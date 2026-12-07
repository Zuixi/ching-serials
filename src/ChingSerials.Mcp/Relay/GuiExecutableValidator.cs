using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using ChingSerials.Core.Storage;
using Windows.Win32.Foundation;
using Windows.Win32.Security.WinTrust;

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

    /// <summary>Optional package-identity probe override (defaults to <see cref="WindowsPackageIdentity.Current"/>).</summary>
    public Func<PackageIdentityInfo>? PackageIdentityProvider { get; init; }

    /// <summary>Optional self-executable path override for packaged containment unit tests.</summary>
    public string? SelfExecutablePath { get; init; }
}

/// <summary>
/// Resolves the sibling <c>ChingSerials.App.exe</c> and applies the binary-planting defenses from
/// Spec 12 §7.4 / ADR-0011 §2.6: absolute path, full ancestor reparse-point rejection,
/// other-user-writable / untrusted-owner directory rejection, and real Win32 <c>WinVerifyTrust</c>
/// Authenticode verification with sibling signer matching.
/// </summary>
internal sealed partial class GuiExecutableValidator : IGuiExecutableValidator
{
    private const uint GenericAllRight = 0x1000_0000;
    private const uint GenericWriteRight = 0x4000_0000;
    private const uint TrustENoSignature = 0x800B_0100;

    private static readonly Guid _winTrustActionGenericVerifyV2 =
        new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    private const uint DangerousRightsMask =
        (uint)(FileSystemRights.WriteData
            | FileSystemRights.AppendData
            | FileSystemRights.WriteAttributes
            | FileSystemRights.WriteExtendedAttributes
            | FileSystemRights.Delete
            | FileSystemRights.DeleteSubdirectoriesAndFiles
            | FileSystemRights.ChangePermissions
            | FileSystemRights.TakeOwnership)
        | GenericAllRight
        | GenericWriteRight;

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

        // Inside an MSIX / Microsoft Store package, Windows AppX Code Integrity seals the entire
        // immutable PackageInstallPath via AppxSignature.p7x (individual companion PEs may not
        // carry embedded Authenticode certs, and WindowsApps may sit on a mounted volume).
        if (IsInsideTrustedMsixPackage(path))
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                return GuiExecutableValidation.Invalid(
                    "The Ching Serials executable is a reparse point, which is not trusted for auto-launch.");
            }

            return GuiExecutableValidation.Valid(path);
        }

        var reparseError = CheckReparsePoints(path);
        if (reparseError is not null)
        {
            return GuiExecutableValidation.Invalid(reparseError);
        }

        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory))
        {
            return GuiExecutableValidation.Invalid(
                "The Ching Serials executable has no parent directory.");
        }

        if (!_options.SkipDirectoryAclCheck && !IsDirectoryTrusted(directory))
        {
            return GuiExecutableValidation.Invalid(
                "The Ching Serials installation directory is writable or owned by another user; refusing to auto-launch.");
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

    private static string? CheckReparsePoints(string executablePath)
    {
        try
        {
            if ((File.GetAttributes(executablePath) & FileAttributes.ReparsePoint) != 0)
            {
                return "The Ching Serials executable is a reparse point, which is not trusted for auto-launch.";
            }

            var current = Path.GetDirectoryName(executablePath);
            var root = Path.GetPathRoot(executablePath);
            while (!string.IsNullOrEmpty(current))
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    return "A parent directory of Ching Serials is a reparse point, which is not trusted for auto-launch.";
                }

                if (string.Equals(current, root, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                current = Path.GetDirectoryName(current);
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "Unable to inspect the Ching Serials executable or parent directory attributes.";
        }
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

    private bool IsInsideTrustedMsixPackage(string targetExecutablePath)
    {
        var identity = (_options.PackageIdentityProvider ?? (static () => WindowsPackageIdentity.Current))();
        if (!identity.IsPackaged || string.IsNullOrWhiteSpace(identity.PackageInstallPath))
        {
            return false;
        }

        var selfPath = string.IsNullOrWhiteSpace(_options.SelfExecutablePath)
            ? Environment.ProcessPath
            : _options.SelfExecutablePath;
        if (string.IsNullOrWhiteSpace(selfPath))
        {
            return false;
        }

        return IsPathInsideDirectory(targetExecutablePath, identity.PackageInstallPath)
            && IsPathInsideDirectory(selfPath, identity.PackageInstallPath);
    }

    private static bool IsPathInsideDirectory(string filePath, string directoryPath)
    {
        try
        {
            var fullFile = Path.GetFullPath(filePath);
            var fullDir = Path.GetFullPath(directoryPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            return fullFile.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsDirectoryTrusted(string directory)
    {
        try
        {
            var security = new DirectoryInfo(directory).GetAccessControl(
                AccessControlSections.Access | AccessControlSections.Owner);

            if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner
                || !IsTrustedSid(owner))
            {
                return false;
            }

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

                if (((uint)rule.FileSystemRights & DangerousRightsMask) != 0)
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
        var targetStatus = VerifyAuthenticodeSignature(path);
        var selfPath = Environment.ProcessPath;
        var selfStatus = !string.IsNullOrWhiteSpace(selfPath) && File.Exists(selfPath)
            ? VerifyAuthenticodeSignature(selfPath)
            : TrustENoSignature;

        if (targetStatus == TrustENoSignature)
        {
            // Release builds where ChingSerials.Mcp.exe itself is Authenticode-signed MUST require
            // a matching valid signature on ChingSerials.App.exe. Unsigned local/dev builds are
            // permitted only when the relay binary is also unsigned (ACL + reparse checks remain mandatory).
            return selfStatus == 0
                ? "The Ching Serials executable is unsigned while the MCP relay is signed; refusing to auto-launch."
                : null;
        }

        if (targetStatus != 0)
        {
            return $"The Ching Serials executable's Authenticode signature failed verification (0x{targetStatus:X8}).";
        }

        if (selfStatus == 0 && !string.IsNullOrWhiteSpace(selfPath))
        {
            var selfThumbprint = TryGetSignerThumbprint(selfPath);
            var targetThumbprint = TryGetSignerThumbprint(path);
            if (string.IsNullOrEmpty(selfThumbprint)
                || !string.Equals(selfThumbprint, targetThumbprint, StringComparison.OrdinalIgnoreCase))
            {
                return "The Ching Serials executable's Authenticode signer does not match the MCP relay.";
            }
        }

        return null;
    }

    private static unsafe uint VerifyAuthenticodeSignature(string filePath)
    {
        fixed (char* filePathPtr = filePath)
        {
            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)sizeof(WINTRUST_FILE_INFO),
                pcwszFilePath = filePathPtr,
                hFile = HANDLE.Null,
                pgKnownSubject = null,
            };

            var trustData = new WINTRUST_DATA
            {
                cbStruct = (uint)sizeof(WINTRUST_DATA),
                pPolicyCallbackData = null,
                pSIPClientData = null,
                dwUIChoice = WINTRUST_DATA_UICHOICE.WTD_UI_NONE,
                fdwRevocationChecks = WINTRUST_DATA_REVOCATION_CHECKS.WTD_REVOKE_NONE,
                dwUnionChoice = WINTRUST_DATA_UNION_CHOICE.WTD_CHOICE_FILE,
                Anonymous = new WINTRUST_DATA._Anonymous_e__Union { pFile = &fileInfo },
                dwStateAction = WINTRUST_DATA_STATE_ACTION.WTD_STATEACTION_VERIFY,
                hWVTStateData = HANDLE.Null,
                pwszURLReference = default,
                dwProvFlags = WINTRUST_DATA_PROVIDER_FLAGS.WTD_CACHE_ONLY_URL_RETRIEVAL
                    | WINTRUST_DATA_PROVIDER_FLAGS.WTD_REVOCATION_CHECK_NONE,
                dwUIContext = WINTRUST_DATA_UICONTEXT.WTD_UICONTEXT_EXECUTE,
            };

            var action = _winTrustActionGenericVerifyV2;
            var invalidHwnd = (nint)(-1);
            var status = unchecked((uint)WinVerifyTrust(
                invalidHwnd,
                ref action,
                &trustData));

            // Always close the WinVerifyTrust state handle to avoid leaking native memory.
            trustData.dwStateAction = WINTRUST_DATA_STATE_ACTION.WTD_STATEACTION_CLOSE;
            _ = WinVerifyTrust(invalidHwnd, ref action, &trustData);

            return status;
        }
    }

    [LibraryImport("wintrust.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int WinVerifyTrust(
        nint hwnd,
        ref Guid pgActionID,
        void* pWVTData);

    private static string? TryGetSignerThumbprint(string filePath)
    {
        try
        {
#pragma warning disable SYSLIB0057 // Authenticode signer extraction has no non-obsolete BCL replacement yet.
            using var cert = X509Certificate.CreateFromSignedFile(filePath);
#pragma warning restore SYSLIB0057
            using var cert2 = new X509Certificate2(cert);
            return cert2.Thumbprint;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
