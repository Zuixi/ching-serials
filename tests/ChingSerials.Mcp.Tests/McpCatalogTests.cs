using System.Text.Json;
using System.Text.Json.Nodes;
using ChingSerials.Mcp.Protocol;
using ChingSerials.Mcp.Tests.Support;
using Xunit;

namespace ChingSerials.Mcp.Tests;

public sealed class McpCatalogTests
{
    private static readonly string[] _expectedToolOrder =
    [
        "serial_discover",
        "serial_connection",
        "serial_read",
        "serial_send",
        "serial_run_sequence",
        "serial_waveform_summary",
        "serial_control_pins",
        "serial_log",
    ];

    [Fact]
    public void Tools_AreInDeterministicOrder_WithExactAnnotations()
    {
        Assert.Equal(_expectedToolOrder, McpCatalog.Tools.Select(static tool => tool.Name));

        var annotations = McpCatalog.Tools.ToDictionary(
            static tool => tool.Name,
            static tool => (
                tool.Annotations?.ReadOnlyHint,
                tool.Annotations?.DestructiveHint,
                tool.Annotations?.IdempotentHint,
                tool.Annotations?.OpenWorldHint),
            StringComparer.Ordinal);

        AssertAnnotations(annotations["serial_discover"], true, false, true, false);
        AssertAnnotations(annotations["serial_connection"], false, true, false, true);
        AssertAnnotations(annotations["serial_read"], true, false, true, false);
        AssertAnnotations(annotations["serial_send"], false, true, false, true);
        AssertAnnotations(annotations["serial_run_sequence"], false, true, false, true);
        AssertAnnotations(annotations["serial_waveform_summary"], true, false, true, false);
        AssertAnnotations(annotations["serial_control_pins"], false, true, false, true);
        AssertAnnotations(annotations["serial_log"], false, false, false, false);
    }

    [Fact]
    public void EveryTool_AdvertisesAnObjectOutputSchema()
    {
        foreach (var tool in McpCatalog.Tools)
        {
            Assert.NotNull(tool.OutputSchema);
            var schema = tool.OutputSchema!.Value;
            Assert.Equal("object", schema.GetProperty("type").GetString());
            Assert.True(schema.TryGetProperty("properties", out _));

            Assert.Equal("object", tool.InputSchema.GetProperty("type").GetString());
        }
    }

    [Fact]
    public void InputSchemas_ExposeSpecBoundsAndSnakeCaseNames()
    {
        var tools = McpCatalog.Tools.ToDictionary(static tool => tool.Name, static tool => tool, StringComparer.Ordinal);

        var connection = tools["serial_connection"].InputSchema;
        AssertBound(connection, "wait_for_port_ms", minimum: 0, maximum: 30_000);
        Assert.True(connection.GetProperty("properties").TryGetProperty("tab_id", out _));

        var read = tools["serial_read"].InputSchema;
        AssertBound(read, "max_frames", minimum: 1, maximum: 1_000);
        AssertBound(read, "max_bytes", minimum: 256, maximum: 65_536);
        AssertBound(read, "wait_timeout_ms", minimum: 0, maximum: 30_000);
        AssertBound(read, "settle_idle_ms", minimum: 0, maximum: 10_000);
        AssertMaxLength(read, "wait_pattern", 512);
        AssertMaxLength(read, "filter_regex", 512);
        Assert.DoesNotContain("tabId", read.GetRawText(), StringComparison.Ordinal);

        var sendProperties = tools["serial_send"].InputSchema.GetProperty("properties");
        var expectTimeout = sendProperties.GetProperty("expect").GetProperty("properties").GetProperty("timeout_ms");
        Assert.Equal(50, expectTimeout.GetProperty("minimum").GetInt32());
        Assert.Equal(30_000, expectTimeout.GetProperty("maximum").GetInt32());

        var runSequence = tools["serial_run_sequence"].InputSchema;
        AssertBound(runSequence, "loop_count", minimum: 0, maximum: 100);
        AssertBound(runSequence, "loop_interval_ms", minimum: 0, maximum: 60_000);
        AssertBound(runSequence, "total_timeout_ms", minimum: 500, maximum: 55_000);
        var stepProperties = GetStepSchema(runSequence);
        AssertBound(stepProperties, "delay_after_ms", minimum: 0, maximum: 60_000);
        AssertBound(stepProperties, "max_retries", minimum: 0, maximum: 10);
        AssertBound(stepProperties, "retry_delay_ms", minimum: 0, maximum: 10_000);

        var waveform = tools["serial_waveform_summary"].InputSchema;
        AssertBound(waveform, "window_samples", minimum: 1, maximum: 5_000);
        AssertBound(waveform, "max_points", minimum: 0, maximum: 100);

        var pins = tools["serial_control_pins"].InputSchema;
        AssertBound(pins, "pulse_ms", minimum: 10, maximum: 2_000);
        AssertBound(pins, "break_ms", minimum: 10, maximum: 2_000);

        var log = tools["serial_log"].InputSchema;
        var logProperties = log.GetProperty("properties");
        Assert.Equal(1, logProperties.GetProperty("text").GetProperty("minLength").GetInt32());
        Assert.Equal(200, logProperties.GetProperty("text").GetProperty("maxLength").GetInt32());
        Assert.Equal(128, logProperties.GetProperty("file_name").GetProperty("maxLength").GetInt32());
        AssertBound(log, "max_mb", minimum: 1, maximum: 1_024);
        AssertBound(log, "max_duration_s", minimum: 10, maximum: 86_400);
    }

