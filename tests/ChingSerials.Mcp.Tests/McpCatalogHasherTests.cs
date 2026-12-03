using System.Text.Json.Nodes;
using ChingSerials.Mcp.Protocol;
using ChingSerials.Mcp.Tests.Support;
using Xunit;

namespace ChingSerials.Mcp.Tests;

public sealed class McpCatalogHasherTests
{
    [Fact]
    public void CatalogHash_IsLowercaseSha256Hex()
    {
        var catalog = TestCatalog.Create();

        Assert.Equal(64, catalog.CatalogHash.Length);
        Assert.All(catalog.CatalogHash, character => Assert.True(Uri.IsHexDigit(character)));
        Assert.Equal(catalog.CatalogHash.ToLowerInvariant(), catalog.CatalogHash);
    }

    [Fact]
    public void CatalogHash_IsDeterministicAcrossInstances()
    {
        var first = TestCatalog.Create();
        var second = TestCatalog.Create();

        Assert.Equal(first.CatalogHash, second.CatalogHash);
        Assert.Equal(first.ToCanonicalJson(), second.ToCanonicalJson());
    }

    [Fact]
    public void CatalogHash_IsSensitiveToListOrder()
    {
        var original = TestCatalog.Create();
        var reversed = TestCatalog.Create(TestCatalog.CreateTools().Reverse().ToArray());

        Assert.NotEqual(original.CatalogHash, reversed.CatalogHash);
    }

    [Fact]
    public void CatalogHash_IgnoresObjectPropertyOrder()
    {
        var firstTool = JsonNode.Parse(
            """{ "name": "serial_discover", "description": "d", "inputSchema": { "type": "object" } }""")!;
        var reorderedTool = JsonNode.Parse(
            """{ "inputSchema": { "type": "object" }, "description": "d", "name": "serial_discover" }""")!;

        var first = TestCatalog.Create([firstTool]);
        var reordered = TestCatalog.Create([reorderedTool]);

        Assert.Equal(first.CatalogHash, reordered.CatalogHash);
    }

    [Fact]
    public void Canonicalize_SortsObjectKeysOrdinal()
    {
        var node = JsonNode.Parse("""{ "b": 1, "a": { "z": 2, "y": 3 } }""");

        var canonical = McpCatalogHasher.Canonicalize(node);

        Assert.Equal("""{"a":{"y":3,"z":2},"b":1}""", canonical);
    }

    [Fact]
    public void CatalogSnapshot_ClonesInputNodes()
    {
        var tools = TestCatalog.CreateTools();
        var catalog = TestCatalog.Create(tools);

        tools[0]!["name"] = "mutated";

        Assert.Equal("serial_discover", catalog.Tools[0]["name"]!.GetValue<string>());
    }
}
