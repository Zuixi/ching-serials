using ChingSerials.Core.Discovery;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;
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

        // PortSession is intentionally instantiable (Transient), never a global singleton.
        services.AddTransient<IPortSession, PortSession>();

        return services;
    }
}
