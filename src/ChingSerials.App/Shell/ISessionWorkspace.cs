using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;

namespace ChingSerials.App.Shell;

public interface ISessionWorkspace : IAsyncDisposable
{
    IPortSession Session { get; }

    IFileRecorder Recorder { get; }

    IPeriodicSender PeriodicSender { get; }

    IQuickCommandSequenceRunner SequenceRunner { get; }

    IAutoReplyEngine AutoReply { get; }

    DisplayOptions DisplayOptions { get; }

    bool EnterSends { get; set; }

    bool IsDemoMode { get; set; }

    bool IsLoopbackFloodRunning { get; }

    PortDescriptor? SelectedPort { get; set; }

    SerialConfig PendingConfig { get; set; }

    event EventHandler<DisplayOptions>? DisplayOptionsChanged;

    event EventHandler<bool>? DemoModeChanged;

    event EventHandler<bool>? LoopbackFloodChanged;

    void UpdateDisplayOptions(Func<DisplayOptions, DisplayOptions> updater);

    Task ConnectSelectedAsync(CancellationToken ct = default);

    Task DisconnectAsync(CancellationToken ct = default);

    Task ToggleLoopbackFloodAsync();

    Task StopLoopbackFloodAsync();

    Task PersistActiveProfileAsync(CancellationToken ct = default);
}
