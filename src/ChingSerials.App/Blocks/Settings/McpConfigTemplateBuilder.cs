using System.Text.Encodings.Web;
using System.Text.Json;

namespace ChingSerials.App.Blocks.Settings;

/// <summary>
/// Pure helpers that render copy-paste MCP client configuration snippets. Shapes are intentionally
/// distinct per client: Claude Code / Cursor use top-level <c>mcpServers</c>, VS Code uses
/// top-level <c>servers</c> (Spec 12 §8). No localization or UI types here so it stays unit-testable.
/// </summary>
public static class McpConfigTemplateBuilder
{
    public const string ServerName = "ching-serials";

    public const string MaskedTokenPlaceholder = "<bearer-token>";

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string BuildClaudeCodeCommand(string exePath) =>
        $"claude mcp add {ServerName} -- \"{exePath}\"";

    public static string BuildCursorConfig(string exePath) =>
        Serialize(new Dictionary<string, object>
        {
            ["mcpServers"] = StdioServer(exePath),
        });

    public static string BuildVsCodeConfig(string exePath) =>
        Serialize(new Dictionary<string, object>
        {
            // VS Code uses "servers" at the top level; never "mcpServers".
            ["servers"] = new Dictionary<string, object>
            {
                [ServerName] = new Dictionary<string, object>
                {
                    ["type"] = "stdio",
                    ["command"] = exePath,
                },
            },
        });

    public static string BuildGenericStdioConfig(string exePath) =>
        Serialize(new Dictionary<string, object>
        {
            ["mcpServers"] = StdioServer(exePath),
        });

    public static string BuildWsl2Config(string exePath) =>
        Serialize(new Dictionary<string, object>
        {
            ["mcpServers"] = StdioServer(ToWslPath(exePath)),
        });

    public static string BuildHttpConfig(int port, string? bearerToken)
    {
        var tokenValue = string.IsNullOrWhiteSpace(bearerToken)
            ? MaskedTokenPlaceholder
            : bearerToken;
        return Serialize(new Dictionary<string, object>
        {
            ["mcpServers"] = new Dictionary<string, object>
            {
                [ServerName] = new Dictionary<string, object>
                {
                    ["type"] = "http",
                    ["url"] = BuildHttpUrl(port),
                    ["headers"] = new Dictionary<string, string>
                    {
                        ["Authorization"] = $"Bearer {tokenValue}",
                    },
                },
            },
        });
    }

    public static string BuildHttpUrl(int port) => $"http://127.0.0.1:{port}/mcp";

    /// <summary>
    /// Masks a bearer token for on-screen templates. Revealing the real token requires an explicit
    /// user action so a shared screen or screenshot cannot leak it.
    /// </summary>
    public static string MaskToken(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return MaskedTokenPlaceholder;
        }

        var tail = token.Length > 4 ? token[^4..] : token;
        return $"••••••••{tail}";
    }

    public static string BuildSshReverseTunnelCommand(int port) =>
        $"ssh -N -R 127.0.0.1:{port}:127.0.0.1:{port} <user>@<server>";

    /// <summary>Maps <c>C:\Program Files\App\x.exe</c> to <c>/mnt/c/Program Files/App/x.exe</c>.</summary>
    public static string ToWslPath(string windowsPath)
    {
        if (string.IsNullOrWhiteSpace(windowsPath))
        {
            return windowsPath;
        }

        var normalized = windowsPath.Replace('\\', '/');
        if (normalized.Length >= 2 && normalized[1] == ':')
        {
            var drive = char.ToLowerInvariant(normalized[0]);
            var remainder = normalized.Length > 2 ? normalized[2..].TrimStart('/') : string.Empty;
            return string.IsNullOrEmpty(remainder) ? $"/mnt/{drive}" : $"/mnt/{drive}/{remainder}";
        }

        return normalized;
    }

    private static Dictionary<string, object> StdioServer(string command) =>
        new()
        {
            [ServerName] = new Dictionary<string, object>
            {
                ["command"] = command,
            },
        };

    private static string Serialize(Dictionary<string, object> value) =>
        JsonSerializer.Serialize(value, _jsonOptions);
}
