using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Forwarding;
using ChingSerials.Core.Modbus;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;
using ChingSerials.Core.Updates;
using Xunit;

namespace ChingSerials.Core.Tests.Storage;

public sealed class StartupPerformanceOptimizationsTests
{
    [Fact]
    public void StorageJsonContext_ProvidesSourceGeneratedMetadataForAllCoreStoreModels()
    {
        var context = StorageJsonContext.Default;

        Assert.NotNull(context.GetTypeInfo(typeof(AppSettings)));
        Assert.NotNull(context.GetTypeInfo(typeof(AtomicJsonStore.VersionedEnvelope<AppSettings>)));
        Assert.NotNull(context.GetTypeInfo(typeof(List<DeviceProfile>)));
        Assert.NotNull(context.GetTypeInfo(typeof(AtomicJsonStore.VersionedEnvelope<List<DeviceProfile>>)));
        Assert.NotNull(context.GetTypeInfo(typeof(UpdateState)));
        Assert.NotNull(context.GetTypeInfo(typeof(AtomicJsonStore.VersionedEnvelope<UpdateState>)));
        Assert.NotNull(context.GetTypeInfo(typeof(List<AutoReplyRule>)));
        Assert.NotNull(context.GetTypeInfo(typeof(AtomicJsonStore.VersionedEnvelope<List<AutoReplyRule>>)));
        Assert.NotNull(context.GetTypeInfo(typeof(List<SendHistoryEntry>)));
        Assert.NotNull(context.GetTypeInfo(typeof(AtomicJsonStore.VersionedEnvelope<List<SendHistoryEntry>>)));
        Assert.NotNull(context.GetTypeInfo(typeof(List<SequenceDefinition>)));
        Assert.NotNull(context.GetTypeInfo(typeof(AtomicJsonStore.VersionedEnvelope<List<SequenceDefinition>>)));
        Assert.NotNull(context.GetTypeInfo(typeof(List<ForwardRule>)));
        Assert.NotNull(context.GetTypeInfo(typeof(AtomicJsonStore.VersionedEnvelope<List<ForwardRule>>)));
        Assert.NotNull(context.GetTypeInfo(typeof(ModbusMasterConfig)));
        Assert.NotNull(context.GetTypeInfo(typeof(AtomicJsonStore.VersionedEnvelope<ModbusMasterConfig>)));
        Assert.NotNull(context.GetTypeInfo(typeof(QuickCommandsDocument)));
        Assert.NotNull(context.GetTypeInfo(typeof(AtomicJsonStore.VersionedEnvelope<QuickCommandsDocument>)));
    }

    [Fact]
    public void Win32PortDiscoveryService_StartWatching_ReusesInitialGetPortsSnapshot()
    {
        var enumerateCount = 0;
        var ports = new[]
        {
            new PortDescriptor(
                "COM3",
                "USB-SERIAL CH340 (COM3)",
                "USB-SERIAL CH340",
                "USB-SERIAL CH340",
                "wch.cn",
                "CH341SER",
                @"USB\VID_1A86&PID_7523\SER01",
                true,
                new DeviceIdentity(
                    "usb:1A86:7523:SER01",
                    DeviceIdentityConfidence.SerialNumber,
                    "1A86",
                    "7523",
                    "SER01",
                    null,
                    null)),
        };

        using var service = new Win32PortDiscoveryService(() =>
        {
            enumerateCount++;
            return ports;
        });

        var initial = service.GetPorts();
        Assert.Single(initial);
        Assert.Equal(1, enumerateCount);

        service.StartWatching();
        Assert.Equal(1, enumerateCount);

        service.StopWatching();
    }

    [Fact]
    public void SerialPortStreamTransport_WarmUp_IsIdempotentAndDoesNotThrow()
    {
        SerialPortStreamTransport.WarmUp();
        SerialPortStreamTransport.WarmUp();
    }
}
