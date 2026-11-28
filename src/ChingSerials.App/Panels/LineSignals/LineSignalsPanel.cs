using ChingSerials.App.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;

namespace ChingSerials.App.Panels.LineSignals;

public sealed class LineSignalsPanel(IServiceProvider services) : IToolPanel
{
    public string Id => "line-signals";

    public string TitleResourceKey => "Panel_LineSignals";

    public string Glyph => "\uE957";

    public int Order => 30;

    public UIElement CreateView() => services.GetRequiredService<LineSignalsView>();
}
