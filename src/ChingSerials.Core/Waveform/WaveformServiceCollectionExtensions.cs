using Microsoft.Extensions.DependencyInjection;

namespace ChingSerials.Core.Waveform;

public static class WaveformServiceCollectionExtensions
{
    public static IServiceCollection AddWaveformCore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddTransient<IWaveformEngine, WaveformTap>();
        return services;
    }
}
