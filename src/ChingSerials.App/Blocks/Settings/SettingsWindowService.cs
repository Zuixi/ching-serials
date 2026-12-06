using ChingSerials.App.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;

namespace ChingSerials.App.Blocks.Settings;

public sealed class SettingsWindowService : ISettingsWindowService
{
    private readonly IServiceProvider _services;
    private Window? _ownerWindow;
    private SettingsWindow? _activeWindow;
    private bool _settingsOpened;

    public SettingsWindowService(IServiceProvider services)
    {
        _services = services;
    }

    public void AttachOwnerWindow(Window ownerWindow)
    {
        ArgumentNullException.ThrowIfNull(ownerWindow);
        _ownerWindow = ownerWindow;
    }

    public void ShowOrActivate()
    {
        if (_activeWindow is not null)
        {
            _activeWindow.Activate();
            return;
        }

        _settingsOpened = true;
        var window = _services.GetRequiredService<SettingsWindow>();
        window.Closed += OnSettingsWindowClosed;
        _activeWindow = window;

        window.PrepareForShow(_ownerWindow);
        window.Activate();
    }

    public void ShowAppearance()
    {
        _settingsOpened = true;
        _services.GetRequiredService<SettingsViewModel>().SelectSection(SettingsSectionKind.Appearance);
        ShowOrActivate();
    }

    public void ShowAbout(bool triggerUpdateCheck = false)
    {
        _settingsOpened = true;
        _services.GetRequiredService<SettingsViewModel>().SelectSection(SettingsSectionKind.About);
        ShowOrActivate();
        if (triggerUpdateCheck)
        {
            _services.GetRequiredService<IUpdateCoordinator>()
                .CheckForUpdatesAsync(Core.Updates.UpdateCheckTrigger.Manual)
                .Forget();
        }
    }

    public void Toggle()
    {
        if (_activeWindow is not null)
        {
            CloseIfOpen();
        }
        else
        {
            ShowOrActivate();
        }
    }

    public void CloseIfOpen()
    {
        var window = _activeWindow;
        if (window is null)
        {
            return;
        }

        _activeWindow = null;
        window.Closed -= OnSettingsWindowClosed;
        window.Close();
    }

    public Task CancelPendingPersistenceAsync() =>
        _settingsOpened && _services is not null
            ? _services.GetRequiredService<SettingsViewModel>().CancelPendingFontPersistenceAsync()
            : Task.CompletedTask;

    private void OnSettingsWindowClosed(object sender, WindowEventArgs args)
    {
        if (ReferenceEquals(_activeWindow, sender))
        {
            _activeWindow.Closed -= OnSettingsWindowClosed;
            _activeWindow = null;
        }
    }
}
