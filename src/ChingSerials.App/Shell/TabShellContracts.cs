using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.Messaging;

namespace ChingSerials.App.Shell;

public enum TabKind : byte
{
    SerialSession = 0,
}

public interface ITabWorkspaceBase : IAsyncDisposable
{
    Guid TabId { get; }

    TabKind Kind { get; }

    string TabTitle { get; }

    IRawFrameStore Frames { get; }

    IFileRecorder Recorder { get; }

    DisplayOptions DisplayOptions { get; }

    bool HasActiveWorkForCloseConfirmation { get; }

    event EventHandler? TabMetadataChanged;

    event EventHandler<DisplayOptions>? DisplayOptionsChanged;

    void UpdateDisplayOptions(Func<DisplayOptions, DisplayOptions> updater);
}

public interface ITabShellCoordinator
{
    IReadOnlyList<ITabWorkspaceBase> OpenTabs { get; }

    ITabWorkspaceBase? ActiveTab { get; }

    ISessionWorkspace? ActiveSerialWorkspace { get; }

    IMessenger? ActiveTabMessenger { get; }

    event EventHandler? ActiveTabChanged;

    event EventHandler? TabsChanged;

    Guid CreateSerialTab(bool activate = true);

    bool ActivateTab(Guid tabId);

    Task<bool> RequestCloseTabAsync(Guid tabId);
}
