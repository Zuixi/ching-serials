using ChingSerials.App.Services;
using ChingSerials.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;

namespace ChingSerials.App.Shell;

public sealed partial class ShellTabHeader : ObservableObject
{
    public ShellTabHeader(Guid tabId)
    {
        TabId = tabId;
        Title = string.Empty;
        StatusTooltip = string.Empty;
        RecordingTooltip = string.Empty;
        ConnectedDotVisibility = Visibility.Collapsed;
        ConnectingDotVisibility = Visibility.Collapsed;
        DisconnectedDotVisibility = Visibility.Visible;
        RecordingDotVisibility = Visibility.Collapsed;
    }

    public Guid TabId { get; }

    [ObservableProperty]
    public partial string Title { get; set; }

    [ObservableProperty]
    public partial Visibility ConnectedDotVisibility { get; set; }

    [ObservableProperty]
    public partial Visibility ConnectingDotVisibility { get; set; }

    [ObservableProperty]
    public partial Visibility DisconnectedDotVisibility { get; set; }

    [ObservableProperty]
    public partial Visibility RecordingDotVisibility { get; set; }

    [ObservableProperty]
    public partial string StatusTooltip { get; set; }

    [ObservableProperty]
    public partial string RecordingTooltip { get; set; }

    public void Refresh(ITabWorkspaceBase workspace, ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(localization);

        var title = workspace.TabTitle;
        Title = string.IsNullOrWhiteSpace(title)
            ? localization.GetString("Tab_NewSessionTitle")
            : title;

        var state = workspace.GetConnectionState();

        ConnectedDotVisibility = state == SessionState.Connected ? Visibility.Visible : Visibility.Collapsed;
        ConnectingDotVisibility = state is SessionState.Connecting or SessionState.Reconnecting ? Visibility.Visible : Visibility.Collapsed;
        DisconnectedDotVisibility = state == SessionState.Disconnected ? Visibility.Visible : Visibility.Collapsed;
        RecordingDotVisibility = workspace.Recorder.IsRecording ? Visibility.Visible : Visibility.Collapsed;

        StatusTooltip = state switch
        {
            SessionState.Connected when workspace.Kind == TabKind.BusMonitor => localization.GetString("Tab_StatusMonitoring"),
            SessionState.Connected => localization.GetString("Tab_StatusConnected"),
            SessionState.Connecting => localization.GetString("Tab_StatusConnecting"),
            SessionState.Reconnecting => localization.GetString("Tab_StatusReconnecting"),
            _ => localization.GetString("Tab_StatusDisconnected"),
        };

        RecordingTooltip = localization.GetString("Tab_RecordingTooltip");
    }
}
