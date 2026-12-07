using System.Runtime.InteropServices;

namespace ChingSerials.Core.Storage;

/// <summary>
/// Process-level MSIX / Microsoft Store package identity snapshot queried via Win32 AppModel APIs
/// without taking any WinRT or Windows App SDK dependency in <c>ChingSerials.Core</c>.
/// </summary>
public sealed record PackageIdentityInfo(
    string? PackageFullName,
    string? PackageFamilyName,
    string? PackageInstallPath)
{
    public static PackageIdentityInfo Unpackaged { get; } = new(null, null, null);

    public bool IsPackaged =>
        !string.IsNullOrWhiteSpace(PackageFullName)
        && !string.IsNullOrWhiteSpace(PackageFamilyName);
}

/// <summary>
/// Detects MSIX package identity and resolves physical Store storage / <c>AppExecutionAlias</c>
/// paths for all three executables (<c>ChingSerials.App.exe</c>, <c>ChingSerials.Mcp.exe</c>,
/// and <c>cserial.exe</c>).
/// </summary>
public static partial class WindowsPackageIdentity
{
    public const string AppExecutionAliasName = "ching-serials.exe";
    public const string McpExecutionAliasName = "ChingSerials.Mcp.exe";
    public const string CliExecutionAliasName = "cserial.exe";

    private const int ErrorSuccess = 0;
    private const int ErrorInsufficientBuffer = 122;
    private const int AppModelErrorNoPackage = 15700;

    private static readonly Lazy<PackageIdentityInfo> _current = new(QueryCurrentProcessIdentity);

    public static PackageIdentityInfo Current => _current.Value;

    /// <summary>
    /// Resolves the physical local application data path for <paramref name="appFolderName"/>.
    /// When running inside an MSIX package, returns the physical AppData VFS backing path
    /// (<c>%LOCALAPPDATA%\Packages\&lt;PFN&gt;\LocalCache\Local\&lt;app&gt;</c>) so Explorer,
    /// external scripts, and companion executables all agree on the exact same real directory.
    /// </summary>
    public static string ResolvePhysicalLocalAppDataPath(
        string localAppDataDirectory,
        string appFolderName,
        string? packageFamilyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localAppDataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(appFolderName);

        if (string.IsNullOrWhiteSpace(packageFamilyName))
        {
            return Path.Combine(localAppDataDirectory, appFolderName);
        }

        return Path.Combine(
            localAppDataDirectory,
            "Packages",
            packageFamilyName.Trim(),
            "LocalCache",
            "Local",
            appFolderName);
    }

    /// <summary>
    /// Builds the stable per-user <c>WindowsApps</c> execution alias path (e.g.
    /// <c>%LOCALAPPDATA%\Microsoft\WindowsApps\ChingSerials.Mcp.exe</c>) which survives
    /// Microsoft Store version upgrades without changing directory names.
    /// </summary>
    public static string BuildUserAppExecutionAliasPath(string aliasExeName, string? localAppDataDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasExeName);

        var root = string.IsNullOrWhiteSpace(localAppDataDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localAppDataDirectory;
        return string.IsNullOrWhiteSpace(root)
            ? aliasExeName
            : Path.Combine(root, "Microsoft", "WindowsApps", aliasExeName);
    }

    /// <summary>
    /// Returns an existing per-user <c>AppExecutionAlias</c> path for <paramref name="aliasExeName"/>,
    /// checking both the top-level <c>WindowsApps</c> directory and the package-family subdirectory.
    /// </summary>
    public static string? TryResolveExistingAppExecutionAliasPath(
        string aliasExeName,
        string? localAppDataDirectory = null,
        string? packageFamilyName = null)
    {
        if (string.IsNullOrWhiteSpace(aliasExeName))
        {
            return null;
        }

        var root = string.IsNullOrWhiteSpace(localAppDataDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localAppDataDirectory;
        if (string.IsNullOrWhiteSpace(root))
        {
            return null;
        }

        var windowsApps = Path.Combine(root, "Microsoft", "WindowsApps");
        var topLevelCandidate = Path.Combine(windowsApps, aliasExeName);
        if (Path.Exists(topLevelCandidate))
        {
            return topLevelCandidate;
        }

        var pfn = string.IsNullOrWhiteSpace(packageFamilyName)
            ? Current.PackageFamilyName
            : packageFamilyName.Trim();
        if (!string.IsNullOrWhiteSpace(pfn))
        {
            var packageScopedCandidate = Path.Combine(windowsApps, pfn, aliasExeName);
            if (Path.Exists(packageScopedCandidate))
            {
                return packageScopedCandidate;
            }
        }

        return null;
    }

    private static unsafe PackageIdentityInfo QueryCurrentProcessIdentity()
    {
        if (!OperatingSystem.IsWindows())
        {
            return PackageIdentityInfo.Unpackaged;
        }

        var fullName = QueryAppModelString(GetCurrentPackageFullName);
        if (string.IsNullOrWhiteSpace(fullName))
        {
            return PackageIdentityInfo.Unpackaged;
        }

        var familyName = QueryAppModelString(GetCurrentPackageFamilyName);
        var installPath = QueryAppModelString(GetCurrentPackagePath);
        return new PackageIdentityInfo(fullName, familyName, installPath);
    }

    private unsafe delegate int AppModelStringQuery(ref uint length, char* buffer);

    private static unsafe string? QueryAppModelString(AppModelStringQuery query)
    {
        try
        {
            uint length = 0;
            var status = query(ref length, null);
            if (status == AppModelErrorNoPackage || status != ErrorInsufficientBuffer || length == 0)
            {
                return null;
            }

            var buffer = new char[length];
            fixed (char* ptr = buffer)
            {
                status = query(ref length, ptr);
            }

            if (status != ErrorSuccess || length == 0)
            {
                return null;
            }

            var charCount = Math.Min((int)length, buffer.Length);
            var text = new string(buffer, 0, charCount).TrimEnd('\0');
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int GetCurrentPackageFullName(ref uint packageFullNameLength, char* packageFullName);

    [LibraryImport("kernel32.dll", SetLastError = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int GetCurrentPackageFamilyName(ref uint packageFamilyNameLength, char* packageFamilyName);

    [LibraryImport("kernel32.dll", SetLastError = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int GetCurrentPackagePath(ref uint pathLength, char* path);
}
