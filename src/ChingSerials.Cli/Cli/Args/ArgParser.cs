using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using ChingSerials.Core;

namespace ChingSerials.Cli.Cli.Args;

internal enum ArgParseKind : byte
{
    Error = 0,
    Help,
    Version,
    List,
    Connect,
}

/// <summary>
/// Outcome of <see cref="ArgParser.Parse"/>: either a runnable verb with its options, a help/version
/// request, or a usage/configuration error carrying its exit code and user-facing message.
/// </summary>
internal sealed class ArgParseResult
{
    private ArgParseResult(ArgParseKind kind, ExitCode exitCode)
    {
        Kind = kind;
        ExitCode = exitCode;
    }

    public ArgParseKind Kind { get; }

    public ExitCode ExitCode { get; }

    public string? ErrorMessage { get; private init; }

    public string? HelpText { get; private init; }

    public string? HelpTopic { get; private init; }

    public LsOptions? LsOptions { get; private init; }

    public ConnectOptions? ConnectOptions { get; private init; }

    public bool IsError => Kind == ArgParseKind.Error;

    public bool IsSuccess => Kind != ArgParseKind.Error;

    public static ArgParseResult Help(string? topic) => new(ArgParseKind.Help, ExitCode.Success)
    {
        HelpTopic = topic,
        HelpText = CliMessages.ForTopic(topic),
    };

    public static ArgParseResult Version() => new(ArgParseKind.Version, ExitCode.Success);

    public static ArgParseResult List(LsOptions options) => new(ArgParseKind.List, ExitCode.Success)
    {
        LsOptions = options,
    };

    public static ArgParseResult Connect(ConnectOptions options) => new(ArgParseKind.Connect, ExitCode.Success)
    {
        ConnectOptions = options,
    };

    public static ArgParseResult UsageError(string message) => new(ArgParseKind.Error, ExitCode.Usage)
    {
        ErrorMessage = message,
        HelpText = CliMessages.GeneralHelp,
        HelpTopic = CliMessages.GeneralTopic,
    };

    public static ArgParseResult ConfigError(string message) => new(ArgParseKind.Error, ExitCode.InvalidConfig)
    {
        ErrorMessage = message,
        HelpText = CliMessages.GeneralHelp,
        HelpTopic = CliMessages.GeneralTopic,
    };
}

/// <summary>
/// Hand-written (BCL-only) parser for the <c>cserial</c> grammar. It is pure: it never touches the
/// file system, the console, or the serial ports, which keeps the strict exit-2 (usage) versus exit-6
/// (serial configuration) contract testable and guarantees flag validation precedes target resolution.
/// </summary>
internal static class ArgParser
{
    public static ArgParseResult Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (args.Length == 0)
        {
            return ArgParseResult.UsageError(CliMessages.MissingCommand());
        }

        var first = args[0];
        if (IsHelpToken(first))
        {
            return ArgParseResult.Help(null);
        }

        if (IsVersionToken(first))
        {
            return ArgParseResult.Version();
        }

        if (string.Equals(first, "ls", StringComparison.Ordinal))
        {
            return LsOptions.Parse(args, startIndex: 1);
        }

        if (string.Equals(first, "connect", StringComparison.Ordinal))
        {
            return ParseConnect(args, startIndex: 1);
        }

