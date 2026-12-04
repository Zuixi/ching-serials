using ChingSerials.App.Blocks.Settings;

namespace ChingSerials.App.Services;

/// <summary>
/// Opens the Settings window on the AI / MCP section without making a UI block reference the
/// Settings block directly (ArchitectureGuardTests.AppUiBlocksAndPanels_DoNotReferenceEachOtherDirectly).
/// </summary>
public interface IMcpSettingsNavigator
{
    void OpenAiMcpSection();
}

public sealed class McpSettingsNavigator : IMcpSettingsNavigator
{
    private readonly SettingsViewModel _settingsViewModel;
    private readonly ISettingsWindowService _settingsWindowService;

    public McpSettingsNavigator(
        SettingsViewModel settingsViewModel,
        ISettingsWindowService settingsWindowService)
    {
        ArgumentNullException.ThrowIfNull(settingsViewModel);
        ArgumentNullException.ThrowIfNull(settingsWindowService);
        _settingsViewModel = settingsViewModel;
        _settingsWindowService = settingsWindowService;
    }

    public void OpenAiMcpSection()
    {
        _settingsViewModel.SelectSection(SettingsSectionKind.AiMcp);
        _settingsWindowService.ShowOrActivate();
    }
}
