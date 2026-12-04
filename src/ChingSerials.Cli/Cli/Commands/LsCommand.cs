using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChingSerials.Cli.Cli.Args;
using ChingSerials.Cli.Cli.Host;
using ChingSerials.Cli.Cli.Terminal;
using ChingSerials.Core.Discovery;

namespace ChingSerials.Cli.Cli.Commands;

/// <summary>
/// <c>cserial ls</c> (Spec 13 §2): lists ports without touching any store and without ever opening
/// a port. <c>--watch</c> emits a line per hot-plug event and flushes stdout after every line.
/// </summary>
internal static class LsCommand
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static async Task<ExitCode> RunAsync(LsOptions options, CliDependencies deps, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(deps);

        var gate = new ConsoleWriteGate(deps.Console);
        try
        {
            return options.Watch
                ? await WatchAsync(deps, gate, ct).ConfigureAwait(false)
                : ListOnce(deps, gate, options);
        }
        finally
        {
            if (!options.Watch)
            {
                TryDispose(deps.Discovery);
            }
        }
    }

    private static ExitCode ListOnce(CliDependencies deps, ConsoleWriteGate gate, LsOptions options)
    {
        var ports = deps.Discovery.GetPorts();
        var text = options.Json ? SerializeJson(ports) : FormatTable(ports);
        WriteLine(deps.Console, gate, text);
        return ExitCode.Success;
    }

    private static async Task<ExitCode> WatchAsync(
        CliDependencies deps,
        ConsoleWriteGate gate,
        CancellationToken ct)
    {
        var exit = new TaskCompletionSource<ExitCode>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = deps.Console.RegisterCtrlHandler(signal =>
        {
            switch (signal)
            {
                case ConsoleCtrlSignal.CtrlC:
                    exit.TrySetResult(ExitCode.Success);
                    return true;

                case ConsoleCtrlSignal.CtrlBreak:
                    exit.TrySetResult(ExitCode.Interrupted);
                    return true;

                default:
                    return false;
            }
        });

        var initialTablePrinted = false;
        var watchLock = new Lock();

        void OnPortsChanged(object? sender, PortsChangedEventArgs e)
        {
            lock (watchLock)
            {
                if (!initialTablePrinted)
                {
                    return;
                }

                foreach (var removed in e.Removed)
                {
                    WriteLine(deps.Console, gate, $"-{removed.PortName}");
                }

                foreach (var added in e.Added)
                {
                    WriteLine(deps.Console, gate, $"+{added.PortName} {added.FriendlyName}");
                }
            }
        }

        deps.Discovery.PortsChanged += OnPortsChanged;
        try
        {
            deps.Discovery.StartWatching();
            lock (watchLock)
            {
                WriteLine(deps.Console, gate, FormatTable(deps.Discovery.GetPorts()));
                initialTablePrinted = true;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var cancellation = linked.Token.Register(static state =>
                ((TaskCompletionSource<ExitCode>)state!).TrySetResult(ExitCode.Interrupted), exit);

            return await exit.Task.ConfigureAwait(false);
        }
        finally
        {
            deps.Discovery.PortsChanged -= OnPortsChanged;
            deps.Discovery.StopWatching();
            TryDispose(deps.Discovery);
        }
    }

    private static string SerializeJson(IReadOnlyList<PortDescriptor> ports)
    {
        var projection = ports.Select(static port => new LsPortDto
        {
            PortName = port.PortName,
            FriendlyName = port.FriendlyName,
            Description = port.Description,
            IsUsb = port.IsUsb,
            VendorId = port.Identity.VendorId,
            ProductId = port.Identity.ProductId,
            SerialNumber = port.Identity.SerialNumber,
            Fingerprint = port.Identity.Fingerprint,
        }).ToArray();

        return JsonSerializer.Serialize(projection, _jsonOptions);
    }

    private static string FormatTable(IReadOnlyList<PortDescriptor> ports)
    {
        const string headerPort = "PORT";
        const string headerVidPid = "VID:PID";
        const string headerSerial = "SERIAL";
        const string headerName = "FRIENDLY NAME";

        var rows = ports.Select(static port => new[]
        {
            port.PortName,
            FormatVidPid(port.Identity.VendorId, port.Identity.ProductId),
            port.Identity.SerialNumber ?? "-",
            port.FriendlyName,
        }).ToArray();

        var portWidth = Math.Max(headerPort.Length, rows.Select(static row => row[0].Length).DefaultIfEmpty(0).Max());
        var vidPidWidth = Math.Max(headerVidPid.Length, rows.Select(static row => row[1].Length).DefaultIfEmpty(0).Max());
        var serialWidth = Math.Max(headerSerial.Length, rows.Select(static row => row[2].Length).DefaultIfEmpty(0).Max());

        var builder = new StringBuilder();
        AppendRow(builder, [headerPort, headerVidPid, headerSerial, headerName], portWidth, vidPidWidth, serialWidth);
        foreach (var row in rows)
        {
            AppendRow(builder, row, portWidth, vidPidWidth, serialWidth);
        }

        return builder.ToString().TrimEnd('\n');
    }

    private static void AppendRow(
        StringBuilder builder,
        string[] cells,
        int portWidth,
        int vidPidWidth,
        int serialWidth)
    {
        builder.Append(cells[0].PadRight(portWidth)).Append("  ")
            .Append(cells[1].PadRight(vidPidWidth)).Append("  ")
            .Append(cells[2].PadRight(serialWidth)).Append("  ")
            .Append(cells[3]).Append('\n');
    }

    private static string FormatVidPid(string? vendorId, string? productId) =>
        string.IsNullOrEmpty(vendorId) || string.IsNullOrEmpty(productId)
            ? "-"
            : $"{vendorId}:{productId}";

    private static void WriteLine(IConsoleDriver console, ConsoleWriteGate gate, string text)
    {
        if (console.StdoutKind == ConsoleHandleKind.Console)
        {
            gate.WriteStdout(text + "\r\n");
            return;
        }

        gate.WriteBytes(Encoding.UTF8.GetBytes(text + "\n"));
        gate.FlushStdout();
    }

    private static void TryDispose(IPortDiscoveryService discovery)
    {
        try
        {
            discovery.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }
    }

    private sealed record LsPortDto
    {
        public string PortName { get; init; } = string.Empty;

        public string FriendlyName { get; init; } = string.Empty;

        public string? Description { get; init; }

        public bool IsUsb { get; init; }

        public string? VendorId { get; init; }

        public string? ProductId { get; init; }

        public string? SerialNumber { get; init; }

        public string Fingerprint { get; init; } = string.Empty;
    }
}