        return first.Length > 0 && first[0] == '-'
            ? ArgParseResult.UsageError(CliMessages.UnknownOption(first))
            : ArgParseResult.UsageError(CliMessages.UnknownCommand(first));
    }

    private static ArgParseResult ParseConnect(string[] args, int startIndex)
    {
        var options = new ConnectOptions();
        string? target = null;

        for (var index = startIndex; index < args.Length; index++)
        {
            var token = args[index];
            if (IsHelpToken(token))
            {
                return ArgParseResult.Help(CliMessages.ConnectTopic);
            }

            if (token.Length == 0 || token[0] != '-')
            {
                if (target is not null)
                {
                    return ArgParseResult.UsageError(CliMessages.UnexpectedArgument(token));
                }

                target = token;
                continue;
            }

            var (name, inlineValue, hasInlineValue) = SplitOption(token);

            switch (name)
            {
                case "-b":
                case "--baud":
                    {
                        if (!TryTakeValue(name, inlineValue, hasInlineValue, args, ref index, out var raw, out var failure))
                        {
                            return failure;
                        }

                        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var baud))
                        {
                            return ArgParseResult.UsageError(CliMessages.InvalidOptionValue(name, raw));
                        }

                        options = options with { Baud = baud };
                        break;
                    }

                case "--data":
                    {
                        if (!TryTakeValue(name, inlineValue, hasInlineValue, args, ref index, out var raw, out var failure))
                        {
                            return failure;
                        }

                        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dataBits))
                        {
                            return ArgParseResult.UsageError(CliMessages.InvalidOptionValue(name, raw));
                        }

                        options = options with { DataBits = dataBits };
                        break;
                    }

                case "--parity":
                    {
                        if (!TryTakeValue(name, inlineValue, hasInlineValue, args, ref index, out var raw, out var failure))
                        {
                            return failure;
                        }

                        if (!ConnectOptionValues.TryParseParity(raw, out var parity))
                        {
                            return ArgParseResult.UsageError(CliMessages.InvalidOptionValue(name, raw));
                        }

                        options = options with { Parity = parity };
                        break;
                    }

                case "--stop":
                    {
                        if (!TryTakeValue(name, inlineValue, hasInlineValue, args, ref index, out var raw, out var failure))
                        {
                            return failure;
                        }

                        if (!ConnectOptionValues.TryParseStopBits(raw, out var stopBits))
                        {
                            return ArgParseResult.UsageError(CliMessages.InvalidOptionValue(name, raw));
                        }

                        options = options with { StopBits = stopBits };
                        break;
                    }

                case "--flow":
                    {
                        if (!TryTakeValue(name, inlineValue, hasInlineValue, args, ref index, out var raw, out var failure))
                        {
                            return failure;
                        }

                        if (!ConnectOptionValues.TryParseFlowControl(raw, out var flowControl))
                        {
                            return ArgParseResult.UsageError(CliMessages.InvalidOptionValue(name, raw));
                        }

                        options = options with { FlowControl = flowControl };
                        break;
                    }

                case "--dtr":
                    if (hasInlineValue)
                    {
                        return ArgParseResult.UsageError(CliMessages.OptionDoesNotTakeValue(name));
                    }

                    options = options with { Dtr = true };
                    break;

                case "--rts":
                    if (hasInlineValue)
                    {
                        return ArgParseResult.UsageError(CliMessages.OptionDoesNotTakeValue(name));
                    }

                    options = options with { Rts = true };
                    break;

                case "--encoding":
                    {
                        if (!TryTakeValue(name, inlineValue, hasInlineValue, args, ref index, out var raw, out var failure))
                        {
                            return failure;
                        }

                        if (!ConnectOptionValues.TryParseEncoding(raw, out var encoding))
                        {
                            return ArgParseResult.UsageError(CliMessages.InvalidOptionValue(name, raw));
                        }

                        options = options with { Encoding = encoding };
                        break;
                    }

                case "--hex":
                    if (hasInlineValue)
                    {
                        return ArgParseResult.UsageError(CliMessages.OptionDoesNotTakeValue(name));
                    }

                    options = options with { Hex = true };
                    break;

                case "--vt":
                    {
                        if (!TryTakeValue(name, inlineValue, hasInlineValue, args, ref index, out var raw, out var failure))
                        {
                            return failure;
                        }

                        if (!ConnectOptionValues.TryParseVtPolicy(raw, out var vtPolicy))
                        {
                            return ArgParseResult.UsageError(CliMessages.InvalidOptionValue(name, raw));
                        }

                        options = options with { Vt = vtPolicy };
                        break;
                    }

                case "--echo":
                    if (hasInlineValue)
                    {
                        return ArgParseResult.UsageError(CliMessages.OptionDoesNotTakeValue(name));
                    }

                    options = options with { Echo = true };
                    break;

                case "--backspace":
                    {
                        if (!TryTakeValue(name, inlineValue, hasInlineValue, args, ref index, out var raw, out var failure))
                        {
                            return failure;
                        }

                        if (!ConnectOptionValues.TryParseBackspace(raw, out var backspace))
                        {
                            return ArgParseResult.UsageError(CliMessages.InvalidOptionValue(name, raw));
                        }

                        options = options with { Backspace = backspace };
                        break;
                    }

                case "--enter":
                    {
                        if (!TryTakeValue(name, inlineValue, hasInlineValue, args, ref index, out var raw, out var failure))
                        {
                            return failure;
                        }

                        if (!ConnectOptionValues.TryParseEnterKey(raw, out var enter))
                        {
                            return ArgParseResult.UsageError(CliMessages.InvalidOptionValue(name, raw));
                        }

                        options = options with { Enter = enter };
                        break;
                    }

                case "--escape":
                    {
                        if (!TryTakeValue(name, inlineValue, hasInlineValue, args, ref index, out var raw, out var failure))
                        {
                            return failure;
                        }

                        if (!KeySpec.TryParse(raw, out var escape))
                        {
                            return ArgParseResult.UsageError(CliMessages.InvalidKeySpec(name, raw));
                        }

                        if (escape.IsForbidden)
                        {
                            return ArgParseResult.UsageError(CliMessages.ForbiddenKey(name, raw));
                        }

                        options = options with { Escape = escape, EscapeExplicit = true };
                        break;
                    }

                case "--command-key":
                    {
                        if (!TryTakeValue(name, inlineValue, hasInlineValue, args, ref index, out var raw, out var failure))
                        {
                            return failure;
                        }

                        if (string.Equals(raw, "none", StringComparison.OrdinalIgnoreCase))
                        {
                            options = options with { CommandKey = null, CommandKeyExplicit = true };
                            break;
                        }

                        if (!KeySpec.TryParse(raw, out var commandKey))
                        {
                            return ArgParseResult.UsageError(CliMessages.InvalidKeySpec(name, raw));
                        }

                        if (commandKey.IsForbidden)
                        {
                            return ArgParseResult.UsageError(CliMessages.ForbiddenKey(name, raw));
                        }

                        options = options with { CommandKey = commandKey, CommandKeyExplicit = true };
                        break;
                    }

                case "--reconnect":
                    if (hasInlineValue)
                    {
                        return ArgParseResult.UsageError(CliMessages.OptionDoesNotTakeValue(name));
                    }

                    options = options with { ReconnectExplicit = true };
                    break;

                case "--no-reconnect":
                    if (hasInlineValue)
                    {
                        return ArgParseResult.UsageError(CliMessages.OptionDoesNotTakeValue(name));
                    }

                    options = options with { NoReconnect = true };
                    break;

                case "--reconnect-timeout":
                    {
                        if (!TryTakeValue(name, inlineValue, hasInlineValue, args, ref index, out var raw, out var failure))
                        {
                            return failure;
                        }

                        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var timeout))
                        {
                            return ArgParseResult.UsageError(CliMessages.InvalidOptionValue(name, raw));
                        }

                        if (timeout < 0)
                        {
                            return ArgParseResult.UsageError(CliMessages.InvalidNonNegativeValue(name));
                        }

                        options = options with { ReconnectTimeoutMs = timeout };
                        break;
                    }

                case "--wait":
                    if (hasInlineValue)
                    {
                        return ArgParseResult.UsageError(CliMessages.OptionDoesNotTakeValue(name));
                    }

                    options = options with { Wait = true };
                    break;

                case "--wait-timeout":
                    {
                        if (!TryTakeValue(name, inlineValue, hasInlineValue, args, ref index, out var raw, out var failure))
                        {
                            return failure;
                        }

                        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var timeout))
                        {
                            return ArgParseResult.UsageError(CliMessages.InvalidOptionValue(name, raw));
                        }

                        if (timeout < 0)
                        {
                            return ArgParseResult.UsageError(CliMessages.InvalidNonNegativeValue(name));
                        }

                        options = options with { WaitTimeoutMs = timeout, Wait = true };
                        break;
                    }

                case "-l":
                case "--log":
                    {
                        if (!TryTakeValue(name, inlineValue, hasInlineValue, args, ref index, out var raw, out var failure))
                        {
                            return failure;
                        }

                        if (string.IsNullOrWhiteSpace(raw))
                        {
                            return ArgParseResult.UsageError(CliMessages.MissingOptionValue(name));
                        }

                        options = options with { LogPath = raw };
                        break;
                    }

                case "--log-overwrite":
                    if (hasInlineValue)
                    {
                        return ArgParseResult.UsageError(CliMessages.OptionDoesNotTakeValue(name));
                    }

                    options = options with { LogOverwrite = true };
                    break;

                case "--log-format":
                    {
                        if (!TryTakeValue(name, inlineValue, hasInlineValue, args, ref index, out var raw, out var failure))
                        {
                            return failure;
                        }

                        if (!ConnectOptionValues.TryParseLogFormat(raw, out var logFormat))
                        {
                            return ArgParseResult.UsageError(CliMessages.InvalidOptionValue(name, raw));
                        }

                        options = options with { LogFormat = logFormat };
                        break;
                    }

                case "--no-profile":
                    if (hasInlineValue)
                    {
                        return ArgParseResult.UsageError(CliMessages.OptionDoesNotTakeValue(name));
                    }

                    options = options with { NoProfile = true };
                    break;

                case "--idle-exit":
                    {
                        if (!TryTakeValue(name, inlineValue, hasInlineValue, args, ref index, out var raw, out var failure))
                        {
                            return failure;
                        }

                        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idleExit))
                        {
                            return ArgParseResult.UsageError(CliMessages.InvalidOptionValue(name, raw));
                        }

                        if (idleExit < 0)
                        {
                            return ArgParseResult.UsageError(CliMessages.InvalidNonNegativeValue(name));
                        }

                        options = options with { IdleExitMs = idleExit };
                        break;
                    }

                case "--duration":
                    {
                        if (!TryTakeValue(name, inlineValue, hasInlineValue, args, ref index, out var raw, out var failure))
                        {
                            return failure;
                        }

                        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var duration))
                        {
                            return ArgParseResult.UsageError(CliMessages.InvalidOptionValue(name, raw));
                        }

                        if (duration <= 0)
                        {
                            return ArgParseResult.UsageError(CliMessages.InvalidPositiveValue(name));
                        }

                        options = options with { DurationMs = duration };
                        break;
                    }

                case "-q":
                case "--quiet":
                    if (hasInlineValue)
                    {
                        return ArgParseResult.UsageError(CliMessages.OptionDoesNotTakeValue(name));
                    }

                    options = options with { Quiet = true };
                    break;

                default:
                    return ArgParseResult.UsageError(CliMessages.UnknownOption(name));
            }
        }

        options = options with { Target = target };

        var conflict = ValidateConflicts(options);
        if (conflict is not null)
        {
            return conflict;
        }

        var rangeError = ValidateSerialRanges(options);
        return rangeError is null ? ArgParseResult.Connect(options) : ArgParseResult.ConfigError(rangeError);
    }

    /// <summary>
    /// Exit-2 flag conflicts. Serial range validation (exit 6) is deliberately separate so
    /// <c>connect COM999 --baud 10</c> reports invalid configuration, never a missing port.
    /// </summary>
    private static ArgParseResult? ValidateConflicts(ConnectOptions options)
    {
        if (options.Hex && options.Vt is not null)
        {
            return ArgParseResult.UsageError(CliMessages.HexVtConflict());
        }

        if (options.NoReconnect && options.ReconnectExplicit)
        {
            return ArgParseResult.UsageError(CliMessages.ReconnectConflict());
        }

        if (options.NoReconnect && options.ReconnectTimeoutMs is not null)
        {
            return ArgParseResult.UsageError(CliMessages.NoReconnectTimeoutConflict());
        }

        if (options.Rts
            && options.FlowControl is { } flowControl
            && flowControl is SerialFlowControl.RtsCts or SerialFlowControl.RtsCtsXonXoff)
        {
            return ArgParseResult.UsageError(CliMessages.RtsFlowConflict(flowControl));
        }

        if (options.LogOverwrite && options.LogPath is null)
        {
            return ArgParseResult.UsageError(CliMessages.LogOverwriteRequiresLog());
        }

        if (options.LogFormat is not null && options.LogPath is null)
        {
            return ArgParseResult.UsageError(CliMessages.LogFormatRequiresLog());
        }

        if (options.NoProfile && IsLastTarget(options.Target))
        {
            return ArgParseResult.UsageError(CliMessages.LastRequiresProfile());
        }

        if (options.CommandKey is { } commandKey && commandKey == options.Escape)
        {
            return ArgParseResult.UsageError(CliMessages.EscapeCommandKeyConflict());
        }

        return null;
    }

    private static string? ValidateSerialRanges(ConnectOptions options)
    {
        if (options.Baud is { } baud && !BaudRateRules.IsValid(baud))
        {
            return CliMessages.InvalidBaudRate(baud);
        }

        if (options.DataBits is { } dataBits && dataBits is < 5 or > 8)
        {
            return CliMessages.InvalidDataBits(dataBits);
        }

        return null;
    }

    internal static bool IsHelpToken(string token) =>
        string.Equals(token, "-h", StringComparison.Ordinal) || string.Equals(token, "--help", StringComparison.Ordinal);

    private static bool IsVersionToken(string token) => string.Equals(token, "--version", StringComparison.Ordinal);

    private static bool IsLastTarget(string? target) =>
        string.Equals(target?.Trim(), "last", StringComparison.OrdinalIgnoreCase);

    internal static (string Name, string? Value, bool HasValue) SplitOption(string token)
    {
        var equalsIndex = token.IndexOf('=', StringComparison.Ordinal);
        return equalsIndex < 0
            ? (token, null, false)
            : (token[..equalsIndex], token[(equalsIndex + 1)..], true);
    }

    private static bool TryTakeValue(
        string option,
        string? inlineValue,
        bool hasInlineValue,
        string[] args,
        ref int index,
        [NotNullWhen(true)] out string value,
        [NotNullWhen(false)] out ArgParseResult? failure)
    {
        failure = null;

        if (hasInlineValue)
        {
            if (string.IsNullOrEmpty(inlineValue))
            {
                value = string.Empty;
                failure = ArgParseResult.UsageError(CliMessages.MissingOptionValue(option));
                return false;
            }

            value = inlineValue;
            return true;
        }

        if (index + 1 >= args.Length)
        {
            value = string.Empty;
            failure = ArgParseResult.UsageError(CliMessages.MissingOptionValue(option));
            return false;
        }

        index++;
        value = args[index];
        return true;
    }
}
