using System.Diagnostics;

namespace ChingSerials.Mcp;

internal static class Program
{
    public static Task<int> Main(string[] args)
    {
#pragma warning disable CA2000 // Console standard streams live for the process lifetime.
        var stdin = Console.OpenStandardInput();
        var stdout = Console.OpenStandardOutput();
        var traceListener = new TextWriterTraceListener(Console.Error);
#pragma warning restore CA2000
        Trace.Listeners.Add(traceListener);
        Trace.AutoFlush = true;

        // Diagnostics go to stderr only; stdout stays reserved for JSON-RPC framing (Spec 12 §7.3/§7.5).
        return McpEntryPoint.RunAsync(args, Console.IsInputRedirected, stdin, stdout, Console.Error);
    }
}
