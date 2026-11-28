namespace ChingSerials.Core.Discovery;

public enum DeviceIdentityConfidence : byte
{
    SerialNumber = 3,
    TopologyPath = 2,
    InstanceId = 1,
    PortNameOnly = 0,
}

public sealed record DeviceIdentity(
    string Fingerprint,
    DeviceIdentityConfidence Confidence,
    string? VendorId,
    string? ProductId,
    string? SerialNumber,
    string? UsbInterface,
    string? LocationPath);

public sealed record PortDescriptor(
    string PortName,
    string FriendlyName,
    string DisplayName,
    string? Description,
    string? Manufacturer,
    string? DriverName,
    string? DeviceInstanceId,
    bool IsUsb,
    DeviceIdentity Identity);

public sealed class PortsChangedEventArgs : EventArgs
{
    public required IReadOnlyList<PortDescriptor> CurrentPorts { get; init; }

    public required IReadOnlyList<PortDescriptor> Added { get; init; }

    public required IReadOnlyList<PortDescriptor> Removed { get; init; }
}

public interface IPortDiscoveryService : IDisposable
{
    IReadOnlyList<PortDescriptor> GetPorts();

    event EventHandler<PortsChangedEventArgs>? PortsChanged;

    void StartWatching();

    void StopWatching();
}
