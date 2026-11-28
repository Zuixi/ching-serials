using Microsoft.UI.Xaml;

namespace ChingSerials.App.Shell;

public interface IToolPanel
{
    string Id { get; }

    string TitleResourceKey { get; }

    string Glyph { get; }

    int Order { get; }

    UIElement CreateView();
}
