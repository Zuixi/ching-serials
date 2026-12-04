using System.Diagnostics;
using System.Text;
using Xunit.Sdk;

namespace ChingSerials.IntegrationTests.Cli;

/// <summary>
/// Stages the built <c>cserial.exe</c> and its dependency closure into an isolated temporary
/// directory that carries an empty <c>portable.txt</c> marker (Spec 13 §11.2). The marker makes
/// <c>StoragePaths()</c> resolve <c>&lt;temp&gt;\data</c> for every CLI store path, so the E2E
/// tests can never read, create, or mutate the developer's live
/// <c>%LOCALAPPDATA%\ChingSerials</c> directory.
/// </summary>
public sealed class CliExecutableHarness : IDisposable
{
    private static readonly string[] _entryArtifacts =
    [
        "cserial.exe",
        "cserial.dll",
        "cserial.deps.json",
        "cserial.runtimeconfig.json",
    ];

    private CliExecutableHarness(string rootDirectory, string executablePath)
    {
        RootDirectory = rootDirectory;
        ExecutablePath = executablePath;
    }

    /// <summary>Isolated staging directory containing <c>cserial.exe</c> and <c>portable.txt</c>.</summary>
    public string RootDirectory { get; }

    /// <summary>Full path to the staged <c>cserial.exe</c>.</summary>
    public string ExecutablePath { get; }

    /// <summary>Portable data directory the CLI resolves (<c>&lt;temp&gt;\data</c>).</summary>
    public string DataDirectory => Path.Combine(RootDirectory, "data");

    /// <summary>Stages the built CLI output into a fresh, isolated temporary directory.</summary>
    public static CliExecutableHarness Create()
    {
        var sourceDirectory = LocateCliOutputDirectory();
        var root = Path.Combine(Path.GetTempPath(), "ching-cli-e2e", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            foreach (var file in Directory.EnumerateFiles(sourceDirectory))
            {
                var name = Path.GetFileName(file);
                if (ShouldStage(name))
                {
                    File.Copy(file, Path.Combine(root, name), overwrite: true);
                }
            }

            File.WriteAllBytes(Path.Combine(root, "portable.txt"), []);
            return new CliExecutableHarness(root, Path.Combine(root, "cserial.exe"));
        }
        catch
        {
            TryDeleteDirectory(root);
            throw;
        }
    }

    /// <summary>Starts a staged <c>cserial.exe</c> with redirected stdin/stdout/stderr.</summary>
    public CliProcess Start(params string[] arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var startInfo = new ProcessStartInfo(ExecutablePath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = RootDirectory,
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start the staged cserial.exe.");
        return new CliProcess(process);
    }

    /// <summary>
    /// Runs the staged CLI to completion. The stdin pipe is always closed, which selects Spec 13
    /// §8 stream mode and keeps interactive console handling out of the test host entirely.
    /// </summary>
    public async Task<CliRunResult> RunAsync(
        string[] args,
        byte[]? stdinBytes = null,
        int timeoutMs = 15000,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);

        await using var process = Start(args);
        if (stdinBytes is { Length: > 0 })
        {
            await process.StandardInput.WriteAsync(stdinBytes, cancellationToken).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        process.StandardInput.Close();
        return await process.CompleteAsync(timeoutMs, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => TryDeleteDirectory(RootDirectory);

    private static string LocateCliOutputDirectory()
    {
        var candidates = new List<string>();
        var repositoryRoot = FindRepositoryRoot();
        if (repositoryRoot is not null)
        {
            var binDirectory = Path.Combine(repositoryRoot, "src", "ChingSerials.Cli", "bin");
            foreach (var configuration in new[] { "Release", "Debug" })
            {
                candidates.Add(Path.Combine(binDirectory, configuration, "net11.0-windows10.0.19041.0"));
                candidates.Add(Path.Combine(binDirectory, "x64", configuration, "net11.0-windows10.0.19041.0"));
            }
        }

        // The ProjectReference copies the CLI entry artifacts beside the test assembly.
        candidates.Add(AppContext.BaseDirectory);

        foreach (var candidate in candidates)
        {
            if (_entryArtifacts.All(artifact => File.Exists(Path.Combine(candidate, artifact))))
            {
                return candidate;
            }
        }

        throw new XunitException(
            "cserial.exe was not found. The integration test project references ChingSerials.Cli, " +
            "so the CLI must be built (Release or Debug) before running these tests.");
    }

    private static string? FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ChingSerials.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        return null;
    }

    private static bool ShouldStage(string fileName) =>
        fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort: a lingering handle must never fail a test.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort.
        }
    }
}

