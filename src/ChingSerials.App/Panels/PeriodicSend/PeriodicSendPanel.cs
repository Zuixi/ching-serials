using ChingSerials.App.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;

namespace ChingSerials.App.Panels.PeriodicSend;

public sealed class PeriodicSendPanel(IServiceProvider services) : IToolPanel
{
    public string Id => "periodic-send";

    public string TitleResourceKey => "Panel_PeriodicSend";

    public string Glyph => "\uE916";

    public int Order => 20;

    public UIElement CreateView() => services.GetRequiredService<PeriodicSendView>();
}
