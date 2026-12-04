using ChingSerials.Cli.Cli.Args;
using ChingSerials.Core;
using Xunit;

namespace ChingSerials.Cli.Tests.Args;

public sealed class CliMessagesTests
{
    [Fact]
    public void FormatSerialConfig_DefaultsToEightNOne()
    {
        Assert.Equal("115200 8N1", CliMessages.FormatSerialConfig(new SerialConfig()));
    }

    [Fact]
    public void FormatSerialConfig_IncludesParityStopBitsAndFlow()
    {
        var config = new SerialConfig(
            BaudRate: 9600,
            DataBits: 7,
            Parity: SerialParity.Even,
            StopBits: SerialStopBits.Two,
            FlowControl: SerialFlowControl.RtsCts);

        Assert.Equal("9600 7E2 rtscts", CliMessages.FormatSerialConfig(config));
    }

    [Fact]
    public void FormatSerialConfig_RendersOnePointFiveStopBits()
    {
        var config = new SerialConfig(BaudRate: 57600, StopBits: SerialStopBits.OnePointFive);

        Assert.Equal("57600 8N1.5", CliMessages.FormatSerialConfig(config));
    }

    [Fact]
    public void ConnectBanner_ShowsExitAndCommandKeys()
    {
        var banner = CliMessages.ConnectBanner(
            "COM5",
            new SerialConfig(),
            KeySpec.DefaultEscape,
            KeySpec.DefaultCommandKey);

        Assert.Equal("[cserial] COM5 connected (115200 8N1; exit: Ctrl+], cmd: Ctrl+^ ?)", banner);
    }

    [Fact]
    public void ConnectBanner_ShowsNoneWhenChordsDisabled()
    {
        var banner = CliMessages.ConnectBanner("COM5", new SerialConfig(), new KeySpec(0x18), null);

        Assert.Contains("exit: Ctrl+X", banner, StringComparison.Ordinal);
        Assert.Contains("cmd: none", banner, StringComparison.Ordinal);
    }

    [Fact]
    public void ErrorAndNotice_UseContractPrefixes()
    {
        Assert.Equal("[cserial] hello", CliMessages.Notice("hello"));
        Assert.Equal("error: hello", CliMessages.Error("hello"));
        Assert.StartsWith("error: ", CliMessages.PortNotFound("COM5"), StringComparison.Ordinal);
        Assert.Contains("not found", CliMessages.PortNotFound("COM5"), StringComparison.Ordinal);
    }

    [Fact]
    public void PortBusy_StatesTheContractMessage()
    {
        var message = CliMessages.PortBusy("COM5");

        Assert.Contains("COM5 is in use by another program", message, StringComparison.Ordinal);
        Assert.Contains("--wait", message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnsentBytes_UsesInvariantCount()
    {
        Assert.Equal("error: 42 bytes could not be sent.", CliMessages.UnsentBytes(42));
    }
}
