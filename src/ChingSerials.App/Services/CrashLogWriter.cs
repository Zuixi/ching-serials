using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace ChingSerials.App.Services;

/// <summary>
/// Snapshot of application and display state captured when an unhandled exception is logged.
/// Pure data record with zero UI dependencies so it can be formatted from any thread and unit-tested.
/// </summary>
internal sealed record CrashDiagnosticContext(
    string Source,
    bool? IsTerminating = null,
    string? AppVersion = null,
    string? OsVersion = null,
    string? WindowSize = null,
    double? DpiScale = null,
    int? OpenTabCount = null,
    string? ActiveTabSummary = null);

/// <summary>
/// Thread-safe, multi-instance-safe, bounded append-only crash log writer that never throws.
/// Writes exclusive appends to <c>&lt;DataDirectory&gt;/logs/crash.log</c> (respecting Portable mode)
/// with per-PID fallback when another instance holds the file, single-backup rotation, bounded lock
/// acquisition, and fallback to <c>%TEMP%\ChingSerials-crash.log</c>.
/// </summary>
internal static class CrashLogWriter
{
    public const long DefaultMaxFileBytes = 512 * 1024;
    public const long UnobservedTaskMaxFileBytes = 128 * 1024;
    public const int MaxEntryCharacters = 64 * 1024;
    public const int MaxUnobservedTaskEntryCharacters = 8 * 1024;
    public const string PrimaryFileName = "crash.log";
    public const string FallbackFileName = "ChingSerials-crash.log";
    public const string UnobservedTaskFileName = "unobserved-tasks.log";
    public const string UnobservedTaskFallbackFileName = "ChingSerials-unobserved-tasks.log";

    private const string TruncationMarker = "\r\n...[truncated]\r\n";
    private const int WriteRetryAttempts = 3;
    private const int WriteRetryDelayMs = 20;
    private static readonly TimeSpan _lockTimeout = TimeSpan.FromSeconds(2);
    private static readonly UTF8Encoding _utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly Lock _writeLock = new();

    public static string GetPrimaryLogPath(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        return Path.Combine(dataDirectory, "logs", PrimaryFileName);
    }

    public static string GetFallbackLogPath() =>
        Path.Combine(Path.GetTempPath(), FallbackFileName);

    public static string GetUnobservedTaskLogPath(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        return Path.Combine(dataDirectory, "logs", UnobservedTaskFileName);
    }

    public static string GetUnobservedTaskFallbackLogPath() =>
        Path.Combine(Path.GetTempPath(), UnobservedTaskFallbackFileName);

    public static string BuildProcessScopedPath(string path, int? processId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var pid = processId ?? Environment.ProcessId;
        var directory = Path.GetDirectoryName(path);
        var nameWithoutExt = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        var fileName = $"{nameWithoutExt}-{pid.ToString(CultureInfo.InvariantCulture)}{extension}";
        return string.IsNullOrEmpty(directory) ? fileName : Path.Combine(directory, fileName);
    }

    public static string FormatEntry(
        DateTimeOffset timestamp,
        Exception? exception,
        CrashDiagnosticContext context,
        string? rawExceptionText = null,
        int maxEntryCharacters = MaxEntryCharacters)
    {
        ArgumentNullException.ThrowIfNull(context);

        var sb = new StringBuilder(512);
        sb.AppendLine("============================================================");
        sb.Append('[').Append(timestamp.ToString("O", CultureInfo.InvariantCulture)).Append("] ");
        sb.Append(string.IsNullOrWhiteSpace(context.Source) ? "Unknown" : context.Source);
        if (context.IsTerminating is { } terminating)
        {
            sb.Append(" (IsTerminating=").Append(terminating ? "true" : "false").Append(')');
        }

        sb.AppendLine();

        var appVersion = string.IsNullOrWhiteSpace(context.AppVersion) ? "unknown" : context.AppVersion;
        var osVersion = string.IsNullOrWhiteSpace(context.OsVersion)
            ? RuntimeInformation.OSDescription
            : context.OsVersion;
        sb.Append("App: ").Append(appVersion)
          .Append(" | Runtime: ").Append(RuntimeInformation.FrameworkDescription)
          .Append(" | OS: ").AppendLine(osVersion);

        if (!string.IsNullOrWhiteSpace(context.WindowSize) || context.DpiScale is not null)
        {
            sb.Append("Display: Window=")
              .Append(string.IsNullOrWhiteSpace(context.WindowSize) ? "unknown" : context.WindowSize);
            if (context.DpiScale is { } scale && double.IsFinite(scale) && scale > 0)
            {
                sb.Append(" | DPI=").Append(scale.ToString("0.##", CultureInfo.InvariantCulture)).Append('x');
            }

            sb.AppendLine();
        }

        if (context.OpenTabCount is not null || !string.IsNullOrWhiteSpace(context.ActiveTabSummary))
        {
            sb.Append("Workspace: Tabs=")
              .Append(context.OpenTabCount?.ToString(CultureInfo.InvariantCulture) ?? "unknown");
            if (!string.IsNullOrWhiteSpace(context.ActiveTabSummary))
            {
                sb.Append(" | Active=").Append(context.ActiveTabSummary);
            }

            sb.AppendLine();
        }

        if (exception is not null)
        {
            sb.Append("Exception: ").Append(exception.GetType().FullName)
              .Append(" (HResult=0x").Append(exception.HResult.ToString("X8", CultureInfo.InvariantCulture)).AppendLine(")");
            sb.AppendLine(exception.ToString());
        }
        else if (!string.IsNullOrWhiteSpace(rawExceptionText))
        {
            sb.Append("ExceptionObject: ").AppendLine(rawExceptionText);
        }
        else
        {
            sb.AppendLine("Exception: <null>");
        }

        var result = sb.ToString();
        var effectiveMax = Math.Max(256, maxEntryCharacters);
        if (result.Length <= effectiveMax)
        {
            return result;
        }

        var keep = Math.Max(0, effectiveMax - TruncationMarker.Length);
        if (keep > 0 && char.IsHighSurrogate(result[keep - 1]))
        {
            keep--;
        }

        return string.Concat(result.AsSpan(0, keep), TruncationMarker);
    }

