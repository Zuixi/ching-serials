using ChingSerials.Core.Discovery;
using ChingSerials.Core.Transport;

namespace ChingSerials.App.Shell;

public sealed class SwitchableSerialTransportFactory : ISerialTransportFactory
{
    public const string DemoPortName = "DEMO-LOOPBACK";
    public const string DemoFingerprint = "demo:loopback:v1";

    private readonly Lock _lock = new();
    private bool _useLoopbackForNextCreate;
    private LoopbackSerialTransport? _activeLoopback;

    public static PortDescriptor CreateDemoPortDescriptor() =>
        new(
            PortName: DemoPortName,
            FriendlyName: "Demo Loopback (Virtual 921600)",
            DisplayName: $"{DemoPortName} · Virtual Loopback",
            Description: "Built-in hardware-free loopback & 921600 baud soak transport",
            Manufacturer: "Ching Serials",
            DriverName: "Loopback",
            DeviceInstanceId: @"DEMO\LOOPBACK\0001",
            IsUsb: true,
            Identity: new DeviceIdentity(
                Fingerprint: DemoFingerprint,
                Confidence: DeviceIdentityConfidence.SerialNumber,
                VendorId: "DEMO",
                ProductId: "0001",
                SerialNumber: "LOOPBACK",
                UsbInterface: null,
                LocationPath: null));

    public LoopbackSerialTransport? ActiveLoopback
    {
        get
        {
            lock (_lock)
            {
                return _activeLoopback;
            }
        }
    }

    public void SetNextTransportLoopback(bool useLoopback)
    {
        lock (_lock)
        {
            _useLoopbackForNextCreate = useLoopback;
            if (!useLoopback)
            {
                _activeLoopback = null;
            }
        }
    }

    public ISerialTransport Create()
    {
        lock (_lock)
        {
            if (_useLoopbackForNextCreate)
            {
                var loopback = new LoopbackSerialTransport
                {
                    EchoWrites = true,
                    LoopbackPins = true,
                };
                _activeLoopback = loopback;
                return loopback;
            }

            _activeLoopback = null;
            return new SerialPortStreamTransport();
        }
    }
}
