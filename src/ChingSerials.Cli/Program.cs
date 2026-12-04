using System.Reflection;
using System.Text;
using ChingSerials.Cli.Cli.Args;
using ChingSerials.Cli.Cli.Commands;
using ChingSerials.Cli.Cli.Terminal;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;

namespace ChingSerials.Cli;

/// <summary>
/// Injectable composition root for <see cref="CliApp"/>. Production supplies the Win32 console
/// driver, discovery, and transport factory; tests supply fakes and a fake time provider.
/// </summary>
internal sealed record CliDependencies
{
    public required IConsoleDriver Console { get; init; }

    public required IStoragePaths StoragePaths { get; init; }

    public required IPortDiscoveryService Discovery { get; init; }

    public required ISerialTransportFactory TransportFactory { get; init; }

    public Func<IFileRecorder> RecorderFactory { get; init; } = static () => new FileRecorderTap();

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    public Stream? StdinStream { get; init; }
}

internal sealed class Program
{
    public static int Main(string[] args)
    {
        IConsoleDriver? console = null;
        CliDependencies? dependencies = null;
        try
        {
            console = CreateDefaultConsoleDriver();
            dependencies = CreateDefaultDependencies(console);
            return (int)CliApp.RunAsync(args, dependencies).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            TryRestore(console);
            WriteCrashMessage(console, ex);
            return (int)ExitCode.Error;
        }
    }

    /// <summary>
    /// The sibling M13.2 terminal-driver slice supplies <c>Win32ConsoleDriver</c>; the coordinator
    /// points this factory at it after merging. Unit tests never call it (they pass fakes).
    /// </summary>
    private static IConsoleDriver CreateDefaultConsoleDriver() =>
        throw new NotImplementedException(
            "Win32ConsoleDriver is supplied by the M13.2 terminal-driver slice.");

    private static CliDependencies CreateDefaultDependencies(IConsoleDriver console) => new()
    {
        Console = console,
        StoragePaths = new StoragePaths(),
        Discovery = new Win32PortDiscoveryService(),
        TransportFactory = new SerialPortStreamTransportFactory(),
        RecorderFactory = static () => new FileRecorderTap(),
        TimeProvider = TimeProvider.System,
        StdinStream = null,
    };

    private static void TryRestore(IConsoleDriver? console)
    {
        try
        {
            console?.Restore();
        }
        catch (Exception)
        {
            // Never mask the original failure.
        }
    }

    private static void WriteCrashMessage(IConsoleDriver? console, Exception ex)
    {
        var message = CliMessages.Error(ex.Message) + "\r\n";
        try
        {
            if (console is not null)
            {
                console.WriteStderrText(message);
                console.FlushStderr();
            }
            else
            {
                Console.Error.Write(message);
            }
        }
        catch (Exception)
        {
            // Nothing else can be reported.
        }
    }
}

/// <summary>Verb dispatch and exit-code mapping (Spec 13 §2/§10).</summary>
internal static class CliApp
{
    public static async Task<ExitCode> RunAsync(string[] args, CliDependencies dependencies)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(dependencies);

        var parsed = ArgParser.Parse(args);
        switch (parsed.Kind)
        {
            case ArgParseKind.Help:
                WriteStdout(dependencies.Console, EnsureTrailingNewline(parsed.HelpText ?? CliMessages.GeneralHelp));
                return ExitCode.Success;

            case ArgParseKind.Version:
                WriteStdout(dependencies.Console, $"{CliMessages.ProgramName} {VersionText()}\n");
                return ExitCode.Success;

            case ArgParseKind.Error:
                WriteStderr(dependencies.Console, (parsed.ErrorMessage ?? CliMessages.Generic("invalid arguments")) + "\r\n");
                return parsed.ExitCode;

            case ArgParseKind.List:
                return await LsCommand.RunAsync(parsed.LsOptions!, dependencies).ConfigureAwait(false);

            case ArgParseKind.Connect:
                return await ConnectCommand.RunAsync(parsed.ConnectOptions!, dependencies).ConfigureAwait(false);

            default:
                WriteStderr(dependencies.Console, CliMessages.MissingCommand() + "\r\n");
                return ExitCode.Usage;
        }
    }

    private static string VersionText()
    {
        var informational = typeof(Program).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            return informational;
        }

        return typeof(Program).Assembly.GetName().Version?.ToString() ?? "0.0.0";
    }

    private static string EnsureTrailingNewline(string text) =>
        text.EndsWith('\n') ? text : text + "\n";

    private static void WriteStdout(IConsoleDriver console, string text)
    {
        if (console.StdoutKind == ConsoleHandleKind.Console)
        {
            console.WriteText(text.Replace("\n", "\r\n", StringComparison.Ordinal));
        }
        else
        {
            console.WriteBytes(Encoding.UTF8.GetBytes(text));
        }

        console.FlushStdout();
    }

    private static void WriteStderr(IConsoleDriver console, string text)
    {
        console.WriteStderrText(text);
        console.FlushStderr();
    }
}
