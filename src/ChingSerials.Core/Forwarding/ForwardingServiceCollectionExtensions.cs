using Microsoft.Extensions.DependencyInjection;

namespace ChingSerials.Core.Forwarding;

/// <summary>
/// Dependency-injection registration for the serial-to-network forwarding block.
/// </summary>
public static class ForwardingServiceCollectionExtensions
{
    public static IServiceCollection AddForwardingCore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<IForwardRuleStore, ForwardRuleStore>();
        services.AddSingleton<IForwardEndpointFactory, ForwardEndpointFactory>();
        services.AddTransient<IPortForwarderEngine>(static sp =>
            new PortForwarderEngine(
                sp.GetRequiredService<IForwardEndpointFactory>(),
                sp.GetService<TimeProvider>()));

        return services;
    }
}