    public static string? TryAppend(
        string? primaryLogPath,
        string? fallbackLogPath,
        Exception? exception,
        CrashDiagnosticContext context,
        string? rawExceptionText = null,
        long maxFileBytes = DefaultMaxFileBytes,
        int maxEntryCharacters = MaxEntryCharacters,
        DateTimeOffset? timestamp = null)
    {
        try
        {
            var entry = FormatEntry(
                timestamp ?? DateTimeOffset.Now,
                exception,
                context,
                rawExceptionText,
                maxEntryCharacters);
            var limit = Math.Max(4096, maxFileBytes);

            // Bounded lock acquisition prevents a wedged writer from hanging a terminating crash.
            var lockTaken = _writeLock.TryEnter(_lockTimeout);
            if (!lockTaken)
            {
                var emergencyBase = !string.IsNullOrWhiteSpace(fallbackLogPath)
                    ? fallbackLogPath
                    : primaryLogPath;
                if (!string.IsNullOrWhiteSpace(emergencyBase))
                {
                    var emergencyPath = BuildProcessScopedPath(emergencyBase);
                    if (TryWriteSingleAttempt(emergencyPath, entry, limit))
                    {
                        return emergencyPath;
                    }
                }

                return null;
            }

            try
            {
                if (!string.IsNullOrWhiteSpace(primaryLogPath)
                    && TryWriteWithMultiInstanceFallback(primaryLogPath, entry, limit, out var writtenPrimary))
                {
                    return writtenPrimary;
                }

                if (!string.IsNullOrWhiteSpace(fallbackLogPath)
                    && !string.Equals(fallbackLogPath, primaryLogPath, StringComparison.OrdinalIgnoreCase)
                    && TryWriteWithMultiInstanceFallback(fallbackLogPath, entry, limit, out var writtenFallback))
                {
                    return writtenFallback;
                }
            }
            finally
            {
                _writeLock.Exit();
            }
        }
        catch (Exception)
        {
            // Crash logging must never throw back into an unhandled-exception handler.
        }

        return null;
    }

    private static bool TryWriteWithMultiInstanceFallback(
        string path,
        string entry,
        long maxFileBytes,
        out string writtenPath)
    {
        // Retry briefly on transient sharing violations from another instance before falling back
        // to a per-PID sibling file. Exclusive FileShare.Read prevents Windows FileMode.Append
        // concurrent offset clobbering across processes.
        for (var attempt = 0; attempt < WriteRetryAttempts; attempt++)
        {
            if (TryWriteSingleAttempt(path, entry, maxFileBytes))
            {
                writtenPath = path;
                return true;
            }

            if (attempt + 1 < WriteRetryAttempts)
            {
                Thread.Sleep(WriteRetryDelayMs);
            }
        }

        var processScoped = BuildProcessScopedPath(path);
        if (!string.Equals(processScoped, path, StringComparison.OrdinalIgnoreCase)
            && TryWriteSingleAttempt(processScoped, entry, maxFileBytes))
        {
            writtenPath = processScoped;
            return true;
        }

        writtenPath = string.Empty;
        return false;
    }

    private static bool TryWriteSingleAttempt(string path, string entry, long maxFileBytes)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            TryRotateIfOversized(path, maxFileBytes);

            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream, _utf8NoBom);
            writer.Write(entry);
            writer.Flush();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void TryRotateIfOversized(string path, long maxFileBytes)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < maxFileBytes)
            {
                return;
            }

            var backupPath = path + ".1";
            File.Move(path, backupPath, overwrite: true);
        }
        catch (IOException)
        {
            // Another instance may be reading or rotating; let the append attempt decide.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort rotation; fall through to append.
        }
    }
}
