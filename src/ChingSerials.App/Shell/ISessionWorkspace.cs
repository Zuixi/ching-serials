using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Session;

namespace ChingSerials.App.Shell;

public interface ISessionWorkspace : ITabWorkspaceBase
{
    IPortSession Session { get; }

    IPeriodicSender PeriodicSender { get; }

    IQuickCommandSequenceRunner SequenceRunner { get; }

    IAutoReplyEngine AutoReply { get; }

    bool EnterSends { get; set; }

    bool IsDemoMode { get; set; }

    bool IsLoopbackFloodRunning { get; }

    PortDescriptor? SelectedPort { get; set; }

    SerialConfig PendingConfig { get; set; }

    event EventHandler<bool>? DemoModeChanged;

    event EventHandler<bool>? LoopbackFloodChanged;

    Task ConnectSelectedAsync(CancellationToken ct = default);

    Task DisconnectAsync(CancellationToken ct = default);

    Task ToggleLoopbackFloodAsync();

    Task StopLoopbackFloodAsync();

    Task PersistActiveProfileAsync(CancellationToken ct = default);
}
