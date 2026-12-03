namespace ChingSerials.App.Mcp;

/// <summary>Reports this window's pipe-election role to <c>serial_discover</c> (Spec 12 §6.2).</summary>
public interface IMcpHostRoleProvider
{
    string HostRole { get; }
}

/// <summary>
/// Mutable role holder shared by <see cref="McpHostManager"/> and
/// <see cref="GuiSerialAgentService"/> without a DI cycle.
/// </summary>
public sealed class McpHostRoleProvider : IMcpHostRoleProvider
{
    private readonly Lock _gate = new();
    private string _hostRole = "disabled";

    public string HostRole
    {
        get
        {
            lock (_gate)
            {
                return _hostRole;
            }
        }
    }

    public void SetHostRole(string hostRole)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostRole);

        lock (_gate)
        {
            _hostRole = hostRole;
        }
    }
}
