using ChingSerials.App.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;

namespace ChingSerials.App.Panels.Modbus;

public sealed class ModbusPanel(IServiceProvider services) : IToolPanel
{
    public string Id => "modbus";

    public string TitleResourceKey => "Panel_Modbus";

    public string Glyph => char.ConvertFromUtf32(0xE9D9);

    public int Order => 70;

    public UIElement CreateView() => services.GetRequiredService<ModbusView>();
}
