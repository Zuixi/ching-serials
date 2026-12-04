namespace ChingSerials.Cli.Cli.Args;

/// <summary>Parsed options for the <c>ls</c> verb.</summary>
internal sealed record LsOptions
{
    /// <summary>Emit one JSON array instead of the default table.</summary>
    public bool Json { get; init; }

    /// <summary>Print the initial table, then hot-plug events, until Ctrl+C.</summary>
    public bool Watch { get; init; }

    /// <summary>Parses <c>ls [--json] [--watch]</c> from <paramref name="args"/> after the verb.</summary>
    public static ArgParseResult Parse(string[] args, int startIndex)
    {
        var options = new LsOptions();

        for (var index = startIndex; index < args.Length; index++)
        {
            var token = args[index];
            if (ArgParser.IsHelpToken(token))
            {
                return ArgParseResult.Help(CliMessages.LsTopic);
            }

            if (token.Length == 0 || token[0] != '-')
            {
                return ArgParseResult.UsageError(CliMessages.UnexpectedArgument(token));
            }

            var (name, _, hasValue) = ArgParser.SplitOption(token);
            switch (name)
            {
                case "--json":
                    if (hasValue)
                    {
                        return ArgParseResult.UsageError(CliMessages.OptionDoesNotTakeValue(name));
                    }

                    options = options with { Json = true };
                    break;

                case "--watch":
                    if (hasValue)
                    {
                        return ArgParseResult.UsageError(CliMessages.OptionDoesNotTakeValue(name));
                    }

                    options = options with { Watch = true };
                    break;

                default:
                    return ArgParseResult.UsageError(CliMessages.UnknownOption(name));
            }
        }

        return options.Watch && options.Json
            ? ArgParseResult.UsageError(CliMessages.LsWatchJsonConflict())
            : ArgParseResult.List(options);
    }
}
