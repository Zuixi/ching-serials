using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Forwarding;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Modbus;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;
using ChingSerials.Core.Updates;
using ChingSerials.Core.Waveform;
using Microsoft.Extensions.DependencyInjection;

namespace ChingSerials.Core;

public static class CoreServiceCollectionExtensions
{
    public static IServiceCollection AddChingSerialsCore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        EncodingRegistry.EnsureRegistered();

        services.AddSingleton<IPortDiscoveryService, Win32PortDiscoveryService>();
        services.AddSingleton<ISerialTransportFactory, SerialPortStreamTransportFactory>();

        foreach (var provider in ChecksumRegistry.CreateBuiltInProviders())
        {
            services.AddSingleton(provider);
        }

        services.AddSingleton<IChecksumRegistry, ChecksumRegistry>();

        // Storage block (multi-instance safe)
        services.AddSingleton<IStoragePaths, StoragePaths>();
        services.AddSingleton<IAtomicJsonStore, AtomicJsonStore>();
        services.AddSingleton<IAppSettingsStore, AppSettingsStore>();
        services.AddSingleton<IDeviceProfileStore, DeviceProfileStore>();
        services.AddSingleton<IFrameExporter, FrameExporter>();
        services.AddTransient<IFileRecorder, FileRecorderTap>();

        // Automation block
        services.AddSingleton<IQuickCommandStore, QuickCommandStore>();
        services.AddSingleton<ISendHistoryStore, SendHistoryStore>();
        services.AddTransient<IPeriodicSender, PeriodicSender>();
        services.AddTransient<IQuickCommandSequenceRunner, QuickCommandSequenceRunner>();

        // Waveform block (parser + ring buffer + WaveformTap engine)
        services.AddWaveformCore();

        // v1.1 Auto-Reply: rules persist; the engine master switch always starts OFF.
        services.AddSingleton<IAutoReplyRuleStore, AutoReplyRuleStore>();
        services.AddTransient<IAutoReplyEngine, AutoReplyTap>();

        // PortSession is intentionally instantiable (Transient), never a global singleton.
        services.AddSingleton<IPortLeaseRegistry, PortLeaseRegistry>();
        services.AddTransient<IPortSession, PortSession>();

        // v2.0 Dual-Port Passive Bus Monitor (strictly read-only; shares the tab's transport factory).
        services.AddBusMonitorCore();

        // v2.0 Interactive Send + Expect sequence runner and its atomic-JSON definition store.
        services.AddInteractiveSequenceCore();

        // v2.1 Serial-to-network forwarding rule store and interop helpers.
        services.AddForwardingCore();

        // v2.1 MCP SDK-free domain (settings isolation, arbitration, audit, read engine).
        // Resolving these never creates mcp.json and never loads ASP.NET Core or the MCP SDK.
        services.AddSingleton<IMcpSettingsStore, McpSettingsStore>();
        services.AddSingleton<McpAuditLog>();
        services.AddSingleton<IMcpAuditSink>(static sp => sp.GetRequiredService<McpAuditLog>());
        services.AddSingleton<McpOperationCoordinator>();
        services.AddSingleton<FrameReadQueryEngine>();

        // v2.3 Static-manifest auto-update domain (UI-free; zero network calls until invoked by GUI).
        services.AddUpdatesCore();

        // Modbus RTU master & passive frame decoder (UI-free; zero overhead until enabled).
        services.AddModbusCore();

        return services;
    }
}
