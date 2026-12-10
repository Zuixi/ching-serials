using System.Net;
using System.Net.Sockets;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace ChingSerials.App.Blocks.Settings;

/// <summary>
/// Pure, deterministic helpers that render copy-paste MCP client configuration snippets and rank
/// candidate LAN addresses. Shapes are intentionally distinct per client: Claude Code / Cursor use
/// top-level <c>mcpServers</c>, VS Code uses top-level <c>servers</c> (Spec 12 §8). No I/O,
/// localization, or UI types live here.
/// </summary>
public static class McpConfigTemplateBuilder
{
    public const string ServerName = "ching-serials";

    public const string MaskedTokenPlaceholder = "<bearer-token>";

    public const string LoopbackHost = "127.0.0.1";

    public const string LanHostPlaceholder = "<lan-ip>";

    private static readonly string[] _virtualAdapterTokens =
    [
        "hyper-v",
        "vethernet",
        "wsl",
        "docker",
        "vmware",
        "virtualbox",
        "vbox",
        "virtual",
        "loopback",
        "npcap",
    ];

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

    public static string BuildHttpConfig(int port, string? bearerToken) =>
        BuildHttpConfig(port, bearerToken, LoopbackHost);

    public static string BuildHttpConfig(int port, string? bearerToken, string? host)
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
                    ["url"] = BuildHttpUrl(port, host),
                    ["headers"] = new Dictionary<string, string>
                    {
                        ["Authorization"] = $"Bearer {tokenValue}",
                    },
                },
            },
        });
    }

    public static string BuildHttpUrl(int port) => BuildHttpUrl(port, LoopbackHost);

    public static string BuildHttpUrl(int port, string? host)
    {
        var normalized = NormalizeHost(host);
        return $"http://{normalized}:{port}/mcp";
    }

    /// <summary>
    /// Selects the best non-loopback IPv4 address from pre-enumerated candidates, preferring
    /// physical interfaces with a default IPv4 gateway and RFC1918 / CGNAT (Tailscale) ranges over
    /// virtual switches (Hyper-V / WSL / Docker) and other addresses.
    /// </summary>
    public static string? SelectPreferredLanAddress(IReadOnlyList<LanInterfaceCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        string? bestAddress = null;
        var bestAdapterTier = int.MaxValue;
        var bestAddressTier = int.MaxValue;

        foreach (var candidate in candidates)
        {
            var address = candidate.Address;
            if (address is null
                || address.AddressFamily != AddressFamily.InterNetwork
                || IPAddress.IsLoopback(address)
                || address.Equals(IPAddress.Any))
            {
                continue;
            }

            var bytes = address.GetAddressBytes();
            if (bytes[0] == 169 && bytes[1] == 254)
            {
                // Skip APIPA link-local addresses.
                continue;
            }

            var adapterTier = (candidate.IsVirtualAdapter, candidate.HasIpv4Gateway) switch
            {
                (false, true) => 0,
                (false, false) => 1,
                (true, true) => 2,
                (true, false) => 3,
            };

            var addressTier = IsPrivateIpv4(bytes)
                ? 0
                : IsCgnatIpv4(bytes)
                    ? 1
                    : 2;

            if (adapterTier < bestAdapterTier
                || (adapterTier == bestAdapterTier && addressTier < bestAddressTier))
            {
                bestAdapterTier = adapterTier;
                bestAddressTier = addressTier;
                bestAddress = address.ToString();
            }
        }

        return bestAddress;
    }

    internal static bool IsVirtualAdapterName(string? name, string? description)
    {
        foreach (var token in _virtualAdapterTokens)
        {
            if ((!string.IsNullOrEmpty(name) && name.Contains(token, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(description) && description.Contains(token, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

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

    private static string NormalizeHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return LoopbackHost;
        }

        var trimmed = host.Trim();
        if (string.Equals(trimmed, LanHostPlaceholder, StringComparison.Ordinal))
        {
            return LanHostPlaceholder;
        }

        if (IPAddress.TryParse(trimmed, out var ip))
        {
            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                var unbracketed = trimmed.Trim('[', ']');
                var zoneIdx = unbracketed.IndexOf('%');
                if (zoneIdx >= 0
                    && !unbracketed.AsSpan(zoneIdx).StartsWith("%25", StringComparison.Ordinal))
                {
                    unbracketed = string.Concat(unbracketed.AsSpan(0, zoneIdx), "%25", unbracketed.AsSpan(zoneIdx + 1));
                }

                return $"[{unbracketed}]";
            }

            return trimmed;
        }

        return Uri.CheckHostName(trimmed) != UriHostNameType.Unknown
            ? trimmed
            : LoopbackHost;
    }

    private static bool IsPrivateIpv4(byte[] bytes) =>
        bytes[0] == 10
        || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
        || (bytes[0] == 192 && bytes[1] == 168);

    private static bool IsCgnatIpv4(byte[] bytes) =>
        bytes[0] == 100 && bytes[1] is >= 64 and <= 127;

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
