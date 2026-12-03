namespace ChingSerials.Mcp;

/// <summary>Parsed command line for the companion executable (Spec 12 §7.3/§7.5).</summary>
internal sealed record McpCliOptions
{
    public const int DefaultBaudRate = 115_200;

    public bool Headless { get; init; }

    /// <summary>Pinned port name or device fingerprint; only valid with <see cref="Headless"/>.</summary>
    public string? Port { get; init; }

    public int BaudRate { get; init; } = DefaultBaudRate;

    public bool AllowWrite { get; init; }

    public bool AllowHardwareControl { get; init; }

    public bool AllowCapture { get; init; }

    public bool AllPorts { get; init; }
}

internal sealed record McpCliParseResult(McpCliOptions? Options, string? Error)
{
    public static McpCliParseResult Success(McpCliOptions options) => new(options, null);

    public static McpCliParseResult Failure(string error) => new(null, error);
}

/// <summary>
/// Strict argument parser. Headless-only switches without <c>--headless</c>, and capability
/// switches without the <c>--port</c>/<c>--all-ports</c> they depend on, are rejected so a
/// misconfigured agent never silently widens its authorization scope (ADR-0011 §2.2).
/// </summary>
internal static class McpCliParser
{
    public const string Usage =
        """
        Ching Serials MCP companion.

        Usage:
          ChingSerials.Mcp.exe                      Run as a persistent lazy stdio relay (stdin must be redirected).
          ChingSerials.Mcp.exe --headless [options]  Run a self-contained stdio server without the GUI.

        Headless options:
          --port <portNameOrFingerprint>  Pin the server to one serial port or device fingerprint.
          --baud <int>                    Baud rate for the pinned port (default 115200).
          --allow-write                   Allow serial_send / serial_run_sequence / serial_log(note).
          --allow-hw-control              Allow connection, pin and break operations.
          --allow-capture                 Allow sandboxed capture recording.
          --all-ports                     Allow opening ports outside a pinned port (enables create_tab).

        --allow-write and --allow-hw-control require --port; --all-ports is required for create_tab.
        """;

    public static McpCliParseResult Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        var headless = false;
        string? port = null;
        var baud = McpCliOptions.DefaultBaudRate;
        var allowWrite = false;
        var allowHardwareControl = false;
        var allowCapture = false;
        var allPorts = false;
        var portSpecified = false;
        var baudSpecified = false;

        for (var index = 0; index < args.Count; index++)
        {
            var arg = args[index];
            switch (arg)
            {
                case "--headless":
                    headless = true;
                    break;

                case "--allow-write":
                    allowWrite = true;
                    break;

                case "--allow-hw-control":
                    allowHardwareControl = true;
                    break;

                case "--allow-capture":
                    allowCapture = true;
                    break;

                case "--all-ports":
                    allPorts = true;
                    break;

                case "--port":
                    if (!TryReadValue(args, ref index, "--port", out var portValue, out var portError))
                    {
                        return McpCliParseResult.Failure(portError);
                    }

                    port = portValue;
                    portSpecified = true;
                    break;

                case "--baud":
                    if (!TryReadValue(args, ref index, "--baud", out var baudValue, out var baudError))
                    {
                        return McpCliParseResult.Failure(baudError);
                    }

                    if (!int.TryParse(baudValue, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out baud)
                        || baud <= 0)
                    {
                        return McpCliParseResult.Failure($"--baud requires a positive integer, got '{baudValue}'.");
                    }

                    baudSpecified = true;
                    break;

                default:
                    return McpCliParseResult.Failure($"Unknown argument '{arg}'.");
            }
        }

        var headlessSwitchUsed = portSpecified || baudSpecified || allowWrite || allowHardwareControl || allowCapture || allPorts;
        if (!headless && headlessSwitchUsed)
        {
            return McpCliParseResult.Failure(
                "The --port, --baud, --allow-write, --allow-hw-control, --allow-capture and --all-ports options require --headless.");
        }

        if (headless && allowWrite && string.IsNullOrWhiteSpace(port))
        {
            return McpCliParseResult.Failure("--allow-write requires --port.");
        }

        if (headless && allowHardwareControl && string.IsNullOrWhiteSpace(port) && !allPorts)
        {
            return McpCliParseResult.Failure("--allow-hw-control requires --port or --all-ports.");
        }

        return McpCliParseResult.Success(
            new McpCliOptions
            {
                Headless = headless,
                Port = string.IsNullOrWhiteSpace(port) ? null : port.Trim(),
                BaudRate = baud,
                AllowWrite = allowWrite,
                AllowHardwareControl = allowHardwareControl,
                AllowCapture = allowCapture,
                AllPorts = allPorts,
            });
    }

    private static bool TryReadValue(
        IReadOnlyList<string> args,
        ref int index,
        string option,
        out string value,
        out string error)
    {
        if (index + 1 >= args.Count || args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            value = string.Empty;
            error = $"{option} requires a value.";
            return false;
        }

        value = args[++index];
        error = string.Empty;
        return true;
    }
}
