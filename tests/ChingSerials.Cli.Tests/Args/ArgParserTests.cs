using ChingSerials.Cli.Cli.Args;
using ChingSerials.Core;
using Xunit;

namespace ChingSerials.Cli.Tests.Args;

public sealed class ArgParserTests
{
    // ---- Dispatch, help, version ---------------------------------------------------------------

    [Fact]
    public void NoArguments_IsUsageError()
    {
        AssertUsageError(ArgParser.Parse([]));
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public void GlobalHelp_ReturnsHelpWithGeneralHelpText(string token)
    {
        var result = ArgParser.Parse([token]);

        Assert.Equal(ArgParseKind.Help, result.Kind);
        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.Equal(CliMessages.GeneralHelp, result.HelpText);
    }

    [Fact]
    public void Version_ReturnsVersion()
    {
        var result = ArgParser.Parse(["--version"]);

        Assert.Equal(ArgParseKind.Version, result.Kind);
        Assert.Equal(ExitCode.Success, result.ExitCode);
    }

    [Fact]
    public void ConnectHelp_ReturnsConnectHelpText()
    {
        var result = ArgParser.Parse(["connect", "--help"]);

        Assert.Equal(ArgParseKind.Help, result.Kind);
        Assert.Equal(CliMessages.ConnectHelp, result.HelpText);
    }

    [Fact]
    public void LsHelp_ReturnsLsHelpText()
    {
        var result = ArgParser.Parse(["ls", "-h"]);

        Assert.Equal(ArgParseKind.Help, result.Kind);
        Assert.Equal(CliMessages.LsHelp, result.HelpText);
    }

    [Theory]
    [InlineData("bogus")]
    [InlineData("--bogus")]
    [InlineData("-x")]
    public void UnknownVerbOrGlobalOption_IsUsageError(string token)
    {
        AssertUsageError(ArgParser.Parse([token]));
    }

    // ---- ls ------------------------------------------------------------------------------------

    [Fact]
    public void Ls_DefaultsToTable()
    {
        var result = ArgParser.Parse(["ls"]);

        Assert.Equal(ArgParseKind.List, result.Kind);
        Assert.NotNull(result.LsOptions);
        Assert.False(result.LsOptions!.Json);
        Assert.False(result.LsOptions.Watch);
    }

    [Theory]
    [InlineData("--json", true, false)]
    [InlineData("--watch", false, true)]
    public void Ls_ParsesSwitches(string token, bool json, bool watch)
    {
        var result = ArgParser.Parse(["ls", token]);

        Assert.Equal(ArgParseKind.List, result.Kind);
        Assert.Equal(json, result.LsOptions!.Json);
        Assert.Equal(watch, result.LsOptions.Watch);
    }

    [Fact]
    public void Ls_WatchWithJson_IsUsageError()
    {
        AssertUsageError(ArgParser.Parse(["ls", "--watch", "--json"]));
    }

    [Fact]
    public void Ls_RejectsPositionals()
    {
        AssertUsageError(ArgParser.Parse(["ls", "COM5"]));
    }

    [Fact]
    public void Ls_RejectsUnknownOptions()
    {
        AssertUsageError(ArgParser.Parse(["ls", "--bogus"]));
    }

    [Fact]
    public void Ls_RejectsValueOnSwitch()
    {
        AssertUsageError(ArgParser.Parse(["ls", "--json=true"]));
    }

    // ---- connect defaults ----------------------------------------------------------------------

    [Fact]
    public void Connect_NoArguments_UsesDocumentedDefaults()
    {
        var options = ExpectConnect(ParseConnectArgs());

        Assert.Null(options.Target);
        Assert.Null(options.Baud);
        Assert.Null(options.DataBits);
        Assert.Null(options.Parity);
        Assert.Null(options.StopBits);
        Assert.Null(options.FlowControl);
        Assert.False(options.Dtr);
        Assert.False(options.Rts);
        Assert.Null(options.Encoding);
        Assert.False(options.Hex);
        Assert.Null(options.Vt);
        Assert.False(options.VtExplicit);
        Assert.False(options.Echo);
        Assert.Equal(BackspaceMode.Del, options.Backspace);
        Assert.Equal(EnterKeyMode.Cr, options.Enter);
        Assert.Equal(KeySpec.DefaultEscape, options.Escape);
        Assert.True(options.CommandKey == KeySpec.DefaultCommandKey);
        Assert.False(options.NoReconnect);
        Assert.True(options.ReconnectEnabled);
        Assert.False(options.Wait);
        Assert.Null(options.WaitTimeoutMs);
        Assert.Null(options.LogPath);
        Assert.False(options.LogOverwrite);
        Assert.Null(options.LogFormat);
        Assert.False(options.NoProfile);
        Assert.Null(options.IdleExitMs);
        Assert.Null(options.DurationMs);
        Assert.False(options.Quiet);
    }

    [Fact]
    public void Connect_ParsesTargetPositional()
    {
        var options = ExpectConnect(ParseConnectArgs(@"\\.\COM12"));

        Assert.Equal(@"\\.\COM12", options.Target);
    }

    // ---- connect values ------------------------------------------------------------------------

    [Fact]
    public void Connect_ParsesSerialOptions()
    {
        var options = ExpectConnect(ParseConnectArgs(
            "COM5",
            "--baud", "9600",
            "--data", "7",
            "--parity", "even",
            "--stop", "1.5",
            "--flow", "rtscts"));

        Assert.Equal(9600, options.Baud);
        Assert.Equal(7, options.DataBits);
        Assert.Equal(SerialParity.Even, options.Parity);
        Assert.Equal(SerialStopBits.OnePointFive, options.StopBits);
        Assert.Equal(SerialFlowControl.RtsCts, options.FlowControl);
    }

    [Theory]
    [InlineData("none", SerialParity.None)]
    [InlineData("n", SerialParity.None)]
    [InlineData("odd", SerialParity.Odd)]
    [InlineData("o", SerialParity.Odd)]
    [InlineData("even", SerialParity.Even)]
    [InlineData("e", SerialParity.Even)]
    [InlineData("mark", SerialParity.Mark)]
    [InlineData("m", SerialParity.Mark)]
    [InlineData("space", SerialParity.Space)]
    [InlineData("s", SerialParity.Space)]
    public void Connect_ParityAliases(string value, SerialParity expected)
    {
        Assert.Equal(expected, ExpectConnect(ParseConnectArgs("--parity", value)).Parity);
    }

    [Theory]
    [InlineData("1", SerialStopBits.One)]
    [InlineData("1.5", SerialStopBits.OnePointFive)]
    [InlineData("2", SerialStopBits.Two)]
    public void Connect_StopBits(string value, SerialStopBits expected)
    {
        Assert.Equal(expected, ExpectConnect(ParseConnectArgs("--stop", value)).StopBits);
    }

    [Theory]
    [InlineData("none", SerialFlowControl.None)]
    [InlineData("rtscts", SerialFlowControl.RtsCts)]
    [InlineData("xonxoff", SerialFlowControl.XonXoff)]
    [InlineData("rtscts-xonxoff", SerialFlowControl.RtsCtsXonXoff)]
    public void Connect_FlowControl(string value, SerialFlowControl expected)
    {
        Assert.Equal(expected, ExpectConnect(ParseConnectArgs("--flow", value)).FlowControl);
    }

    [Theory]
    [InlineData("utf8", TextEncodingKind.Utf8)]
    [InlineData("gbk", TextEncodingKind.Gbk)]
    [InlineData("gb18030", TextEncodingKind.Gb18030)]
    [InlineData("ascii", TextEncodingKind.Ascii)]
    public void Connect_Encoding(string value, TextEncodingKind expected)
    {
        Assert.Equal(expected, ExpectConnect(ParseConnectArgs("--encoding", value)).Encoding);
    }

    [Fact]
    public void Connect_LineOptions()
    {
        var options = ExpectConnect(ParseConnectArgs("--dtr", "--rts", "--echo"));

        Assert.True(options.Dtr);
        Assert.True(options.Rts);
        Assert.True(options.Echo);
    }

    [Theory]
    [InlineData("del", 0)]
    [InlineData("bs", 1)]
    public void Connect_Backspace(string value, int expected)
    {
        Assert.Equal((BackspaceMode)expected, ExpectConnect(ParseConnectArgs("--backspace", value)).Backspace);
    }

    [Theory]
    [InlineData("cr", 0)]
    [InlineData("lf", 1)]
    [InlineData("crlf", 2)]
    public void Connect_Enter(string value, int expected)
    {
        Assert.Equal((EnterKeyMode)expected, ExpectConnect(ParseConnectArgs("--enter", value)).Enter);
    }

    [Theory]
    [InlineData("safe", 0)]
    [InlineData("raw", 1)]
    [InlineData("strip", 2)]
    public void Connect_VtExplicit(string value, int expected)
    {
        var options = ExpectConnect(ParseConnectArgs("--vt", value));
        Assert.Equal((VtPolicy)expected, options.Vt);
        Assert.True(options.VtExplicit);
    }

    [Fact]
    public void Connect_CommandKeyNone_DisablesChords()
    {
        var options = ExpectConnect(ParseConnectArgs("--command-key", "none"));

        Assert.Null(options.CommandKey);
        Assert.True(options.CommandKeyExplicit);
    }

    [Fact]
    public void Connect_EscapeAndCommandKey()
    {
        var options = ExpectConnect(ParseConnectArgs("--escape", "ctrl+x", "--command-key", "ctrl+y"));

        Assert.Equal(new KeySpec(0x18), options.Escape);
        Assert.Equal(new KeySpec(0x19), options.CommandKey);
        Assert.True(options.EscapeExplicit);
        Assert.True(options.CommandKeyExplicit);
    }

    [Fact]
    public void Connect_ReconnectFlags()
    {
        var reconnect = ExpectConnect(ParseConnectArgs("--reconnect"));
        Assert.True(reconnect.ReconnectExplicit);
        Assert.True(reconnect.ReconnectEnabled);

        var noReconnect = ExpectConnect(ParseConnectArgs("--no-reconnect"));
        Assert.True(noReconnect.NoReconnect);
        Assert.False(noReconnect.ReconnectEnabled);

        var timeout = ExpectConnect(ParseConnectArgs("--reconnect-timeout", "5000"));
        Assert.Equal(5000, timeout.ReconnectTimeoutMs);
    }

    [Fact]
    public void Connect_WaitTimeoutAlone_ImpliesWait()
    {
        // Spec 13 §2: --wait-timeout is legal with or without --wait and implies --wait.
        var options = ExpectConnect(ParseConnectArgs("--wait-timeout", "500"));

        Assert.True(options.Wait);
        Assert.Equal(500, options.WaitTimeoutMs);
    }

    [Fact]
    public void Connect_WaitAndWaitTimeoutTogether_IsValid()
    {
        var options = ExpectConnect(ParseConnectArgs("--wait", "--wait-timeout", "500"));

        Assert.True(options.Wait);
        Assert.Equal(500, options.WaitTimeoutMs);
    }

    [Fact]
    public void Connect_LogOptions()
    {
        var options = ExpectConnect(ParseConnectArgs(
            "-l", "capture.log", "--log-overwrite", "--log-format", "raw"));

        Assert.Equal("capture.log", options.LogPath);
        Assert.True(options.LogOverwrite);
        Assert.Equal(CliLogFormat.Raw, options.LogFormat);
    }

    [Fact]
    public void Connect_StreamAndProfileOptions()
    {
        var options = ExpectConnect(ParseConnectArgs(
            "--no-profile", "--idle-exit", "0", "--duration", "100", "-q"));

        Assert.True(options.NoProfile);
        Assert.Equal(0, options.IdleExitMs);
        Assert.Equal(100, options.DurationMs);
        Assert.True(options.Quiet);
    }

    [Theory]
    [InlineData("--baud=115200", 115200)]
    [InlineData("-b=9600", 9600)]
    public void Connect_EqualsSyntax(string token, int expectedBaud)
    {
        Assert.Equal(expectedBaud, ExpectConnect(ParseConnectArgs(token)).Baud);
    }

    [Fact]
    public void Connect_SeparateValueSyntax()
    {
        Assert.Equal(9600, ExpectConnect(ParseConnectArgs("-b", "9600")).Baud);
        Assert.Equal(9600, ExpectConnect(ParseConnectArgs("--baud", "9600")).Baud);
    }

    // ---- usage errors (exit 2) -----------------------------------------------------------------

    [Theory]
    [InlineData("--baud")]
    [InlineData("--baud=")]
    [InlineData("--bogus")]
    [InlineData("--hex=true")]
    [InlineData("--parity", "foo")]
    [InlineData("--stop", "3")]
    [InlineData("--flow", "foo")]
    [InlineData("--encoding", "latin1")]
    [InlineData("--vt", "foo")]
    [InlineData("--backspace", "foo")]
    [InlineData("--enter", "foo")]
    [InlineData("--baud", "abc")]
    [InlineData("--data", "abc")]
    [InlineData("--log-format", "foo")]
    [InlineData("--idle-exit", "-1")]
    [InlineData("--duration", "0")]
    [InlineData("--duration", "-5")]
    [InlineData("--wait-timeout", "-1")]
    [InlineData("--reconnect-timeout", "-1")]
    public void Connect_SyntaxOrTimerErrors_AreUsageErrors(params string[] args)
    {
        AssertUsageError(ParseConnectArgs(args));
    }

    [Fact]
    public void Connect_ExtraPositional_IsUsageError()
    {
        AssertUsageError(ParseConnectArgs("COM5", "COM6"));
    }

    [Fact]
    public void Connect_MissingValueAtEnd_IsUsageError()
    {
        AssertUsageError(ParseConnectArgs("COM5", "--log"));
    }

    // ---- flag-level serial validation (exit 6) -------------------------------------------------

    [Theory]
    [InlineData("--baud", "10")]
    [InlineData("--baud", "5000000")]
    [InlineData("--data", "4")]
    [InlineData("--data", "9")]
    public void Connect_OutOfRangeSerialConfig_IsInvalidConfig(params string[] args)
    {
        AssertConfigError(ParseConnectArgs(args));
    }

    [Fact]
    public void Connect_OutOfRangeBaudBeatsMissingPort()
    {
        // R3-17: flag validation runs before target resolution, so this is exit 6, never exit 3.
        var result = ParseConnectArgs("COM999", "--baud", "10");

        AssertConfigError(result);
    }

    // ---- flag conflicts (exit 2) ---------------------------------------------------------------

    [Fact]
    public void Connect_HexWithoutExplicitVt_Succeeds()
    {
        // Implicit --vt (chosen from stdout type) never conflicts with --hex.
        var options = ExpectConnect(ParseConnectArgs("--hex"));

        Assert.True(options.Hex);
        Assert.Null(options.Vt);
    }

    [Theory]
    [InlineData("raw")]
    [InlineData("safe")]
    [InlineData("strip")]
    public void Connect_HexWithExplicitVt_IsUsageError(string policy)
    {
        AssertUsageError(ParseConnectArgs("--hex", "--vt", policy));
    }

    [Fact]
    public void Connect_EscapeEqualsDefaultCommandKey_IsUsageError()
    {
        AssertUsageError(ParseConnectArgs("--escape", "ctrl+^"));
    }

    [Fact]
    public void Connect_EscapeEqualsCommandKey_IsUsageError()
    {
        AssertUsageError(ParseConnectArgs("--escape", "ctrl+x", "--command-key", "ctrl+x"));
    }

    [Fact]
    public void Connect_EscapeEqualsCommandKey_AllowsNoneOverride()
    {
        var options = ExpectConnect(ParseConnectArgs("--escape", "ctrl+^", "--command-key", "none"));

        Assert.Null(options.CommandKey);
    }

    [Fact]
    public void Connect_ReconnectAndNoReconnect_IsUsageError()
    {
        AssertUsageError(ParseConnectArgs("--reconnect", "--no-reconnect"));
    }

    [Fact]
    public void Connect_NoReconnectWithExplicitTimeout_IsUsageError()
    {
        AssertUsageError(ParseConnectArgs("--no-reconnect", "--reconnect-timeout", "100"));
    }

    [Theory]
    [InlineData("rtscts")]
    [InlineData("rtscts-xonxoff")]
    public void Connect_RtsWithHardwareFlowControl_IsUsageError(string flow)
    {
        AssertUsageError(ParseConnectArgs("--flow", flow, "--rts"));
    }

    [Fact]
    public void Connect_RtsWithSoftwareFlowControl_IsValid()
    {
        var options = ExpectConnect(ParseConnectArgs("--flow", "xonxoff", "--rts"));

        Assert.True(options.Rts);
        Assert.Equal(SerialFlowControl.XonXoff, options.FlowControl);
    }

    [Fact]
    public void Connect_LogOverwriteWithoutLog_IsUsageError()
    {
        AssertUsageError(ParseConnectArgs("--log-overwrite"));
    }

    [Fact]
    public void Connect_LogFormatWithoutLog_IsUsageError()
    {
        AssertUsageError(ParseConnectArgs("--log-format", "hex"));
    }

    [Theory]
    [InlineData("last")]
    [InlineData("LAST")]
    [InlineData(" Last ")]
    public void Connect_LastTargetWithNoProfile_IsUsageError(string target)
    {
        AssertUsageError(ParseConnectArgs(target, "--no-profile"));
    }

    [Fact]
    public void Connect_NonLastTargetWithNoProfile_IsValid()
    {
        var options = ExpectConnect(ParseConnectArgs("COM5", "--no-profile"));

        Assert.True(options.NoProfile);
    }

    [Theory]
    [InlineData("--escape", "ctrl+c")]
    [InlineData("--escape", "ctrl+@")]
    [InlineData("--escape", "0x1b")]
    [InlineData("--escape", "0x00")]
    [InlineData("--escape", "0x20")]
    [InlineData("--escape", "none")]
    [InlineData("--command-key", "ctrl+c")]
    [InlineData("--command-key", "0x09")]
    [InlineData("--command-key", "0x0d")]
    public void Connect_ForbiddenOrInvalidKeys_AreUsageErrors(params string[] args)
    {
        AssertUsageError(ParseConnectArgs(args));
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static ArgParseResult ParseConnectArgs(params string[] args)
    {
        var all = new string[args.Length + 1];
        all[0] = "connect";
        args.CopyTo(all, 1);
        return ArgParser.Parse(all);
    }

    private static ConnectOptions ExpectConnect(ArgParseResult result)
    {
        Assert.Equal(ArgParseKind.Connect, result.Kind);
        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.NotNull(result.ConnectOptions);
        return result.ConnectOptions!;
    }

    private static void AssertUsageError(ArgParseResult result)
    {
        Assert.Equal(ArgParseKind.Error, result.Kind);
        Assert.Equal(ExitCode.Usage, result.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
        Assert.Equal(CliMessages.GeneralHelp, result.HelpText);
    }

    private static void AssertConfigError(ArgParseResult result)
    {
        Assert.Equal(ArgParseKind.Error, result.Kind);
        Assert.Equal(ExitCode.InvalidConfig, result.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }
}
