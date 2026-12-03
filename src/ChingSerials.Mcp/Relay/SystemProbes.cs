using System.Diagnostics;

namespace ChingSerials.Mcp.Relay;

/// <summary>Real current-session probe for <c>ChingSerials.App</c> processes.</summary>
internal sealed class Win32SessionProcessProbe : ISessionProcessProbe
{
    private const string GuiProcessName = "ChingSerials.App";

    public int CurrentSessionId => Process.GetCurrentProcess().SessionId;

    public bool IsGuiProcessRunningInCurrentSession()
    {
        var sessionId = CurrentSessionId;

        foreach (var process in Process.GetProcessesByName(GuiProcessName))
        {
            using (process)
            {
                try
                {
                    if (process.SessionId == sessionId)
                    {
                        return true;
                    }
                }
                catch (InvalidOperationException)
                {
                    // The process exited while being inspected.
                }
            }
        }

        return false;
    }
}

/// <summary>Real Session 0 / interactive-desktop probe.</summary>
internal sealed class Win32UserSessionProbe : IUserSessionProbe
{
    public int CurrentSessionId => Process.GetCurrentProcess().SessionId;

    public bool IsSessionZero => CurrentSessionId == 0;
}
