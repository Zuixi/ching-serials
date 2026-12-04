using ChingSerials.Cli.Cli.Args;
using ChingSerials.Core;
using ChingSerials.Core.Storage;

namespace ChingSerials.Cli.Cli.Targets;

internal sealed record MergedConfig(SerialConfig SerialConfig, TextEncodingKind Encoding);

internal sealed record ConfigMergeResult(MergedConfig? Merged, string? ErrorMessage)
{
    public bool IsValid => Merged is not null;

    public ExitCode ExitCode => IsValid ? ExitCode.Success : ExitCode.InvalidConfig;
}

/// <summary>
/// Merges explicit CLI flags over the saved <see cref="DeviceProfile"/> over the built-in defaults
/// (<c>115200 8N1</c>, no flow, UTF-8). The saved profile's <c>ViewMode</c>/<c>Framing</c> are ignored,
/// and <c>InitialDtr</c>/<c>InitialRts</c> are always overwritten from <c>--dtr</c>/<c>--rts</c> (C2).
/// The merged result is re-validated because a stored profile may hold out-of-range values.
/// </summary>
internal static class ConfigMerger
{
    public static ConfigMergeResult Merge(ConnectOptions options, DeviceProfile? profile)
    {
        ArgumentNullException.ThrowIfNull(options);

        var saved = options.NoProfile ? null : profile;
        var savedSerial = saved?.SerialConfig;

        var serialConfig = new SerialConfig(
            options.Baud ?? savedSerial?.BaudRate ?? 115200,
            options.DataBits ?? savedSerial?.DataBits ?? 8,
            options.Parity ?? savedSerial?.Parity ?? SerialParity.None,
            options.StopBits ?? savedSerial?.StopBits ?? SerialStopBits.One,
            options.FlowControl ?? savedSerial?.FlowControl ?? SerialFlowControl.None,
            InitialDtr: options.Dtr,
            InitialRts: options.Rts);

        var encoding = options.Encoding ?? saved?.Encoding ?? TextEncodingKind.Utf8;

        var error = Validate(serialConfig, encoding);
        return error is null
            ? new ConfigMergeResult(new MergedConfig(serialConfig, encoding), null)
            : new ConfigMergeResult(null, error);
    }

    private static string? Validate(SerialConfig config, TextEncodingKind encoding)
    {
        if (!BaudRateRules.IsValid(config.BaudRate))
        {
            return CliMessages.InvalidBaudRate(config.BaudRate);
        }

        if (config.DataBits is < 5 or > 8)
        {
            return CliMessages.InvalidDataBits(config.DataBits);
        }

        if (!Enum.IsDefined(config.Parity))
        {
            return CliMessages.InvalidSerialConfig("unsupported parity value in the saved profile");
        }

        if (!Enum.IsDefined(config.StopBits))
        {
            return CliMessages.InvalidSerialConfig("unsupported stop-bits value in the saved profile");
        }

        if (!Enum.IsDefined(config.FlowControl))
        {
            return CliMessages.InvalidSerialConfig("unsupported flow-control value in the saved profile");
        }

        if (!Enum.IsDefined(encoding))
        {
            return CliMessages.InvalidSerialConfig("unsupported encoding in the saved profile");
        }

        if (config.InitialRts
            && config.FlowControl is SerialFlowControl.RtsCts or SerialFlowControl.RtsCtsXonXoff)
        {
            return CliMessages.RtsFlowConflict(config.FlowControl);
        }

        return null;
    }
}
