using ChingSerials.Core.Discovery;
using ChingSerials.Core.Transport;

namespace ChingSerials.App.Shell;

public sealed class SwitchableSerialTransportFactory : ISerialTransportFactory
{
    public const string DemoPortPrefix = "DEMO-";
    public const string DemoPortName = "DEMO-LOOPBACK";
    public const string DemoFingerprint = "demo:loopback:v1";

    private readonly Lock _lock = new();
    private readonly Dictionary<string, LoopbackSerialTransport> _activeLoopbacks = new(StringComparer.OrdinalIgnoreCase);

    public static bool IsDemoPortName(string? portName)
    {
        if (string.IsNullOrWhiteSpace(portName))
        {
            return false;
        }

        var normalized = DeviceIdentityParser.NormalizePortName(portName);
        return normalized.StartsWith(DemoPortPrefix, StringComparison.OrdinalIgnoreCase);
    }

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

    public ISerialTransport Create() => new SwitchableSerialTransport(this);

    public LoopbackSerialTransport? TryGetActiveLoopback(string portName)
    {
        if (string.IsNullOrWhiteSpace(portName))
        {
            return null;
        }

        var normalized = DeviceIdentityParser.NormalizePortName(portName);
        lock (_lock)
        {
            return _activeLoopbacks.TryGetValue(normalized, out var loopback) && loopback.IsOpen
                ? loopback
                : null;
        }
    }

    internal void RegisterActiveLoopback(string normalizedPortName, LoopbackSerialTransport loopback)
    {
        lock (_lock)
        {
            _activeLoopbacks[normalizedPortName] = loopback;
        }
    }

    internal void UnregisterActiveLoopback(string normalizedPortName, LoopbackSerialTransport loopback)
    {
        lock (_lock)
        {
            if (_activeLoopbacks.TryGetValue(normalizedPortName, out var current) && ReferenceEquals(current, loopback))
            {
                _activeLoopbacks.Remove(normalizedPortName);
            }
        }
    }
}
