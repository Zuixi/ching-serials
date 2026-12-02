namespace ChingSerials.App.Shell;

/// <summary>
/// Scoped per-tab marker that tells <see cref="ITabWorkspaceBase"/> which concrete workspace
/// (<see cref="ISessionWorkspace"/> or <see cref="IBusMonitorWorkspace"/>) to resolve.
/// </summary>
public sealed class TabScopeContext
{
    public TabKind Kind { get; set; } = TabKind.SerialSession;
}
