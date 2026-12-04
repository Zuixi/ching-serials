using ChingSerials.App.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;

namespace ChingSerials.App.Panels.NetworkForward;

public sealed class NetworkForwardPanel(IServiceProvider services) : IToolPanel
{
    public string Id => "network-forward";

    public string TitleResourceKey => "Panel_NetworkForward";

    public string Glyph => char.ConvertFromUtf32(0xE8CE);

    public int Order => 60;

    public UIElement CreateView() => services.GetRequiredService<NetworkForwardView>();
}
