using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Protocol;

namespace ChingSerials.App.Mcp.Http;

/// <summary>
/// Creates the ASP.NET Core host through <see cref="IMcpHttpHost"/> only when the opt-in HTTP
/// transport is enabled (ADR-0011 §2.7, Z2).
/// </summary>
public static class McpHttpHostFactory
{
    public static IMcpHttpHost Create(
        ISerialAgentService agentService,
        McpOperationCoordinator operationCoordinator,
        Func<McpOutputMode> outputModeProvider,
        McpResourceSubscriptionHub? subscriptionHub = null,
        Func<int>? defaultMaxReadBytesProvider = null,
        Action<string>? onConnectionClosed = null,
        IMcpAuditSink? auditSink = null) =>
        new McpHttpHost(
            agentService,
            operationCoordinator,
            outputModeProvider,
            subscriptionHub,
            defaultMaxReadBytesProvider,
            onConnectionClosed,
            auditSink);
}
