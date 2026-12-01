using ChingSerials.Core.Discovery;
using ChingSerials.Core.Session;

namespace ChingSerials.App.Shell;

public sealed partial class BusMonitorWorkspace
{
    private DemoBusSimulator? _demoSimulator;

    public async Task ToggleDemoBusAsync()
    {
        if (IsDemoBusRunning)
        {
            await StopMonitoringAsync();
            return;
        }

        SelectedPortA = CreateDemoBusDescriptor(
            DemoBusPorts.ChannelA,
            _localization.GetString("BusMonitor_DemoChannelAFriendlyName"));
        SelectedPortB = CreateDemoBusDescriptor(
            DemoBusPorts.ChannelB,
            _localization.GetString("BusMonitor_DemoChannelBFriendlyName"));
        UseIndependentChannelBConfig = false;
        SharedOrChannelAConfig = SharedOrChannelAConfig with { BaudRate = 921600 };

        await StartMonitoringAsync();
        if (MonitorSession.State != BusMonitorState.Monitoring)
        {
            return;
        }

        var loopbackA = _transportFactory.TryGetActiveLoopback(DemoBusPorts.ChannelA);
        var loopbackB = _transportFactory.TryGetActiveLoopback(DemoBusPorts.ChannelB);
        if (loopbackA is null || loopbackB is null)
        {
            await StopMonitoringAsync();
            return;
        }

        var simulator = new DemoBusSimulator(loopbackA, loopbackB);
        _demoSimulator = simulator;
        await simulator.StartAsync();
        TabMetadataChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task StopDemoSimulatorAsync()
    {
        var simulator = _demoSimulator;
        _demoSimulator = null;
        if (simulator is null)
        {
            return;
        }

        await simulator.StopAsync();
        await simulator.DisposeAsync();
    }

    private static PortDescriptor CreateDemoBusDescriptor(string portName, string friendlyName) =>
        new(
            PortName: portName,
            FriendlyName: friendlyName,
            DisplayName: $"{portName} · {friendlyName}",
            Description: "Built-in hardware-free dual-channel bus demo",
            Manufacturer: "Ching Serials",
            DriverName: "Loopback",
            DeviceInstanceId: $@"DEMO\BUS\{portName}",
            IsUsb: true,
            Identity: new DeviceIdentity(
                Fingerprint: $"demo:bus:{portName}",
                Confidence: DeviceIdentityConfidence.SerialNumber,
                VendorId: "DEMO",
                ProductId: "BUS",
                SerialNumber: portName,
                UsbInterface: null,
                LocationPath: null));
}
