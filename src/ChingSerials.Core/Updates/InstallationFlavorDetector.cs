using ChingSerials.Core.Storage;
using Microsoft.Win32;

namespace ChingSerials.Core.Updates;

/// <summary>
/// Distinguishes Microsoft Store / MSIX packages, Inno Setup installations, and extracted
/// Portable ZIP bundles (including ZIPs extracted without <c>portable.txt</c> and copied
/// installation folders) per Spec 14 §5.1 / U7 and ADR-0015.
/// </summary>
public sealed class InstallationFlavorDetector : IInstallationFlavorDetector
{
    public const string InnoUninstallSubKeyPath =
        @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{B4B7C0A1-6D2F-4C6B-9F2A-3E8D5A1C7B90}_is1";

    private readonly Func<bool> _isPackagedProcess;
    private readonly Func<IReadOnlyList<string>> _readRegisteredInstallLocations;
    private readonly Func<string, bool> _hasUninstallerExecutable;

    public InstallationFlavorDetector()
        : this(
            static () => WindowsPackageIdentity.Current.IsPackaged,
            ReadInnoInstallLocationsFromRegistry,
            HasAdjacentInnoUninstaller)
    {
    }

    internal InstallationFlavorDetector(
        Func<IReadOnlyList<string>> readRegisteredInstallLocations,
        Func<string, bool> hasUninstallerExecutable)
        : this(static () => false, readRegisteredInstallLocations, hasUninstallerExecutable)
    {
    }

    internal InstallationFlavorDetector(
        Func<bool> isPackagedProcess,
        Func<IReadOnlyList<string>> readRegisteredInstallLocations,
        Func<string, bool> hasUninstallerExecutable)
    {
        ArgumentNullException.ThrowIfNull(isPackagedProcess);
        ArgumentNullException.ThrowIfNull(readRegisteredInstallLocations);
        ArgumentNullException.ThrowIfNull(hasUninstallerExecutable);

        _isPackagedProcess = isPackagedProcess;
        _readRegisteredInstallLocations = readRegisteredInstallLocations;
        _hasUninstallerExecutable = hasUninstallerExecutable;
    }

    public InstallationFlavor Detect(string baseDirectory, bool isPortableMode)
    {
        if (_isPackagedProcess())
        {
            return InstallationFlavor.Store;
        }

        if (isPortableMode || string.IsNullOrWhiteSpace(baseDirectory))
        {
            return InstallationFlavor.Portable;
        }

        string canonicalBase;
        try
        {
            canonicalBase = UpdatePathHelper.CanonicalizeDirectoryPath(baseDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return InstallationFlavor.Portable;
        }

        var registeredLocations = _readRegisteredInstallLocations();
        var sawAnyRegisteredLocation = false;

        foreach (var rawLocation in registeredLocations)
        {
            if (string.IsNullOrWhiteSpace(rawLocation))
            {
                continue;
            }

            sawAnyRegisteredLocation = true;
            try
            {
                var canonicalRegistered = UpdatePathHelper.CanonicalizeDirectoryPath(rawLocation);
                if (string.Equals(canonicalRegistered, canonicalBase, StringComparison.OrdinalIgnoreCase))
                {
                    return InstallationFlavor.Installed;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
            {
                // Ignore malformed registry path values.
            }
        }

        // If an Inno Uninstall registry entry exists for a DIFFERENT folder, this instance is a copied
        // folder — classify as Portable so setup.exe does not overwrite the original install location.
        if (sawAnyRegisteredLocation)
        {
            return InstallationFlavor.Portable;
        }

        // Only when no Inno registry entry exists at all, fall back to adjacent unins*.exe detection.
        return _hasUninstallerExecutable(canonicalBase)
            ? InstallationFlavor.Installed
            : InstallationFlavor.Portable;
    }

    private static IReadOnlyList<string> ReadInnoInstallLocationsFromRegistry()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var results = new List<string>(2);
        ReadFromHive(RegistryHive.CurrentUser, RegistryView.Registry64, results);
        ReadFromHive(RegistryHive.CurrentUser, RegistryView.Registry32, results);
        ReadFromHive(RegistryHive.LocalMachine, RegistryView.Registry64, results);
        ReadFromHive(RegistryHive.LocalMachine, RegistryView.Registry32, results);
        return results;
    }

    private static void ReadFromHive(RegistryHive hive, RegistryView view, List<string> target)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var uninstallKey = baseKey.OpenSubKey(InnoUninstallSubKeyPath, writable: false);
            if (uninstallKey?.GetValue("InstallLocation") is string location && !string.IsNullOrWhiteSpace(location))
            {
                target.Add(location);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            // Best-effort registry probe; inaccessible hives never fail detection.
        }
    }

    private static bool HasAdjacentInnoUninstaller(string directoryPath)
    {
        try
        {
            if (!Directory.Exists(directoryPath))
            {
                return false;
            }

            return Directory.EnumerateFiles(directoryPath, "unins*.exe", SearchOption.TopDirectoryOnly).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