    [Fact]
    public void StaticResourcesTemplatesAndPrompts_AreExactAndOrdered()
    {
        Assert.Equal(
            [McpCatalog.PortsUri, McpCatalog.SessionsUri],
            McpCatalog.Resources.Select(static resource => resource.Uri));
        Assert.All(McpCatalog.Resources, static resource => Assert.Equal("application/json", resource.MimeType));

        var template = Assert.Single(McpCatalog.ResourceTemplates);
        Assert.Equal(McpCatalog.RecentUriTemplate, template.UriTemplate);
        Assert.Equal("application/json", template.MimeType);

        Assert.Equal(
            [McpCatalog.DiagnoseBootLogPrompt, McpCatalog.AnalyzeHexProtocolPrompt],
            McpCatalog.Prompts.Select(static prompt => prompt.Name));
        Assert.All(McpCatalog.Prompts, static prompt => Assert.Equal("tab_id", prompt.Arguments![0].Name));
        Assert.True(McpCatalog.Prompts[0].Arguments![0].Required);
    }

    [Fact]
    public void DefaultSnapshot_HasStableHashAndInstructions()
    {
        Assert.Equal(64, McpCatalog.Default.CatalogHash.Length);
        Assert.Equal(McpCatalog.Default.CatalogHash, McpCatalog.Default.CatalogHash);
        Assert.Equal(
            McpCatalog.Default.CatalogHash,
            McpCatalogHasher.ComputeHash(JsonNode.Parse(McpCatalog.Default.ToCanonicalJson())));
        Assert.Equal(McpCatalog.ServerName, McpCatalog.Default.ServerName);
        Assert.Equal(McpCatalog.ServerVersion, McpCatalog.Default.ServerVersion);
        Assert.Contains("device_untrusted", McpCatalog.Default.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("release_for_flash", McpCatalog.Default.ServerInstructions, StringComparison.Ordinal);

        Assert.Equal(
            ["2024-11-05", "2025-03-26", "2025-06-18", "2025-11-25", "2026-07-28"],
            McpCatalog.SupportedProtocolVersions);
    }

    [Fact]
    public async Task LiveListAnswers_MatchTheStaticCatalogByteForByte()
    {
        await using var harness = await McpServerHarness.StartAsync();

        var tools = await harness.RequestAsync(2, "tools/list");
        AssertCanonicalEqual(McpCatalog.Default.Tools, tools["result"]!["tools"]!.AsArray());

        var resources = await harness.RequestAsync(3, "resources/list");
        AssertCanonicalEqual(McpCatalog.Default.Resources, resources["result"]!["resources"]!.AsArray());

        var templates = await harness.RequestAsync(4, "resources/templates/list");
        AssertCanonicalEqual(
            McpCatalog.Default.ResourceTemplates,
            templates["result"]!["resourceTemplates"]!.AsArray());

        var prompts = await harness.RequestAsync(5, "prompts/list");
        AssertCanonicalEqual(McpCatalog.Default.Prompts, prompts["result"]!["prompts"]!.AsArray());
    }

    [Fact]
    public async Task InitializeResult_AdvertisesTheCatalogHash()
    {
        await using var harness = await McpServerHarness.StartAsync();

        var hash = harness.InitializeResponse!["result"]!["_meta"]![McpCatalog.CatalogHashMetaKey]!.GetValue<string>();
        Assert.Equal(McpCatalog.Default.CatalogHash, hash);
        Assert.Equal(McpCatalog.ServerName, harness.InitializeResponse!["result"]!["serverInfo"]!["name"]!.GetValue<string>());
        Assert.Equal(
            McpCatalog.ServerInstructions,
            harness.InitializeResponse!["result"]!["instructions"]!.GetValue<string>());
    }

    private static void AssertAnnotations(
        (bool? ReadOnly, bool? Destructive, bool? Idempotent, bool? OpenWorld) actual,
        bool readOnly,
        bool destructive,
        bool idempotent,
        bool openWorld)
    {
        Assert.Equal(readOnly, actual.ReadOnly);
        Assert.Equal(destructive, actual.Destructive);
        Assert.Equal(idempotent, actual.Idempotent);
        Assert.Equal(openWorld, actual.OpenWorld);
    }

    private static void AssertBound(JsonElement schema, string property, int minimum, int maximum)
    {
        var node = schema.GetProperty("properties").GetProperty(property);
        Assert.Equal(minimum, node.GetProperty("minimum").GetInt32());
        Assert.Equal(maximum, node.GetProperty("maximum").GetInt32());
    }

    private static void AssertBound(JsonObject properties, string property, int minimum, int maximum)
    {
        var node = properties[property]!.AsObject();
        Assert.Equal(minimum, node["minimum"]!.GetValue<int>());
        Assert.Equal(maximum, node["maximum"]!.GetValue<int>());
    }

    private static void AssertMaxLength(JsonElement schema, string property, int maxLength) =>
        Assert.Equal(
            maxLength,
            schema.GetProperty("properties").GetProperty(property).GetProperty("maxLength").GetInt32());

    private static JsonObject GetStepSchema(JsonElement runSequence)
    {
        var steps = runSequence.GetProperty("properties").GetProperty("steps");
        var items = steps.GetProperty("items");
        var properties = items.GetProperty("properties");
        return JsonNode.Parse(properties.GetRawText())!.AsObject();
    }

    private static void AssertCanonicalEqual(IEnumerable<JsonNode> expected, JsonNode actual) =>
        Assert.Equal(
            McpCatalogHasher.Canonicalize(new JsonArray([.. expected.Select(static node => node.DeepClone())])),
            McpCatalogHasher.Canonicalize(actual));
}
