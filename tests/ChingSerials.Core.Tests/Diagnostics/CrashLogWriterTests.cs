using ChingSerials.App.Services;
using Xunit;

namespace ChingSerials.Core.Tests.Diagnostics;

public sealed class CrashLogWriterTests : IDisposable
{
    private readonly string _tempDir;

    public CrashLogWriterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ching-serials-crash-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort temp cleanup.
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void GetLogPaths_RejectNullOrWhitespace(string? invalidDirectory)
    {
        Assert.ThrowsAny<ArgumentException>(() => CrashLogWriter.GetPrimaryLogPath(invalidDirectory!));
        Assert.ThrowsAny<ArgumentException>(() => CrashLogWriter.GetUnobservedTaskLogPath(invalidDirectory!));
    }

    [Fact]
    public void GetUnobservedTaskLogPath_IsIsolatedFromPrimaryCrashLog()
    {
        var primary = CrashLogWriter.GetPrimaryLogPath(_tempDir);
        var unobserved = CrashLogWriter.GetUnobservedTaskLogPath(_tempDir);

        Assert.NotEqual(primary, unobserved);
        Assert.Equal(Path.GetDirectoryName(primary), Path.GetDirectoryName(unobserved));
        Assert.EndsWith("unobserved-tasks.log", unobserved, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildProcessScopedPath_AppendsPidBeforeExtension()
    {
        var path = Path.Combine(_tempDir, "logs", "crash.log");

        var scoped = CrashLogWriter.BuildProcessScopedPath(path, processId: 4242);

        Assert.Equal(Path.Combine(_tempDir, "logs", "crash-4242.log"), scoped);
    }

    [Fact]
    public void FormatEntry_IncludesTimestampContextAndExceptionDetails()
    {
        var timestamp = new DateTimeOffset(2026, 12, 3, 16, 32, 42, TimeSpan.FromHours(8));
        var context = new CrashDiagnosticContext(
            Source: "Xaml.UnhandledException",
            IsTerminating: true,
            AppVersion: "2.0.0.0",
            OsVersion: "Microsoft Windows 10.0.22631",
            WindowSize: "1280x720",
            DpiScale: 1.5,
            OpenTabCount: 2,
            ActiveTabSummary: "SerialSession (View=Text, Layout=LogOnly, State=Connected, Frames=42)");
        var exception = new InvalidOperationException("Layout cycle detected.");

        var formatted = CrashLogWriter.FormatEntry(timestamp, exception, context);

        Assert.Contains("[2026-12-03T16:32:42.0000000+08:00] Xaml.UnhandledException (IsTerminating=true)", formatted, StringComparison.Ordinal);
        Assert.Contains("App: 2.0.0.0", formatted, StringComparison.Ordinal);
        Assert.Contains("Display: Window=1280x720 | DPI=1.5x", formatted, StringComparison.Ordinal);
        Assert.Contains("Workspace: Tabs=2 | Active=SerialSession (View=Text, Layout=LogOnly, State=Connected, Frames=42)", formatted, StringComparison.Ordinal);
        Assert.Contains("System.InvalidOperationException", formatted, StringComparison.Ordinal);
        Assert.Contains("Layout cycle detected.", formatted, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatEntry_HandlesNonExceptionObjectCleanly()
    {
        var context = new CrashDiagnosticContext(Source: "AppDomain.UnhandledException", IsTerminating: true);

        var formatted = CrashLogWriter.FormatEntry(
            DateTimeOffset.UnixEpoch,
            exception: null,
            context,
            rawExceptionText: "native-error-payload");

        Assert.Contains("ExceptionObject: native-error-payload", formatted, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatEntry_TruncatesOversizedEntriesWithoutSplittingSurrogatePairs()
    {
        var context = new CrashDiagnosticContext(Source: "Xaml.UnhandledException", AppVersion: "2.0.0.0", OsVersion: "Win");
        // Repeat a 2-char UTF-16 surrogate pair so truncation across any boundary tests surrogate safety.
        var emojiPayload = string.Concat(Enumerable.Repeat("\U0001F680", 400));

        for (var limit = 256; limit <= 270; limit++)
        {
            var formatted = CrashLogWriter.FormatEntry(
                DateTimeOffset.UnixEpoch,
                new InvalidOperationException(emojiPayload),
                context,
                maxEntryCharacters: limit);

            Assert.True(formatted.Length <= limit);
            Assert.Contains("...[truncated]", formatted, StringComparison.Ordinal);
            var markerIndex = formatted.IndexOf("\r\n...[truncated]", StringComparison.Ordinal);
            Assert.True(markerIndex > 0);
            Assert.False(char.IsHighSurrogate(formatted[markerIndex - 1]));
        }
    }

    [Fact]
    public void FormatEntry_ClampsTinyMaxEntryCharactersToSafeMinimum()
    {
        var context = new CrashDiagnosticContext(Source: "Xaml.UnhandledException");
        var hugeMessage = new string('B', 1000);

        var formatted = CrashLogWriter.FormatEntry(
            DateTimeOffset.UnixEpoch,
            new InvalidOperationException(hugeMessage),
            context,
            maxEntryCharacters: 10);

        Assert.True(formatted.Length <= 256);
        Assert.Contains("...[truncated]", formatted, StringComparison.Ordinal);
    }

    [Fact]
    public void TryAppend_AppendsMultipleEntriesWithoutOverwriting()
    {
        var primary = CrashLogWriter.GetPrimaryLogPath(_tempDir);
        var context = new CrashDiagnosticContext(Source: "Xaml.UnhandledException");

        var firstWritten = CrashLogWriter.TryAppend(
            primary,
            fallbackLogPath: null,
            new InvalidOperationException("first-crash"),
            context);
        var secondWritten = CrashLogWriter.TryAppend(
            primary,
            fallbackLogPath: null,
            new InvalidOperationException("second-crash"),
            context);

        Assert.Equal(primary, firstWritten);
        Assert.Equal(primary, secondWritten);

        var content = File.ReadAllText(primary);
        Assert.Contains("first-crash", content, StringComparison.Ordinal);
        Assert.Contains("second-crash", content, StringComparison.Ordinal);
    }

    [Fact]
    public void TryAppend_RotatesAndOverwritesBackupAcrossRepeatedRotations()
    {
        var primary = CrashLogWriter.GetPrimaryLogPath(_tempDir);
        var context = new CrashDiagnosticContext(Source: "Xaml.UnhandledException");
        var firstPayload = "GEN1-" + new string('x', 5000);
        var secondPayload = "GEN2-" + new string('y', 5000);

        CrashLogWriter.TryAppend(primary, null, new InvalidOperationException(firstPayload), context, maxFileBytes: 4096);
        CrashLogWriter.TryAppend(primary, null, new InvalidOperationException(secondPayload), context, maxFileBytes: 4096);
        CrashLogWriter.TryAppend(primary, null, new InvalidOperationException("GEN3-latest"), context, maxFileBytes: 4096);

        var backup = primary + ".1";
        Assert.True(File.Exists(backup));
        var backupContent = File.ReadAllText(backup);
        Assert.Contains("GEN2-", backupContent, StringComparison.Ordinal);
        Assert.DoesNotContain("GEN1-", backupContent, StringComparison.Ordinal);

        var current = File.ReadAllText(primary);
        Assert.Contains("GEN3-latest", current, StringComparison.Ordinal);
        Assert.DoesNotContain("GEN2-", current, StringComparison.Ordinal);
    }

    [Fact]
    public void TryAppend_WritesFallbackWhenPrimaryIsNull()
    {
        var fallback = Path.Combine(_tempDir, "null-primary-fallback.log");

        var writtenPath = CrashLogWriter.TryAppend(
            primaryLogPath: null,
            fallbackLogPath: fallback,
            new InvalidOperationException("startup-crash"),
            new CrashDiagnosticContext(Source: "AppDomain.UnhandledException"));

        Assert.Equal(fallback, writtenPath);
        Assert.Contains("startup-crash", File.ReadAllText(fallback), StringComparison.Ordinal);
    }

    [Fact]
    public void TryAppend_FallsBackWhenPrimaryPathIsNotWritable()
    {
        // Occupy the parent path as a regular file so Directory.CreateDirectory fails for primary.
        var blockedParent = Path.Combine(_tempDir, "blocked-file");
        File.WriteAllText(blockedParent, "occupied");
        var unreachablePrimary = Path.Combine(blockedParent, "logs", "crash.log");
        var fallback = Path.Combine(_tempDir, "fallback-crash.log");

        var writtenPath = CrashLogWriter.TryAppend(
            unreachablePrimary,
            fallback,
            new InvalidOperationException("fallback-entry"),
            new CrashDiagnosticContext(Source: "AppDomain.UnhandledException"));

        Assert.Equal(fallback, writtenPath);
        Assert.Contains("fallback-entry", File.ReadAllText(fallback), StringComparison.Ordinal);
    }

    [Fact]
    public void TryAppend_FallsBackToProcessScopedSiblingWhenPrimaryIsLockedByAnotherInstance()
    {
        var primary = CrashLogWriter.GetPrimaryLogPath(_tempDir);
        Directory.CreateDirectory(Path.GetDirectoryName(primary)!);

        // Hold an exclusive writer handle on primary to simulate another ChingSerials instance writing.
        using var otherInstanceLock = new FileStream(primary, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);

        var writtenPath = CrashLogWriter.TryAppend(
            primary,
            fallbackLogPath: Path.Combine(_tempDir, "unused-fallback.log"),
            new InvalidOperationException("multi-instance-entry"),
            new CrashDiagnosticContext(Source: "Xaml.UnhandledException"));

        var expectedScoped = CrashLogWriter.BuildProcessScopedPath(primary);
        Assert.Equal(expectedScoped, writtenPath);
        Assert.Contains("multi-instance-entry", File.ReadAllText(expectedScoped), StringComparison.Ordinal);
    }

    [Fact]
    public void TryAppend_ReturnsNullWhenBothPathsAreUnwritableOrIdenticalAndBlocked()
    {
        var blockedParent = Path.Combine(_tempDir, "blocked-both");
        File.WriteAllText(blockedParent, "occupied");
        var unreachablePrimary = Path.Combine(blockedParent, "primary", "crash.log");
        var unreachableFallback = Path.Combine(blockedParent, "fallback", "crash.log");

        var writtenDifferent = CrashLogWriter.TryAppend(
            unreachablePrimary,
            unreachableFallback,
            new InvalidOperationException("unwritable"),
            new CrashDiagnosticContext(Source: "Xaml.UnhandledException"));
        var writtenSame = CrashLogWriter.TryAppend(
            unreachablePrimary,
            unreachablePrimary,
            new InvalidOperationException("unwritable-same"),
            new CrashDiagnosticContext(Source: "Xaml.UnhandledException"));

        Assert.Null(writtenDifferent);
        Assert.Null(writtenSame);
    }

    [Fact]
    public async Task TryAppend_HandlesConcurrentWritesSafely()
    {
        var primary = CrashLogWriter.GetPrimaryLogPath(_tempDir);
        const int workerCount = 12;

        var tasks = Enumerable.Range(0, workerCount)
            .Select(i => Task.Run(() => CrashLogWriter.TryAppend(
                primary,
                fallbackLogPath: null,
                new InvalidOperationException($"concurrent-entry-{i}"),
                new CrashDiagnosticContext(Source: "ConcurrentTest"))))
            .ToArray();

        var results = await Task.WhenAll(tasks);

        Assert.All(results, path => Assert.Equal(primary, path));
        var content = File.ReadAllText(primary);
        for (var i = 0; i < workerCount; i++)
        {
            Assert.Contains($"concurrent-entry-{i}", content, StringComparison.Ordinal);
        }
    }
}
