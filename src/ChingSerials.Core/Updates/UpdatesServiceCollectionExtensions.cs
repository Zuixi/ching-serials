using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ChingSerials.Core.Updates;

public static class UpdatesServiceCollectionExtensions
{
    public static IServiceCollection AddUpdatesCore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(new UpdateServiceOptions());
        services.AddSingleton<IUpdateStateStore, UpdateStateStore>();
        services.AddSingleton<IInstallationFlavorDetector, InstallationFlavorDetector>();
        services.AddSingleton<ISiblingProcessInspector, SiblingProcessInspector>();
        services.AddSingleton<IUpdateService, UpdateService>();

        return services;
    }
}
