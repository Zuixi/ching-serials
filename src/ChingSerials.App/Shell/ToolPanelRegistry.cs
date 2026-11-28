using Microsoft.UI.Xaml;

namespace ChingSerials.App.Shell;

public interface IToolPanelRegistry
{
    IReadOnlyList<IToolPanel> Panels { get; }

    IToolPanel? FindById(string? id);

    UIElement GetOrCreateView(string id);
}

public sealed class ToolPanelRegistry : IToolPanelRegistry
{
    private readonly IReadOnlyList<IToolPanel> _panels;
    private readonly Dictionary<string, IToolPanel> _byId;
    private readonly Dictionary<string, UIElement> _createdViews = new(StringComparer.OrdinalIgnoreCase);

    public ToolPanelRegistry(IEnumerable<IToolPanel> panels)
    {
        ArgumentNullException.ThrowIfNull(panels);

        _panels = panels
            .OrderBy(static p => p.Order)
            .ThenBy(static p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        _byId = _panels.ToDictionary(static p => p.Id, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<IToolPanel> Panels => _panels;

    public IToolPanel? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        return _byId.TryGetValue(id.Trim(), out var panel) ? panel : null;
    }

    public UIElement GetOrCreateView(string id)
    {
        if (_createdViews.TryGetValue(id, out var cached))
        {
            return cached;
        }

        if (!_byId.TryGetValue(id, out var panel))
        {
            throw new KeyNotFoundException($"Unknown tool panel id '{id}'.");
        }

        var view = panel.CreateView();
        _createdViews[id] = view;
        return view;
    }
}
