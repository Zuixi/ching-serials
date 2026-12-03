using System.Text.Json.Nodes;

namespace ChingSerials.Mcp.Protocol;

/// <summary>
/// Immutable, canonical view of the server's static MCP catalog (tools, resources, resource
/// templates and prompts) shared by the GUI host and the <c>stdio</c> relay. Each list item is the
/// complete JSON representation advertised by the corresponding <c>*/list</c> method, so local relay
/// answers are byte-for-byte identical to the host's.
/// </summary>
public sealed class McpCatalogSnapshot
{
    private readonly JsonNode[] _tools;
    private readonly JsonNode[] _resources;
    private readonly JsonNode[] _resourceTemplates;
    private readonly JsonNode[] _prompts;

    public McpCatalogSnapshot(
        string serverName,
        string serverVersion,
        string serverInstructions,
        IReadOnlyList<string> supportedProtocolVersions,
        IReadOnlyList<JsonNode>? tools = null,
        IReadOnlyList<JsonNode>? resources = null,
        IReadOnlyList<JsonNode>? resourceTemplates = null,
        IReadOnlyList<JsonNode>? prompts = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverName);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverVersion);
        ArgumentNullException.ThrowIfNull(serverInstructions);
        ArgumentNullException.ThrowIfNull(supportedProtocolVersions);

        ServerName = serverName;
        ServerVersion = serverVersion;
        ServerInstructions = serverInstructions;
        SupportedProtocolVersions = supportedProtocolVersions.ToArray();
        _tools = Clone(tools);
        _resources = Clone(resources);
        _resourceTemplates = Clone(resourceTemplates);
        _prompts = Clone(prompts);

        CatalogHash = McpCatalogHasher.ComputeHash(BuildCanonicalDocument());
    }

    public string ServerName { get; }

    public string ServerVersion { get; }

    public string ServerInstructions { get; }

    public IReadOnlyList<string> SupportedProtocolVersions { get; }

    public IReadOnlyList<JsonNode> Tools => _tools;

    public IReadOnlyList<JsonNode> Resources => _resources;

    public IReadOnlyList<JsonNode> ResourceTemplates => _resourceTemplates;

    public IReadOnlyList<JsonNode> Prompts => _prompts;

    /// <summary>Lowercase hex SHA-256 of the canonical catalog document.</summary>
    public string CatalogHash { get; }

    /// <summary>Returns the exact canonical JSON whose hash is <see cref="CatalogHash"/>.</summary>
    public string ToCanonicalJson() => McpCatalogHasher.Canonicalize(BuildCanonicalDocument());

    private JsonObject BuildCanonicalDocument() =>
        new()
        {
            ["serverName"] = ServerName,
            ["serverVersion"] = ServerVersion,
            ["serverInstructions"] = ServerInstructions,
            ["supportedProtocolVersions"] = new JsonArray(
                SupportedProtocolVersions.Select(static version => (JsonNode?)JsonValue.Create(version)).ToArray()),
            ["tools"] = new JsonArray(_tools.Select(static node => node.DeepClone()).ToArray()),
            ["resources"] = new JsonArray(_resources.Select(static node => node.DeepClone()).ToArray()),
            ["resourceTemplates"] = new JsonArray(_resourceTemplates.Select(static node => node.DeepClone()).ToArray()),
            ["prompts"] = new JsonArray(_prompts.Select(static node => node.DeepClone()).ToArray()),
        };

    private static JsonNode[] Clone(IReadOnlyList<JsonNode>? nodes) =>
        nodes is null
            ? []
            : nodes.Select(static node =>
            {
                ArgumentNullException.ThrowIfNull(node);
                return node.DeepClone();
            }).ToArray();
}