/// <summary>Exit code plus captured console streams from a completed <c>cserial.exe</c> run.</summary>
public sealed record CliRunResult(int ExitCode, byte[] StdoutBytes, string StdoutText, string StderrText);

/// <summary>
/// A running staged <c>cserial.exe</c> whose stdout/stderr are drained continuously, so tests can
/// wait for a session notice (for example the post-connect banner) before driving the peer port.
/// </summary>
public sealed class CliProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Task<byte[]> _stdoutTask;
    private readonly Task<string> _stderrTask;
    private readonly StringBuilder _stderrSnapshot = new();
    private readonly Lock _stderrLock = new();

    internal CliProcess(Process process)
    {
        _process = process;
        _stdoutTask = ReadAllBytesAsync(process.StandardOutput.BaseStream);
        _stderrTask = ReadStderrAsync(process.StandardError);
    }

    /// <summary>Redirected stdin pipe. Closing it signals EOF (and selects stream mode).</summary>
    public Stream StandardInput => _process.StandardInput.BaseStream;

    /// <summary>Waits until captured stderr contains <paramref name="expected"/>.</summary>
    public async Task WaitForStderrContentAsync(string expected, int timeoutMs = 15000)
    {
        ArgumentException.ThrowIfNullOrEmpty(expected);

        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            lock (_stderrLock)
            {
                if (_stderrSnapshot.ToString().Contains(expected, StringComparison.Ordinal))
                {
                    return;
                }
            }

            if (_stderrTask.IsCompleted)
            {
                var text = await _stderrTask.ConfigureAwait(false);
                if (text.Contains(expected, StringComparison.Ordinal))
                {
                    return;
                }

                throw new XunitException(
                    $"cserial stderr never contained '{expected}'. Captured stderr: {text}");
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException(
                    $"cserial stderr did not contain '{expected}' within {timeoutMs} ms.");
            }

            await Task.Delay(20).ConfigureAwait(false);
        }
    }

    /// <summary>Waits for process exit and returns its exit code.</summary>
    public async Task<int> WaitForExitAsync(int timeoutMs = 15000, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeoutMs);

        try
        {
            await _process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await KillAsync().ConfigureAwait(false);
            throw new TimeoutException($"cserial did not exit within {timeoutMs} ms.");
        }

        return _process.ExitCode;
    }

    /// <summary>Waits for exit and returns the exit code plus both captured streams.</summary>
    public async Task<CliRunResult> CompleteAsync(
        int timeoutMs = 15000,
        CancellationToken cancellationToken = default)
    {
        var exitCode = await WaitForExitAsync(timeoutMs, cancellationToken).ConfigureAwait(false);
        var stdoutBytes = await _stdoutTask.ConfigureAwait(false);
        var stderrText = await _stderrTask.ConfigureAwait(false);
        return new CliRunResult(exitCode, stdoutBytes, Encoding.UTF8.GetString(stdoutBytes), stderrText);
    }

    public async ValueTask DisposeAsync()
    {
        await KillAsync().ConfigureAwait(false);
        _process.Dispose();
    }

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer).ConfigureAwait(false);
        return buffer.ToArray();
    }

    private async Task<string> ReadStderrAsync(StreamReader reader)
    {
        var buffer = new char[1024];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
        {
            lock (_stderrLock)
            {
                _stderrSnapshot.Append(buffer, 0, read);
            }
        }

        lock (_stderrLock)
        {
            return _stderrSnapshot.ToString();
        }
    }

    private async Task KillAsync()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Access race while tearing down.
        }

        try
        {
            using var timeout = new CancellationTokenSource(5000);
            await _process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Best effort.
        }
    }
}
