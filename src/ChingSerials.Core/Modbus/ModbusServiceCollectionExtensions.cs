using Microsoft.Extensions.DependencyInjection;

namespace ChingSerials.Core.Modbus;

public static class ModbusServiceCollectionExtensions
{
    public static IServiceCollection AddModbusCore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<IModbusConfigStore, ModbusConfigStore>();
        services.AddTransient<IModbusDecoderTap, ModbusDecoderTap>();
        services.AddTransient<IModbusMasterEngine, ModbusMasterEngine>();
        return services;
    }
}
