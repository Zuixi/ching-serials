using System.Text.Json;
using System.Text.Json.Nodes;
using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Protocol;
using ModelContextProtocol.Protocol;
using Xunit;

namespace ChingSerials.Mcp.Tests;

public sealed class McpToolResultFactoryTests
{
    private sealed record Payload(int Count, string Name);

    [Fact]
    public void CreateSuccess_Full_EmitsStructuredContentAndCompactJsonText()
    {
        var result = McpToolResultFactory.CreateSuccess(
            new Payload(3, "alpha"),
            "3 frames named alpha",
            McpOutputMode.Full);

        Assert.False(result.IsError ?? false);
        Assert.NotNull(result.StructuredContent);

        var structured = result.StructuredContent!.Value;
        Assert.Equal(JsonValueKind.Object, structured.ValueKind);
        Assert.Equal(3, structured.GetProperty("count").GetInt32());
        Assert.Equal("alpha", structured.GetProperty("name").GetString());

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        var parsed = JsonNode.Parse(text)!.AsObject();
        Assert.Equal(3, parsed["count"]!.GetValue<int>());
        Assert.Equal("alpha", parsed["name"]!.GetValue<string>());
    }

    [Fact]
    public void CreateSuccess_ConciseText_TruncatesSummaryTo2048Characters()
    {
        var longSummary = new string('x', 5_000);

        var result = McpToolResultFactory.CreateSuccess(
            new Payload(1, "alpha"),
            longSummary,
            McpOutputMode.ConciseText);

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.True(text.Length <= McpToolResultFactory.ConciseTextMaxLength);
        Assert.Equal(McpToolResultFactory.ConciseTextMaxLength, text.Length);
        Assert.EndsWith("...", text, StringComparison.Ordinal);

        // Structured content is never truncated.
        Assert.Equal(
            "alpha",
            result.StructuredContent!.Value.GetProperty("name").GetString());
    }

    [Fact]
    public void CreateSuccess_ConciseText_KeepsShortSummaryUnchanged()
    {
        var result = McpToolResultFactory.CreateSuccess(
            new Payload(1, "alpha"),
            "one frame",
            McpOutputMode.ConciseText);

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal("one frame", text);
    }

    [Fact]
    public void CreateError_SetsIsErrorAndConflictSourceInBothChannels()
    {
        var result = McpToolResultFactory.CreateError(
            McpErrorCodes.TabBusy,
            "A user sequence is running.",
            conflictSource: "user_sequence",
            extraFields: new { tx_sequence_id = 42, bytes_sent = 7 });

        Assert.True(result.IsError);

        var structured = result.StructuredContent!.Value;
        Assert.Equal(McpErrorCodes.TabBusy, structured.GetProperty("error_code").GetString());
        Assert.Equal("A user sequence is running.", structured.GetProperty("message").GetString());
        Assert.Equal("user_sequence", structured.GetProperty("conflict_source").GetString());
        Assert.Equal(42, structured.GetProperty("tx_sequence_id").GetInt32());
        Assert.Equal(7, structured.GetProperty("bytes_sent").GetInt32());

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        var parsed = JsonNode.Parse(text)!.AsObject();
        Assert.Equal(McpErrorCodes.TabBusy, parsed["error_code"]!.GetValue<string>());
        Assert.Equal("user_sequence", parsed["conflict_source"]!.GetValue<string>());
    }

    [Fact]
    public void FromAgentResult_ProjectsSuccessAndFailure()
    {
        var success = McpToolResultFactory.FromAgentResult(
            AgentResult<int>.Ok(5),
            value => $"{value} frames",
            McpOutputMode.ConciseText);

        Assert.False(success.IsError ?? false);
        Assert.Equal("5 frames", Assert.IsType<TextContentBlock>(Assert.Single(success.Content)).Text);

        var failure = McpToolResultFactory.FromAgentResult(
            AgentResult<int>.Fail(McpErrorCodes.PortBusy, "COM5 is busy.", "user_sequence"),
            value => $"{value} frames",
            McpOutputMode.Full);

        Assert.True(failure.IsError);
        Assert.Equal(
            McpErrorCodes.PortBusy,
            failure.StructuredContent!.Value.GetProperty("error_code").GetString());
    }

    [Fact]
    public void OutputProjection_IsKeyedOnlyOnOutputMode_NotProtocolEra()
    {
        // The factory has no protocol-version input at all: identical inputs produce identical
        // results regardless of which era a host negotiates.
        var first = McpToolResultFactory.CreateSuccess(new Payload(2, "beta"), "summary", McpOutputMode.Full);
        var second = McpToolResultFactory.CreateSuccess(new Payload(2, "beta"), "summary", McpOutputMode.Full);

        Assert.Equal(
            Assert.IsType<TextContentBlock>(Assert.Single(first.Content)).Text,
            Assert.IsType<TextContentBlock>(Assert.Single(second.Content)).Text);
    }
}
