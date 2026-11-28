using ChingSerials.App.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;

namespace ChingSerials.App.Panels.QuickCommands;

public sealed class QuickCommandsPanel(IServiceProvider services) : IToolPanel
{
    public string Id => "quick-commands";

    public string TitleResourceKey => "Panel_QuickCommands";

    public string Glyph => "\uE945";

    public int Order => 10;

    public UIElement CreateView() => services.GetRequiredService<QuickCommandsView>();
}
