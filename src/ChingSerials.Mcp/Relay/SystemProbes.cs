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
        var processes = Process.GetProcessesByName(GuiProcessName);
        var found = false;

        try
        {
            foreach (var process in processes)
            {
                if (found)
                {
                    continue;
                }

                try
                {
                    if (process.SessionId == sessionId)
                    {
                        found = true;
                    }
                }
                catch (InvalidOperationException)
                {
                    // The process exited while being inspected.
                }
            }
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }

        return found;
    }
}

/// <summary>Real Session 0 / interactive-desktop probe.</summary>
internal sealed class Win32UserSessionProbe : IUserSessionProbe
{
    public int CurrentSessionId => Process.GetCurrentProcess().SessionId;

    public bool IsSessionZero => CurrentSessionId == 0;
}
