using Microsoft.Extensions.DependencyInjection;

namespace ChingSerials.Core.Automation;

/// <summary>
/// DI registrations for the interactive sequence core. Wired into
/// <c>CoreServiceCollectionExtensions.AddChingSerialsCore</c> by M10.2.
/// </summary>
public static class InteractiveSequenceServiceCollectionExtensions
{
    public static IServiceCollection AddInteractiveSequenceCore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<ISequenceDefinitionStore, SequenceDefinitionStore>();
        services.AddTransient<IInteractiveSequenceRunner, InteractiveSequenceRunner>();

        return services;
    }
}
