using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Protocol;
using Microsoft.Extensions.Logging;

namespace ChingSerials.App.Mcp.Http;

/// <summary>
/// Redacted <see cref="ILoggerProvider"/> for <see cref="McpHttpHost"/>. Keeps Warning/Error
/// diagnostics visible in <see cref="Trace"/> (with bearer tokens scrubbed) and records redacted
/// <c>UNHANDLED:&lt;ExceptionType&gt;</c> entries in <see cref="IMcpAuditSink"/> whenever the MCP
/// SDK catches an unhandled exception while invoking a tool, prompt, or resource.
/// </summary>
internal sealed partial class McpHttpDiagnosticLoggerProvider : ILoggerProvider
{
    private const string ToolCallErrorEventName = "ToolCallError";
    private const string GetPromptErrorEventName = "GetPromptError";
    private const string ReadResourceErrorEventName = "ReadResourceError";
    private const string SessionsUriPrefix = "serial://sessions/";
    private const string RecentUriSuffix = "/recent";

    private static readonly HashSet<string> _knownToolNames =
        new(McpCatalog.Tools.Select(static tool => tool.Name), StringComparer.Ordinal);

    private static readonly HashSet<string> _knownPromptNames =
        new(McpCatalog.Prompts.Select(static prompt => prompt.Name), StringComparer.Ordinal);

    private readonly IMcpAuditSink? _auditSink;
    private readonly Func<string> _connectionIdProvider;

    public McpHttpDiagnosticLoggerProvider(
        IMcpAuditSink? auditSink,
        Func<string> connectionIdProvider)
    {
        ArgumentNullException.ThrowIfNull(connectionIdProvider);

        _auditSink = auditSink;
        _connectionIdProvider = connectionIdProvider;
    }

    public ILogger CreateLogger(string categoryName) =>
        new DiagnosticLogger(categoryName, _auditSink, _connectionIdProvider);

    public void Dispose()
    {
    }

    [GeneratedRegex(@"Bearer\s+\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BearerTokenPattern();

    private static string RedactBearer(string? value) =>
        string.IsNullOrEmpty(value)
            ? string.Empty
            : BearerTokenPattern().Replace(value, "Bearer [REDACTED]");

    private static bool TryResolveAuditOperationName<TState>(
        string? eventName,
        TState state,
        out string operationName)
    {
        operationName = string.Empty;

        if (string.Equals(eventName, ToolCallErrorEventName, StringComparison.Ordinal))
        {
            var rawTool = TryGetStructuredValue(state, "ToolName");
            operationName = rawTool is not null && _knownToolNames.Contains(rawTool)
                ? rawTool
                : "tool:unknown";
            return true;
        }

        if (string.Equals(eventName, GetPromptErrorEventName, StringComparison.Ordinal))
        {
            var rawPrompt = TryGetStructuredValue(state, "PromptName");
            operationName = rawPrompt is not null && _knownPromptNames.Contains(rawPrompt)
                ? $"prompt:{rawPrompt}"
                : "prompt:unknown";
            return true;
        }

        if (string.Equals(eventName, ReadResourceErrorEventName, StringComparison.Ordinal))
        {
            var rawUri = TryGetStructuredValue(state, "ResourceUri");
            operationName = IsSafeCatalogResourceUri(rawUri)
                ? $"resource:{rawUri}"
                : "resource:unknown";
            return true;
        }

        return false;
    }

    private static string? TryGetStructuredValue<TState>(TState state, string key)
    {
        if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
        {
            foreach (var pair in pairs)
            {
                if (string.Equals(pair.Key, key, StringComparison.Ordinal))
                {
                    return pair.Value as string;
                }
            }
        }

        return null;
    }

    private static bool IsSafeCatalogResourceUri(string? uri)
    {
        if (string.IsNullOrEmpty(uri))
        {
            return false;
        }

        if (string.Equals(uri, McpCatalog.PortsUri, StringComparison.Ordinal)
            || string.Equals(uri, McpCatalog.SessionsUri, StringComparison.Ordinal))
        {
            return true;
        }

        if (!uri.StartsWith(SessionsUriPrefix, StringComparison.Ordinal)
            || !uri.EndsWith(RecentUriSuffix, StringComparison.Ordinal)
            || uri.Length <= SessionsUriPrefix.Length + RecentUriSuffix.Length)
        {
            return false;
        }

        var tabSegment = uri[SessionsUriPrefix.Length..^RecentUriSuffix.Length];
        return Guid.TryParse(tabSegment, out _);
    }

    private sealed class DiagnosticLogger(
        string categoryName,
        IMcpAuditSink? auditSink,
        Func<string> connectionIdProvider) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            ArgumentNullException.ThrowIfNull(formatter);

            var eventName = !string.IsNullOrWhiteSpace(eventId.Name)
                ? eventId.Name
                : eventId.Id.ToString(CultureInfo.InvariantCulture);

            if (exception is not null)
            {
                var safeMessage = RedactBearer(exception.Message);
                Trace.TraceError(
                    $"[MCP.HTTP] [{categoryName}] {eventName}: {exception.GetType().FullName}: {safeMessage}{Environment.NewLine}{exception.StackTrace}");

                if (auditSink is not null
                    && logLevel >= LogLevel.Error
                    && categoryName.StartsWith("ModelContextProtocol", StringComparison.Ordinal)
                    && TryResolveAuditOperationName(eventId.Name, state, out var operationName))
                {
                    try
                    {
                        auditSink.Record(new McpAuditEntry(
                            Timestamp: DateTimeOffset.UtcNow,
                            Transport: McpTransportKind.StreamableHttp,
                            ConnectionId: connectionIdProvider(),
                            ClientProcessId: null,
                            OperationName: operationName,
                            TabId: null,
                            Succeeded: false,
                            ErrorCode: $"UNHANDLED:{exception.GetType().Name}",
                            ElapsedMs: 0,
                            BytesTransferred: null));
                    }
                    catch (Exception auditEx)
                    {
                        Trace.TraceWarning(
                            $"[MCP.HTTP] Failed to record unhandled MCP error in audit log: {auditEx.GetType().Name}");
                    }
                }

                return;
            }

            var message = RedactBearer(formatter(state, null));
            if (logLevel >= LogLevel.Error)
            {
                Trace.TraceError($"[MCP.HTTP] [{categoryName}] {eventName}: {message}");
            }
            else
            {
                Trace.TraceWarning($"[MCP.HTTP] [{categoryName}] {eventName}: {message}");
            }
        }
    }
}
