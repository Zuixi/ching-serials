using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChingSerials.Mcp.Protocol;

/// <summary>
/// Deterministic canonical JSON serialization and SHA-256 hashing used by both the GUI host and
/// the <c>stdio</c> relay so they always agree on <c>io.chingserials/catalogHash</c> (Spec 12 §7.3).
/// Object properties are sorted by ordinal name; array order is preserved and significant.
/// </summary>
public static class McpCatalogHasher
{
    /// <summary>Serializes <paramref name="root"/> as compact canonical JSON.</summary>
    public static string Canonicalize(JsonNode? root)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(
            buffer,
            new JsonWriterOptions { Indented = false, SkipValidation = true }))
        {
            WriteCanonical(writer, root);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>Lowercase hex SHA-256 over the UTF-8 bytes of <see cref="Canonicalize"/>.</summary>
    public static string ComputeHash(JsonNode? root)
    {
        var canonical = Canonicalize(root);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonNode? node)
    {
        switch (node)
        {
            case null:
                writer.WriteNullValue();
                break;

            case JsonObject obj:
                writer.WriteStartObject();
                foreach (var property in obj.OrderBy(
                    static pair => pair.Key,
                    StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Key);
                    WriteCanonical(writer, property.Value);
                }

                writer.WriteEndObject();
                break;

            case JsonArray array:
                writer.WriteStartArray();
                foreach (var item in array)
                {
                    WriteCanonical(writer, item);
                }

                writer.WriteEndArray();
                break;

            default:
                // JsonValue: reuse the built-in writer for primitives (strings, numbers, booleans).
                node.WriteTo(writer);
                break;
        }
    }
}
