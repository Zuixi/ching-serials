using ChingSerials.App.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;

namespace ChingSerials.App.Panels.AutoReply;

public sealed class AutoReplyPanel(IServiceProvider services) : IToolPanel
{
    public string Id => "auto-reply";

    public string TitleResourceKey => "Panel_AutoReply";

    public string Glyph => char.ConvertFromUtf32(0xE8BD);

    public int Order => 40;

    public UIElement CreateView() => services.GetRequiredService<AutoReplyView>();
}
