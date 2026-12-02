using ChingSerials.App.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;

namespace ChingSerials.App.Panels.SequenceRunner;

public sealed class SequenceRunnerPanel(IServiceProvider services) : IToolPanel
{
    public string Id => "sequence-runner";

    public string TitleResourceKey => "Panel_SequenceRunner";

    public string Glyph => char.ConvertFromUtf32(0xE768);

    public int Order => 50;

    public UIElement CreateView() => services.GetRequiredService<SequenceRunnerView>();
}
