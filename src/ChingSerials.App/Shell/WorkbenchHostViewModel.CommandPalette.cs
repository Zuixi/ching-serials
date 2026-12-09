using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;

namespace ChingSerials.App.Shell;

public sealed record CommandPaletteItem(
    string Id,
    string Title,
    string Category,
    string Glyph,
    string Shortcut,
    Action Execute);

public sealed partial class WorkbenchHostViewModel
{
    private readonly List<CommandPaletteItem> _allPaletteItems = [];

    [ObservableProperty]
    public partial bool IsCommandPaletteOpen { get; set; }

    [ObservableProperty]
    public partial string CommandPaletteQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CommandPalettePlaceholder { get; set; } = string.Empty;

    public ObservableCollection<CommandPaletteItem> FilteredPaletteItems { get; } = [];

    partial void OnCommandPaletteQueryChanged(string value) =>
        RefreshFilteredPaletteItems();

    public void OpenCommandPalette()
    {
        var isZh = _localization.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            || (string.Equals(_localization.CurrentLanguage, "system", StringComparison.OrdinalIgnoreCase)
                && System.Globalization.CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase));
        CommandPalettePlaceholder = isZh
            ? "Ctrl+Shift+P — 搜索命令、面板或快捷指令..."
            : "Ctrl+Shift+P — Search commands, panels, or quick commands...";
        RebuildCommandPaletteItems();
        CommandPaletteQuery = string.Empty;
        RefreshFilteredPaletteItems();
        IsCommandPaletteOpen = true;
    }

    public void CloseCommandPalette()
    {
        IsCommandPaletteOpen = false;
        CommandPaletteQuery = string.Empty;
    }

    public void ExecuteCommandPaletteItem(CommandPaletteItem? item)
    {
        if (item is null)
        {
            return;
        }

        CloseCommandPalette();
        item.Execute();
    }

    private void RebuildCommandPaletteItems()
    {
        _allPaletteItems.Clear();

        var actionCat = _localization.GetString("App_DisplayName");
        var layoutCat = _localization.GetString("ConnectionBar_LayoutLogButton.Content");
        var panelCat = _localization.GetString("ConnectionBar_ToolShelfButton.ToolTipService.ToolTip");

        _allPaletteItems.Add(new CommandPaletteItem(
            "toggle-connect",
            _workspace.Session.State == Core.SessionState.Connected
                ? _localization.GetString("ConnectionBar_CloseLabel")
                : _localization.GetString("ConnectionBar_OpenLabel"),
            actionCat,
            "\uE703",
            "F5",
            () => _messenger.Send(new ToggleConnectMessage())));

        _allPaletteItems.Add(new CommandPaletteItem(
            "focus-port",
            _localization.GetString("ConnectionBar_PortPicker.PlaceholderText"),
            actionCat,
            "\uE88E",
            "Ctrl+K",
            () => _messenger.Send(new FocusPortPickerMessage())));

        _allPaletteItems.Add(new CommandPaletteItem(
            "clear-viewport",
            _localization.GetString("ReceiveViewport_ClearButton.ToolTipService.ToolTip"),
            actionCat,
            "\uE74D",
            "Ctrl+L",
            () => _messenger.Send(new ClearViewportMessage())));

        _allPaletteItems.Add(new CommandPaletteItem(
            "focus-search",
            _localization.GetString("ReceiveViewport_SearchButton.ToolTipService.ToolTip"),
            actionCat,
            "\uE721",
            "Ctrl+F",
            () => _messenger.Send(new FocusSearchMessage())));

        _allPaletteItems.Add(new CommandPaletteItem(
            "toggle-pause",
            _localization.GetString("ReceiveViewport_PauseButton.ToolTipService.ToolTip"),
            actionCat,
            "\uE769",
            "Ctrl+P",
            () => _messenger.Send(new TogglePauseScrollMessage())));

        _allPaletteItems.Add(new CommandPaletteItem(
            "focus-composer",
            _localization.GetString("SendComposer_SendButton.Content"),
            actionCat,
            "\uE724",
            "Ctrl+E",
            () => _messenger.Send(new FocusSendComposerMessage())));

        _allPaletteItems.Add(new CommandPaletteItem(
            "layout-log",
            _localization.GetString("ConnectionBar_LayoutLogButton.Content"),
            layoutCat,
            "\uE8FD",
            string.Empty,
            () => _workspace.SetCenterLayout(CenterLayoutMode.LogOnly)));

        _allPaletteItems.Add(new CommandPaletteItem(
            "layout-split",
            _localization.GetString("ConnectionBar_LayoutSplitButton.Content"),
            layoutCat,
            "\uE744",
            "Alt+W",
            () => _workspace.SetCenterLayout(CenterLayoutMode.Split)));

        _allPaletteItems.Add(new CommandPaletteItem(
            "layout-plot",
            _localization.GetString("ConnectionBar_LayoutPlotButton.Content"),
            layoutCat,
            "\uE9D2",
            string.Empty,
            () => _workspace.SetCenterLayout(CenterLayoutMode.PlotOnly)));

        foreach (var panel in ToolPanels)
        {
            var id = panel.Id;
            _allPaletteItems.Add(new CommandPaletteItem(
                $"panel-{id}",
                panel.Title,
                panelCat,
                panel.Glyph,
                string.Empty,
                () => OpenPanel(id)));
        }

        _allPaletteItems.Add(new CommandPaletteItem(
            "open-settings",
            _localization.GetString("ConnectionBar_SettingsButton.ToolTipService.ToolTip"),
            actionCat,
            "\uE713",
            "Ctrl+,",
            OpenSettings));

        var quickCommands = _quickCommandStore.GetAll();
        for (var i = 0; i < quickCommands.Count; i++)
        {
            var cmd = quickCommands[i];
            var shortcut = cmd.ShortcutSlot is >= 1 and <= 9 ? $"Ctrl+{cmd.ShortcutSlot}" : string.Empty;
            var commandCopy = cmd;
            _allPaletteItems.Add(new CommandPaletteItem(
                $"quick-{commandCopy.Id}",
                string.IsNullOrWhiteSpace(commandCopy.Name) ? commandCopy.Payload : commandCopy.Name,
                commandCopy.GroupName,
                "\uE945",
                shortcut,
                () => SendQuickCommandAsync(commandCopy).Forget()));
        }
    }

    private void RefreshFilteredPaletteItems()
    {
        FilteredPaletteItems.Clear();
        var query = CommandPaletteQuery?.Trim() ?? string.Empty;
        for (var i = 0; i < _allPaletteItems.Count; i++)
        {
            var item = _allPaletteItems[i];
            if (string.IsNullOrEmpty(query)
                || item.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Category.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Shortcut.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                FilteredPaletteItems.Add(item);
            }
        }
    }
}
