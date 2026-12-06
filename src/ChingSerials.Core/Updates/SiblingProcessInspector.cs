using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.System.Threading;

namespace ChingSerials.Core.Updates;

/// <summary>
/// Non-destructive pre-flight scanner locating sibling <c>ChingSerials.App</c>, <c>ChingSerials.Mcp</c>,
/// and <c>cserial</c> processes running from the installation directory before launching an in-place upgrade.
/// </summary>
public sealed class SiblingProcessInspector : ISiblingProcessInspector
{
    private static readonly string[] _siblingProcessNames =
    [
        "ChingSerials.App",
        "ChingSerials.Mcp",
        "cserial",
    ];

    internal readonly record struct ProcessCandidate(
        int ProcessId,
        string ProcessName,
        string? ExecutablePath,
        bool AccessDenied = false);

    private readonly Func<IReadOnlyList<ProcessCandidate>> _enumerateCandidates;

    public SiblingProcessInspector()
        : this(EnumerateLiveProcessCandidates)
    {
    }

    internal SiblingProcessInspector(Func<IReadOnlyList<ProcessCandidate>> enumerateCandidates)
    {
        ArgumentNullException.ThrowIfNull(enumerateCandidates);
        _enumerateCandidates = enumerateCandidates;
    }

    public SiblingProcessScanResult FindRunningInDirectory(string baseDirectory, int currentProcessId)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            return new SiblingProcessScanResult([]);
        }

        string canonicalBase;
        try
        {
            canonicalBase = UpdatePathHelper.CanonicalizeDirectoryPath(baseDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return new SiblingProcessScanResult([]);
        }

        var siblings = new List<SiblingProcessInfo>();
        var uninspectableCount = 0;

        foreach (var candidate in _enumerateCandidates())
        {
            if (candidate.ProcessId == currentProcessId)
            {
                continue;
            }

            if (candidate.AccessDenied)
            {
                uninspectableCount++;
                continue;
            }

            if (string.IsNullOrWhiteSpace(candidate.ExecutablePath))
            {
                continue;
            }

            try
            {
                if (UpdatePathHelper.IsFileUnderDirectory(candidate.ExecutablePath, canonicalBase))
                {
                    siblings.Add(new SiblingProcessInfo(
                        candidate.ProcessId,
                        candidate.ProcessName,
                        candidate.ExecutablePath));
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
            {
                // Ignore malformed process path values cleanly.
            }
        }

        return new SiblingProcessScanResult(siblings, uninspectableCount);
    }

    private static IReadOnlyList<ProcessCandidate> EnumerateLiveProcessCandidates()
    {
        var results = new List<ProcessCandidate>();

        foreach (var name in _siblingProcessNames)
        {
            Process[] matches;
            try
            {
                matches = Process.GetProcessesByName(name);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or PlatformNotSupportedException)
            {
                continue;
            }

            foreach (var proc in matches)
            {
                try
                {
                    var pid = proc.Id;
                    var path = TryQueryProcessImagePath(proc, out var accessDenied);
                    results.Add(new ProcessCandidate(pid, name, path, accessDenied));
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    // Process exited mid-scan.
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }

        return results;
    }

    private static string? TryQueryProcessImagePath(Process process, out bool accessDenied)
    {
        accessDenied = false;

        if (OperatingSystem.IsWindows())
        {
            var win32Path = TryQueryFullProcessImageName((uint)process.Id, out accessDenied);
            if (!string.IsNullOrEmpty(win32Path) || accessDenied)
            {
                return win32Path;
            }
        }

        try
        {
            return process.MainModule?.FileName;
        }
        catch (Win32Exception)
        {
            accessDenied = true;
            return null;
        }
        catch (InvalidOperationException)
        {
            // Process exited between enumeration and MainModule access.
            return null;
        }
    }

    private static string? TryQueryFullProcessImageName(uint pid, out bool accessDenied)
    {
        accessDenied = false;

        using var handle = PInvoke.OpenProcess_SafeHandle(
            PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION,
            false,
            pid);

        if (handle.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            // ERROR_ACCESS_DENIED (5) indicates a higher-integrity/other-user process we cannot inspect.
            accessDenied = err == 5;
            return null;
        }

        Span<char> buffer = stackalloc char[1024];
        var size = (uint)buffer.Length;
        if (PInvoke.QueryFullProcessImageName(handle, PROCESS_NAME_FORMAT.PROCESS_NAME_WIN32, buffer, ref size))
        {
            return new string(buffer[..(int)size]);
        }

        return null;
    }
}
