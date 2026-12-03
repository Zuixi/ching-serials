namespace ChingSerials.Mcp;

internal static class Program
{
    public static Task<int> Main(string[] args)
    {
#pragma warning disable CA2000 // Console standard streams live for the process lifetime.
        var stdin = Console.OpenStandardInput();
        var stdout = Console.OpenStandardOutput();
#pragma warning restore CA2000
        return McpEntryPoint.RunAsync(args, Console.IsInputRedirected, stdin, stdout, Console.Error);
    }
}
