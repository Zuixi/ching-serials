using ChingSerials.Cli.Cli.Args;
using ChingSerials.Cli.Cli.Host;

namespace ChingSerials.Cli.Cli.Commands;

/// <summary>
/// Thin adapter from the parsed <c>connect</c> verb to <see cref="CliSessionHost"/>. All startup,
/// session, reconnect, and teardown logic lives in the host so it stays unit-testable through fakes.
/// </summary>
internal static class ConnectCommand
{
    public static async Task<ExitCode> RunAsync(
        ConnectOptions options,
        CliDependencies deps,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(deps);

        using var host = new CliSessionHost(
            options,
            deps.StoragePaths,
            deps.Console,
            deps.Discovery,
            deps.TransportFactory,
            deps.RecorderFactory,
            deps.TimeProvider,
            deps.StdinStream);

        try
        {
            return await host.RunAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                deps.Discovery.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }
        }
    }
}
