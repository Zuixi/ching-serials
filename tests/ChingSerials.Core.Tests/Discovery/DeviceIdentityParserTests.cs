using ChingSerials.Core.Discovery;
using Xunit;

namespace ChingSerials.Core.Tests.Discovery;

public sealed class DeviceIdentityParserTests
{
    [Fact]
    public void Parse_StandardUsbWithUniqueSerial_ReturnsSerialNumberConfidence()
    {
        var (isUsb, identity) = DeviceIdentityParser.Parse(
            "com5",
            @"USB\VID_10C4&PID_EA60\A1B2C3D4",
            locationPath: @"PCIROOT(0)#PCI(1400)#USBROOT(0)#USB(3)");

        Assert.True(isUsb);
        Assert.Equal(DeviceIdentityConfidence.SerialNumber, identity.Confidence);
        Assert.Equal("10C4", identity.VendorId);
        Assert.Equal("EA60", identity.ProductId);
        Assert.Equal("A1B2C3D4", identity.SerialNumber);
        Assert.Null(identity.UsbInterface);
        Assert.Equal("usb:10C4:EA60:sn:A1B2C3D4", identity.Fingerprint);
    }

    [Fact]
    public void Parse_WindowsGeneratedInstanceIdWithAmpersand_DowngradesToTopologyPath()
    {
        var (isUsb, identity) = DeviceIdentityParser.Parse(
            "COM7",
            @"USB\VID_1A86&PID_7523\6&1A2B3C4&0&0000",
            locationPath: @"PCIROOT(0)#PCI(1400)#USBROOT(0)#USB(2)");

        Assert.True(isUsb);
        Assert.Equal(DeviceIdentityConfidence.TopologyPath, identity.Confidence);
        Assert.Equal("1A86", identity.VendorId);
        Assert.Equal("7523", identity.ProductId);
        Assert.Null(identity.SerialNumber);
        Assert.Contains("loc:", identity.Fingerprint, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0001")]
    [InlineData("0000")]
    [InlineData("12345678")]
    [InlineData("FFFFFFFF")]
    public void Parse_PlaceholderUsbSerial_DowngradesToTopologyPath(string placeholderSerial)
    {
        var (isUsb, identity) = DeviceIdentityParser.Parse(
            "COM8",
            $@"USB\VID_10C4&PID_EA60\{placeholderSerial}",
            locationPath: @"PCIROOT(0)#PCI(1400)#USBROOT(0)#USB(4)");

        Assert.True(isUsb);
        Assert.Equal(DeviceIdentityConfidence.TopologyPath, identity.Confidence);
        Assert.Null(identity.SerialNumber);
        Assert.Contains("loc:", identity.Fingerprint, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_CompositeUsbWithParentSerial_ProducesDistinctInterfaceFingerprints()
    {
        const string parentId = @"USB\VID_303A&PID_1001\DC5475C81234";

        var (isUsb0, id0) = DeviceIdentityParser.Parse(
            "COM11",
            @"USB\VID_303A&PID_1001&MI_00\7&2C3D4E&0&0000",
            parentDeviceInstanceId: parentId,
            locationPath: @"PCIROOT(0)#PCI(1400)#USBROOT(0)#USB(1)#USBMI(0)");

        var (isUsb1, id1) = DeviceIdentityParser.Parse(
            "COM12",
            @"USB\VID_303A&PID_1001&MI_01\7&2C3D4E&0&0001",
            parentDeviceInstanceId: parentId,
            locationPath: @"PCIROOT(0)#PCI(1400)#USBROOT(0)#USB(1)#USBMI(1)");

        Assert.True(isUsb0);
        Assert.True(isUsb1);
        Assert.Equal(DeviceIdentityConfidence.SerialNumber, id0.Confidence);
        Assert.Equal(DeviceIdentityConfidence.SerialNumber, id1.Confidence);
        Assert.Equal("DC5475C81234", id0.SerialNumber);
        Assert.Equal("MI_00", id0.UsbInterface);
        Assert.Equal("MI_01", id1.UsbInterface);
        Assert.NotEqual(id0.Fingerprint, id1.Fingerprint);
    }

    [Fact]
    public void Parse_BluetoothAndCom0Com_ReturnNonUsbInstanceIdConfidence()
    {
        var (btUsb, btId) = DeviceIdentityParser.Parse(
            "COM14",
            @"BTHENUM\{00001101-0000-1000-8000-00805F9B34FB}_LOCALMFG&0002\7&123456&0&001122334455");

        var (vUsb, vId) = DeviceIdentityParser.Parse(
            "CNCA0",
            @"COM0COM\PORT\CNCA0");

        Assert.False(btUsb);
        Assert.Equal(DeviceIdentityConfidence.InstanceId, btId.Confidence);
        Assert.StartsWith("pnp:", btId.Fingerprint, StringComparison.Ordinal);

        Assert.False(vUsb);
        Assert.Equal(DeviceIdentityConfidence.InstanceId, vId.Confidence);
        Assert.Equal("pnp:COM0COM\\PORT\\CNCA0", vId.Fingerprint);
    }

    [Fact]
    public void Parse_NoMetadata_FallsBackToPortNameOnly()
    {
        var (isUsb, identity) = DeviceIdentityParser.Parse("COM1", null);

        Assert.False(isUsb);
        Assert.Equal(DeviceIdentityConfidence.PortNameOnly, identity.Confidence);
        Assert.Equal("port:COM1", identity.Fingerprint);
    }

    [Theory]
    [InlineData("USB-SERIAL CH340 (COM5)", "COM5", null, "USB-SERIAL CH340")]
    [InlineData("Silicon Labs CP210x USB to UART Bridge (COM12)", "COM12", null, "Silicon Labs CP210x USB to UART Bridge")]
    [InlineData("(COM3)", "COM3", "Communications Port", "Communications Port")]
    [InlineData(null, "com9", null, "COM9")]
    public void CleanDisplayName_RemovesRedundantComSuffix(
        string? friendlyName,
        string portName,
        string? description,
        string expected)
    {
        var actual = DeviceIdentityParser.CleanDisplayName(friendlyName, portName, description);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void DisambiguateDisplayNames_AppendsPortForDuplicateNames()
    {
        var ports = new[]
        {
            Port("COM3", "蓝牙链接上的标准串行"),
            Port("COM4", "蓝牙链接上的标准串行"),
            Port("COM5", "USB-SERIAL CH340"),
        };

        var labels = DeviceIdentityParser.DisambiguateDisplayNames(ports);

        string[] expected = ["蓝牙链接上的标准串行 (COM3)", "蓝牙链接上的标准串行 (COM4)", "USB-SERIAL CH340"];
        Assert.Equal(expected, labels);
    }

    [Fact]
    public void DisambiguateDisplayNames_LeavesUniqueNamesUntouched()
    {
        var ports = new[]
        {
            Port("COM3", "Communications Port"),
            Port("COM4", "USB-SERIAL CH340"),
        };

        var labels = DeviceIdentityParser.DisambiguateDisplayNames(ports);

        string[] expected = ["Communications Port", "USB-SERIAL CH340"];
        Assert.Equal(expected, labels);
    }

    [Fact]
    public void DisambiguateDisplayNames_DoesNotAppendPortAlreadyPresentInName()
    {
        var ports = new[]
        {
            Port("COM3", "Serial A (COM3)"),
            Port("COM4", "Serial A (COM4)"),
        };

        var labels = DeviceIdentityParser.DisambiguateDisplayNames(ports);

        string[] expected = ["Serial A (COM3)", "Serial A (COM4)"];
        Assert.Equal(expected, labels);
    }

    [Fact]
    public void DisambiguateDisplayNames_ThrowsOnNull()
    {
        Assert.Throws<ArgumentNullException>(() => DeviceIdentityParser.DisambiguateDisplayNames(null!));
    }

    private static PortDescriptor Port(string portName, string displayName) =>
        new(
            PortName: portName,
            FriendlyName: $"{displayName} ({portName})",
            DisplayName: displayName,
            Description: displayName,
            Manufacturer: null,
            DriverName: null,
            DeviceInstanceId: $@"BTHENUM\{{00001101-0000-1000-8000-00805F9B34FB}}_{portName}",
            IsUsb: false,
            Identity: new DeviceIdentity(
                Fingerprint: $"pnp:{portName}",
                Confidence: DeviceIdentityConfidence.InstanceId,
                VendorId: null,
                ProductId: null,
                SerialNumber: null,
                UsbInterface: null,
                LocationPath: null));

    [Fact]
    public void NormalizePortName_StripsWin32PrefixAndUppercases()
    {
        Assert.Equal("COM12", DeviceIdentityParser.NormalizePortName(@"\\.\com12"));
        Assert.Equal("COM3", DeviceIdentityParser.NormalizePortName("  com3  "));
    }

    [Fact]
    public void ComparePortNames_SortsNaturallyByComNumber()
    {
        var ports = new[] { "COM10", "CNCA0", "COM2", "COM1", "COM20", "CNCB0" };
        Array.Sort(ports, DeviceIdentityParser.ComparePortNames);

        Assert.Equal(["COM1", "COM2", "COM10", "COM20", "CNCA0", "CNCB0"], ports);
    }

    [Fact]
    public void ComputeDiff_DetectsAddedRemovedAndNoOpChanges()
    {
        var port1 = CreatePort("COM3", "usb:10C4:EA60:sn:AAA");
        var port2 = CreatePort("COM4", "usb:10C4:EA60:sn:BBB");

        Assert.Null(Win32PortDiscoveryService.ComputeDiff([port1], [port1]));

        var diff = Win32PortDiscoveryService.ComputeDiff([port1], [port2]);
        Assert.NotNull(diff);
        Assert.Single(diff.Added);
        Assert.Equal("COM4", diff.Added[0].PortName);
        Assert.Single(diff.Removed);
        Assert.Equal("COM3", diff.Removed[0].PortName);
    }

    [Fact]
    public void Win32PortDiscoveryService_GetPorts_ExecutesQuicklyWithoutThrowing()
    {
        using var service = new Win32PortDiscoveryService();
        var ports = service.GetPorts();
        Assert.NotNull(ports);
    }

    private static PortDescriptor CreatePort(string portName, string fingerprint) =>
        new(
            portName,
            $"Test ({portName})",
            "Test",
            "Test",
            "Vendor",
            "Driver",
            null,
            true,
            new DeviceIdentity(fingerprint, DeviceIdentityConfidence.SerialNumber, "10C4", "EA60", "AAA", null, null));
}
