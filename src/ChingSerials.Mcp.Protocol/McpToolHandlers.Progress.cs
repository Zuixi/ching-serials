using System.Diagnostics;
using ChingSerials.Core.Mcp;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ChingSerials.Mcp.Protocol;

public sealed partial class McpToolHandlers
{
    private static SequenceProgressReporter? CreateProgressReporter(
        RequestContext<CallToolRequestParams> context)
    {
        if (context.Params?.ProgressToken is not { } progressToken)
        {
            return null;
        }

        return new SequenceProgressReporter(context.Server, progressToken);
    }

    /// <summary>
    /// Forwards <see cref="McpSequenceProgress"/> to the client as <c>notifications/progress</c> when
    /// the call carried a <c>progressToken</c> (Spec 12 §6.2 tool 5).
    /// </summary>
    private sealed class SequenceProgressReporter(McpServer server, ProgressToken progressToken)
        : IProgress<McpSequenceProgress>
    {
        public void Report(McpSequenceProgress value)
        {
            ArgumentNullException.ThrowIfNull(value);
            _ = ReportAsync(value);
        }

        private async Task ReportAsync(McpSequenceProgress value)
        {
            try
            {
                await server.NotifyProgressAsync(
                    progressToken,
                    new ProgressNotificationValue
                    {
                        Progress = value.StepIndex,
                        Total = value.TotalSteps,
                        Message = $"{value.StepId}: {value.State} (loop {value.LoopIteration})",
                    },
                    new RequestOptions(),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException
                or ObjectDisposedException
                or InvalidOperationException
                or OperationCanceledException)
            {
                // Progress is best effort; the tool result still carries the final state.
                Trace.TraceWarning($"[MCP] Unable to emit sequence progress: {ex.Message}");
            }
        }
    }
}
