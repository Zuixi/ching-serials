using System.Text.Json;
using System.Text.Json.Nodes;
using ChingSerials.Core.Mcp;
using ModelContextProtocol.Protocol;

namespace ChingSerials.Mcp.Protocol;

/// <summary>
/// Builds <see cref="CallToolResult"/> instances for every MCP tool (Spec 12 §5.4). Output shape
/// depends only on <see cref="McpOutputMode"/> — never on the negotiated protocol version.
/// </summary>
public static class McpToolResultFactory
{
    /// <summary>Maximum length of the human-facing text in <see cref="McpOutputMode.ConciseText"/>.</summary>
    public const int ConciseTextMaxLength = 2_048;

    private static readonly JsonSerializerOptions _defaultSerializerOptions =
        new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Success result: always sets <c>structuredContent</c>. In <see cref="McpOutputMode.Full"/> the
    /// compact JSON of the same object is placed in <c>content[0].text</c>; in
    /// <see cref="McpOutputMode.ConciseText"/> the bounded English summary is used instead.
    /// </summary>
    public static CallToolResult CreateSuccess<T>(
        T structuredPayload,
        string conciseSummary,
        McpOutputMode outputMode,
        JsonSerializerOptions? serializerOptions = null)
    {
        ArgumentNullException.ThrowIfNull(conciseSummary);

        var options = serializerOptions ?? _defaultSerializerOptions;
        var structured = JsonSerializer.SerializeToElement(structuredPayload, options);
        var text = outputMode == McpOutputMode.ConciseText
            ? Truncate(conciseSummary, ConciseTextMaxLength)
            : structured.GetRawText();

        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = text }],
            StructuredContent = structured,
            IsError = false,
        };
    }

    /// <summary>
    /// Error result: <c>isError: true</c> with <c>{ error_code, message, conflict_source? }</c> plus
    /// any caller-supplied extra fields in both <c>structuredContent</c> and <c>content[0].text</c>.
    /// </summary>
    public static CallToolResult CreateError(
        string errorCode,
        string message,
        string? conflictSource = null,
        object? extraFields = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        ArgumentNullException.ThrowIfNull(message);

        var payload = new JsonObject
        {
            ["error_code"] = errorCode,
            ["message"] = message,
        };

        if (!string.IsNullOrEmpty(conflictSource))
        {
            payload["conflict_source"] = conflictSource;
        }

        if (extraFields is JsonObject extraObject)
        {
            foreach (var property in extraObject)
            {
                payload[property.Key] = property.Value?.DeepClone();
            }
        }
        else if (extraFields is not null)
        {
            var node = JsonSerializer.SerializeToNode(extraFields, _defaultSerializerOptions);
            if (node is JsonObject fields)
            {
                foreach (var property in fields)
                {
                    payload[property.Key] = property.Value?.DeepClone();
                }
            }
        }

        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = payload.ToJsonString() }],
            StructuredContent = JsonSerializer.SerializeToElement(payload),
            IsError = true,
        };
    }

    /// <summary>Projects an <see cref="AgentResult{T}"/> into a success or error tool result.</summary>
    public static CallToolResult FromAgentResult<T>(
        AgentResult<T> result,
        Func<T, string> conciseSummaryFactory,
        McpOutputMode outputMode,
        JsonSerializerOptions? serializerOptions = null)
    {
        ArgumentNullException.ThrowIfNull(conciseSummaryFactory);

        if (!result.Success)
        {
            return CreateError(
                result.ErrorCode,
                result.Message ?? result.ErrorCode,
                result.ConflictSource);
        }

        if (result.Value is null)
        {
            return CreateError(
                McpErrorCodes.StorageError,
                "The operation succeeded but returned no payload.");
        }

        var summary = conciseSummaryFactory(result.Value);
        return CreateSuccess(result.Value, summary, outputMode, serializerOptions);
    }

    private static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return value;
        }

        var prefixLength = Math.Max(0, maxLength - 3);
        return string.Concat(value.AsSpan(0, prefixLength), "...");
    }
}
