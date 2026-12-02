using ChingSerials.Core.Discovery;
using ChingSerials.Core.Session;
using Xunit;

namespace ChingSerials.Core.Tests.Session;

public sealed class PortSelectionPolicyTests
{
    [Fact]
    public void Choose_PrefersPreferredNameWhenSelectable()
    {
        var ports = new[] { Port("COM3", "fp3"), Port("COM5", "fp5") };

        Assert.Equal(1, PortSelectionPolicy.Choose(ports, _ => true, "com5", "fp3"));
    }

    [Fact]
    public void Choose_NeverReturnsNonSelectablePort_FallsBackToFirstSelectable()
    {
        var ports = new[] { Port("COM3", "fp3"), Port("COM5", "fp5"), Port("COM7", "fp7") };
        Func<PortDescriptor, bool> selectable = p => p.PortName != "COM3" && p.PortName != "COM5";

        Assert.Equal(2, PortSelectionPolicy.Choose(ports, selectable, "COM3", "fp5", "COM5"));
    }

    [Fact]
    public void Choose_AllNonSelectable_ReturnsMinusOne()
    {
        var ports = new[] { Port("COM3", "fp3"), Port("COM5", "fp5") };

        Assert.Equal(-1, PortSelectionPolicy.Choose(ports, _ => false, "COM3", "fp3", "COM5"));
    }

    [Fact]
    public void Choose_EmptyList_ReturnsMinusOne() =>
        Assert.Equal(-1, PortSelectionPolicy.Choose([], _ => true, "COM3", "fp3"));

    [Fact]
    public void Choose_FingerprintMatchesWhenNameChangedAfterReplug()
    {
        var ports = new[] { Port("COM3", "fp3"), Port("COM9", "fp5") };

        Assert.Equal(1, PortSelectionPolicy.Choose(ports, _ => true, "COM5", "fp5"));
    }

    [Fact]
    public void Choose_KeepsCurrentWhenPreferredMissing()
    {
        var ports = new[] { Port("COM3", "fp3"), Port("COM7", "fp7") };

        Assert.Equal(1, PortSelectionPolicy.Choose(ports, _ => true, "COM5", "fp5", "COM7"));
    }

    [Fact]
    public void Choose_RestoresPreferredOnceReleased()
    {
        var ports = new[] { Port("COM3", "fp3"), Port("COM5", "fp5") };
        var leased = true;

        Assert.Equal(0, PortSelectionPolicy.Choose(ports, p => !(leased && p.PortName == "COM5"), "COM5", "fp5", "COM3"));

        leased = false;
        Assert.Equal(1, PortSelectionPolicy.Choose(ports, p => !(leased && p.PortName == "COM5"), "COM5", "fp5", "COM3"));
    }

    private static PortDescriptor Port(string name, string fingerprint) =>
        new(
            name,
            $"Test Adapter ({name})",
            "Test Adapter",
            "Test Adapter",
            "Test Vendor",
            "TestDriver",
            null,
            true,
            new DeviceIdentity(fingerprint, DeviceIdentityConfidence.SerialNumber, "10C4", "EA60", "SN", null, null));
}
