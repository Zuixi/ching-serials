using Microsoft.Extensions.DependencyInjection;

namespace ChingSerials.Core.Session;

public static class BusMonitorServiceCollectionExtensions
{
    /// <summary>
    /// Registers the UI-free Bus Monitor core. The App layer wires this into
    /// <c>AddChingSerialsCore</c> when the Bus Monitor tab ships.
    /// </summary>
    public static IServiceCollection AddBusMonitorCore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddTransient<IBusMonitorSession, BusMonitorSession>();
        return services;
    }
}
