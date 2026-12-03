using System.Text.Json.Nodes;
using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Protocol;
using ChingSerials.Mcp.Tests.Support;
using Xunit;

namespace ChingSerials.Mcp.Tests;

public sealed class McpPromptTests
{
    private static readonly string _tabId = FakeSerialAgentService.DefaultTabId.ToString();

    [Fact]
    public async Task GetPrompt_DiagnoseBootLog_ForwardsMcuHint()
    {
        var agent = new FakeSerialAgentService
        {
            PromptResult = AgentResult<McpPromptPayload>.Ok(
                new McpPromptPayload(
                    McpCatalog.DiagnoseBootLogPrompt,
                    "Diagnose a boot log.",
                    [
                        new McpPromptMessage("user", "First user line."),
                        new McpPromptMessage("assistant", "First assistant line."),
                    ])),
        };

        await using var harness = await McpServerHarness.StartAsync(agent);

        var response = await harness.RequestAsync(
            2,
            "prompts/get",
            new JsonObject
            {
                ["name"] = McpCatalog.DiagnoseBootLogPrompt,
                ["arguments"] = new JsonObject
                {
                    ["tab_id"] = _tabId,
                    ["mcu_hint"] = "esp32-s3",
                },
            });

        Assert.Null(response["error"]);
        var result = response["result"]!.AsObject();
        Assert.Equal("Diagnose a boot log.", result["description"]!.GetValue<string>());

        var messages = result["messages"]!.AsArray();
        Assert.Equal(2, messages.Count);
        Assert.Equal("user", messages[0]!["role"]!.GetValue<string>());
        Assert.Equal("text", messages[0]!["content"]!["type"]!.GetValue<string>());
        Assert.Equal("First user line.", messages[0]!["content"]!["text"]!.GetValue<string>());
        Assert.Equal("assistant", messages[1]!["role"]!.GetValue<string>());

        Assert.Equal(McpCatalog.DiagnoseBootLogPrompt, agent.LastPromptName);
        Assert.Equal(FakeSerialAgentService.DefaultTabId, agent.LastPromptTabId);
        Assert.Equal("esp32-s3", agent.LastPromptHint);
    }

    [Fact]
    public async Task GetPrompt_AnalyzeHexProtocol_ForwardsProtocolHint()
    {
        var agent = new FakeSerialAgentService
        {
            PromptResult = AgentResult<McpPromptPayload>.Ok(
                new McpPromptPayload(
                    McpCatalog.AnalyzeHexProtocolPrompt,
                    "Analyze a hex protocol.",
                    [new McpPromptMessage("user", "Analyze.")])),
        };

        await using var harness = await McpServerHarness.StartAsync(agent);

        var response = await harness.RequestAsync(
            2,
            "prompts/get",
            new JsonObject
            {
                ["name"] = McpCatalog.AnalyzeHexProtocolPrompt,
                ["arguments"] = new JsonObject
                {
                    ["tab_id"] = _tabId,
                    ["protocol_hint"] = "modbus-rtu",
                },
            });

        Assert.Null(response["error"]);
        Assert.Equal("modbus-rtu", agent.LastPromptHint);
        Assert.Equal(McpCatalog.AnalyzeHexProtocolPrompt, agent.LastPromptName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-guid")]
    public async Task GetPrompt_MissingOrInvalidTabId_IsInvalidParams(string? tabId)
    {
        await using var harness = await McpServerHarness.StartAsync();

        var arguments = new JsonObject();
        if (tabId is not null)
        {
            arguments["tab_id"] = tabId;
        }

        var response = await harness.RequestAsync(
            2,
            "prompts/get",
            new JsonObject
            {
                ["name"] = McpCatalog.DiagnoseBootLogPrompt,
                ["arguments"] = arguments,
            });

        Assert.Equal(-32602, response["error"]!["code"]!.GetValue<int>());
        Assert.Contains("tab_id", response["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetPrompt_UnknownName_IsInvalidParams()
    {
        await using var harness = await McpServerHarness.StartAsync();

        var response = await harness.RequestAsync(
            2,
            "prompts/get",
            new JsonObject
            {
                ["name"] = "not_a_prompt",
                ["arguments"] = new JsonObject { ["tab_id"] = _tabId },
            });

        Assert.Equal(-32602, response["error"]!["code"]!.GetValue<int>());
        Assert.Contains("Unknown prompt", response["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetPrompt_PolicyFailure_IsInternalError()
    {
        var agent = new FakeSerialAgentService
        {
            PromptResult = AgentResult<McpPromptPayload>.Fail(
                McpErrorCodes.ReadDisabled,
                "Read access is disabled."),
        };

        await using var harness = await McpServerHarness.StartAsync(agent);

        var response = await harness.RequestAsync(
            2,
            "prompts/get",
            new JsonObject
            {
                ["name"] = McpCatalog.DiagnoseBootLogPrompt,
                ["arguments"] = new JsonObject { ["tab_id"] = _tabId },
            });

        Assert.Equal(-32603, response["error"]!["code"]!.GetValue<int>());
        Assert.Contains("READ_DISABLED", response["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PromptsList_ExposesTheTwoPromptsWithTabIdArgument()
    {
        await using var harness = await McpServerHarness.StartAsync();

        var response = await harness.RequestAsync(2, "prompts/list");
        var prompts = response["result"]!["prompts"]!.AsArray();

        Assert.Equal(2, prompts.Count);
        Assert.Equal(
            [McpCatalog.DiagnoseBootLogPrompt, McpCatalog.AnalyzeHexProtocolPrompt],
            prompts.Select(static prompt => prompt!["name"]!.GetValue<string>()));
        Assert.All(
            prompts,
            static prompt => Assert.Equal("tab_id", prompt!["arguments"]!.AsArray()[0]!["name"]!.GetValue<string>()));
    }
}
