using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;

namespace ChingSerials.Mcp.Protocol;

/// <summary>
/// Canonical JSON settings for every agent-facing wire payload: tool <c>inputSchema</c>,
/// <c>structuredContent</c>, <c>outputSchema</c>, resource documents and error payloads. Field names
/// are <c>snake_case</c> and enums are lower-case <c>snake_case</c> strings (Spec 12 §6.2-§6.5).
/// </summary>
public static class McpProtocolJson
{
    /// <summary>Shared, read-only serializer options for agent-facing payloads.</summary>
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    /// <summary>Builds a JSON Schema (2020-12) for <paramref name="type"/> using <see cref="Options"/>.</summary>
    public static JsonElement CreateSchema(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return AIJsonUtilities.CreateJsonSchema(type, serializerOptions: Options);
    }

    /// <summary>Serializes <paramref name="value"/> with <see cref="Options"/>.</summary>
    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DictionaryKeyPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        };

        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower));
        options.MakeReadOnly();
        return options;
    }
}
