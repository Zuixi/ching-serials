using Microsoft.Extensions.DependencyInjection;

namespace ChingSerials.Core;

public static class CoreServiceCollectionExtensions
{
    public static IServiceCollection AddChingSerialsCore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services;
    }
}
