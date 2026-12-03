using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Processing;

namespace ChingSerials.App.Mcp;

/// <summary>Argument parsing and result projection helpers for the M11.4 tools.</summary>
public sealed partial class GuiSerialAgentService
{
    private const int MaxSequenceAggregatePayloadBytes = 262_144;

    private bool TryBuildSequence(
        McpRunSequenceRequest request,
        SerialConfig config,
        out SequenceDefinition sequence,
        out string failureCode,
        out string failureMessage)
    {
        sequence = null!;
        failureCode = McpErrorCodes.None;
        failureMessage = string.Empty;

        if (request.LoopCount is < 1 or > 100)
        {
            failureCode = McpErrorCodes.InvalidArgument;
            failureMessage = "loop_count must be between 1 and 100.";
            return false;
        }

        IReadOnlyList<SequenceStep> steps;
        string id;
        string name;

        if (!string.IsNullOrWhiteSpace(request.SequenceName))
        {
            if (request.Steps is { Count: > 0 })
            {
                failureCode = McpErrorCodes.InvalidArgument;
                failureMessage = "Provide exactly one of sequence_name or steps.";
                return false;
            }

            var saved = _sequences.GetAll().FirstOrDefault(candidate =>
                string.Equals(candidate.Name, request.SequenceName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(candidate.Id, request.SequenceName, StringComparison.OrdinalIgnoreCase));
            if (saved is null)
            {
                failureCode = McpErrorCodes.SequenceNotFound;
                failureMessage = "The requested saved sequence does not exist.";
                return false;
            }

            steps = saved.Steps;
            id = saved.Id;
            name = saved.Name;
        }
        else
        {
            if (request.Steps is not { Count: > 0 })
            {
                failureCode = McpErrorCodes.InvalidArgument;
                failureMessage = "Provide exactly one of sequence_name or steps.";
                return false;
            }

            if (request.Steps.Count > MaxInlineSteps)
            {
                failureCode = McpErrorCodes.InvalidArgument;
                failureMessage = "steps must contain between 1 and 32 entries.";
                return false;
            }

            var built = new List<SequenceStep>(request.Steps.Count);
            foreach (var inline in request.Steps)
            {
                if (!TryBuildInlineStep(inline, built.Count, out var step, out failureCode, out failureMessage))
                {
                    return false;
                }

                built.Add(step);
            }

            steps = built;
            id = "mcp-inline";
            name = "MCP inline sequence";
        }

        if (steps.Count == 0)
        {
            failureCode = McpErrorCodes.InvalidArgument;
            failureMessage = "The sequence has no steps.";
            return false;
        }

        var payloadCap = _settingsStore.Current.MaxSendPayloadBytes;
        var aggregateBytes = 0;
        for (var i = 0; i < steps.Count; i++)
        {
            if (!TryBuildWireBytes(steps[i], out var stepBytes, out failureCode, out failureMessage))
            {
                return false;
            }

            if (stepBytes.Length > payloadCap)
            {
                failureCode = McpErrorCodes.PayloadTooLarge;
                failureMessage = $"Step {i + 1} exceeds MaxSendPayloadBytes.";
                return false;
            }

            aggregateBytes += stepBytes.Length;
        }

        var totalPayloadBytes = (long)aggregateBytes * request.LoopCount;
        if (totalPayloadBytes > MaxSequenceAggregatePayloadBytes)
        {
            failureCode = McpErrorCodes.PayloadTooLarge;
            failureMessage = $"The sequence aggregate payload ({totalPayloadBytes} bytes) exceeds the {MaxSequenceAggregatePayloadBytes}-byte limit.";
            return false;
        }

        var totalWireMs = WireTimeEstimator.EstimateWireTimeMs((int)totalPayloadBytes, config);
        if (totalWireMs > request.TotalTimeoutMs)
        {
            failureCode = McpErrorCodes.PayloadTooLarge;
            failureMessage = $"Estimated sequence wire time ({totalWireMs:F0} ms) exceeds total_timeout_ms ({request.TotalTimeoutMs} ms).";
            return false;
        }

        sequence = new SequenceDefinition(
            id,
            name,
            steps,
            LoopCount: request.LoopCount,
            LoopIntervalMs: Math.Clamp(request.LoopIntervalMs, 0, 60_000));
        return true;
    }

    private static bool TryBuildInlineStep(
        McpInlineSequenceStep inline,
        int index,
        out SequenceStep step,
        out string failureCode,
        out string failureMessage)
    {
        step = null!;
        failureCode = McpErrorCodes.None;
        failureMessage = string.Empty;

        if (!TryParseFormat(inline.Format, out var format))
        {
            failureCode = McpErrorCodes.InvalidArgument;
            failureMessage = $"Step {index + 1}: format must be text, hex, or mixed.";
            return false;
        }

        if (!TryParseLineEnding(inline.LineEnding, out var lineEnding))
        {
            failureCode = McpErrorCodes.InvalidArgument;
            failureMessage = $"Step {index + 1}: line_ending must be none, lf, cr, or crlf.";
            return false;
        }

        if (!TryParseFailurePolicy(inline.OnFailure, out var onFailure))
        {
            failureCode = McpErrorCodes.InvalidArgument;
            failureMessage = $"Step {index + 1}: on_failure must be stop, retry_then_stop, or continue.";
            return false;
        }

        SequenceStepExpectation? expectation = null;
        if (inline.Expect is { } expect)
        {
            if (!TryToExpectation(expect, out expectation, out failureCode, out failureMessage))
            {
                failureMessage = $"Step {index + 1}: {failureMessage}";
                return false;
            }
        }

        step = new SequenceStep(
            Id: string.IsNullOrWhiteSpace(inline.Name) ? $"mcp-step-{index + 1}" : inline.Name.Trim(),
            Name: string.IsNullOrWhiteSpace(inline.Name) ? $"Step {index + 1}" : inline.Name.Trim(),
            Payload: inline.Payload,
            Format: format,
            Encoding: inline.Encoding,
            LineEnding: format == PayloadFormat.Hex ? LineEndingKind.None : lineEnding,
            ChecksumProviderId: inline.ChecksumId,
            Expectation: expectation,
            DelayAfterMs: Math.Clamp(inline.DelayAfterMs, 0, 60_000),
            OnFailure: onFailure,
            MaxRetries: Math.Clamp(inline.MaxRetries, 0, 10),
            RetryDelayMs: Math.Clamp(inline.RetryDelayMs, 0, 10_000));
        return true;
    }

    private bool TryBuildOutbound(
        McpSendRequest request,
        out SendRequest sendRequest,
        out byte[] wireBytes,
        out string failureCode,
        out string failureMessage)
    {
        sendRequest = null!;
        wireBytes = [];
        failureCode = McpErrorCodes.None;
        failureMessage = string.Empty;

        if (!TryParseFormat(request.Format, out var format))
        {
            failureCode = McpErrorCodes.InvalidArgument;
            failureMessage = "format must be text, hex, or mixed.";
            return false;
        }

        if (!TryParseLineEnding(request.LineEnding, out var lineEnding))
        {
            failureCode = McpErrorCodes.InvalidArgument;
            failureMessage = "line_ending must be none, lf, cr, or crlf.";
            return false;
        }

        if (!TryBuildWireBytes(format, request.Payload, request.Encoding, lineEnding, request.ChecksumId, out wireBytes, out failureCode, out failureMessage))
        {
            return false;
        }

        sendRequest = new SendRequest(
            request.Payload,
            format,
            request.Encoding,
            format == PayloadFormat.Hex ? LineEndingKind.None : lineEnding,
            request.ChecksumId,
            FrameOrigin.Mcp);
        return true;
    }

    private bool TryBuildWireBytes(
        SequenceStep step,
        out byte[] bytes,
        out string failureCode,
        out string failureMessage) =>
        TryBuildWireBytes(
            step.Format,
            step.Payload,
            step.Encoding,
            step.LineEnding,
            step.ChecksumProviderId,
            out bytes,
            out failureCode,
            out failureMessage);

    private bool TryBuildWireBytes(
        PayloadFormat format,
        string payload,
        TextEncodingKind encoding,
        LineEndingKind lineEnding,
        string? checksumId,
        out byte[] bytes,
        out string failureCode,
        out string failureMessage)
    {
        bytes = [];
        failureCode = McpErrorCodes.None;
        failureMessage = string.Empty;

        var actualLineEnding = format == PayloadFormat.Hex ? LineEndingKind.None : lineEnding;
        byte[] baseBytes = format switch
        {
            PayloadFormat.Text => EncodingRegistry.GetEncoding(encoding).GetBytes(payload ?? string.Empty),
            PayloadFormat.Hex => ParseHex(payload, out failureCode, out failureMessage),
            PayloadFormat.Mixed => ParseMixed(payload, encoding, out failureCode, out failureMessage),
            _ => [],
        };

        if (failureCode != McpErrorCodes.None)
        {
            return false;
        }

        IChecksumProvider? checksum = null;
        if (!string.IsNullOrWhiteSpace(checksumId)
            && (checksum = _checksums.FindById(checksumId)) is null)
        {
            failureCode = McpErrorCodes.UnknownChecksum;
            failureMessage = $"Unknown checksum provider '{checksumId}'.";
            return false;
        }

        var withLineEnding = LineEndingHelper.Append(baseBytes, actualLineEnding);
        var checksumBytes = checksum?.Compute(withLineEnding).Length ?? 0;

        bytes = [.. withLineEnding, .. new byte[checksumBytes]];
        return true;
    }

    private static byte[] ParseHex(string? payload, out string failureCode, out string failureMessage)
    {
        var parsed = HexCodec.TryParse(payload);
        if (!parsed.IsSuccess)
        {
            failureCode = McpErrorCodes.InvalidHex;
            failureMessage = parsed.ErrorCode ?? "Invalid HEX payload.";
            return [];
        }

        failureCode = McpErrorCodes.None;
        failureMessage = string.Empty;
        return parsed.Bytes;
    }

    private static byte[] ParseMixed(
        string? payload,
        TextEncodingKind encoding,
        out string failureCode,
        out string failureMessage)
    {
        var parsed = MixedPayloadCodec.TryParse(payload, encoding);
        if (!parsed.IsSuccess)
        {
            failureCode = McpErrorCodes.InvalidMixed;
            failureMessage = parsed.ErrorCode ?? "Invalid mixed payload.";
            return [];
        }

        failureCode = McpErrorCodes.None;
        failureMessage = string.Empty;
        return parsed.Bytes;
    }

    private static bool TryToExpectation(
        McpExpectSpec expect,
        out SequenceStepExpectation? expectation,
        out string failureCode,
        out string failureMessage)
    {
        expectation = null;
        failureCode = McpErrorCodes.None;
        failureMessage = string.Empty;

        if (!TryParseExpectMode(expect.MatchMode, out var mode))
        {
            failureCode = McpErrorCodes.InvalidArgument;
            failureMessage = "match_mode must be contains, equals, starts_with, regex, or hex_prefix.";
            return false;
        }

        if (string.IsNullOrEmpty(expect.Pattern))
        {
            failureCode = McpErrorCodes.InvalidArgument;
            failureMessage = "expect requires a non-empty pattern.";
            return false;
        }

        expectation = new SequenceStepExpectation(
            expect.Pattern,
            mode,
            expect.CaseSensitive,
            expect.MatchEncoding,
            Math.Clamp(expect.TimeoutMs, 50, 30_000));
        return true;
    }

    private static bool TryParseExpectMode(string? value, out AutoReplyMatchMode mode)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "contains" or null or "":
                mode = AutoReplyMatchMode.Contains;
                return true;
            case "equals":
                mode = AutoReplyMatchMode.Equals;
                return true;
            case "starts_with" or "startswith":
                mode = AutoReplyMatchMode.StartsWith;
                return true;
            case "regex":
                mode = AutoReplyMatchMode.Regex;
                return true;
            case "hex_prefix" or "hexprefix":
                mode = AutoReplyMatchMode.HexPrefix;
                return true;
            default:
                mode = default;
                return false;
        }
    }

    private static bool TryParseFormat(string? value, out PayloadFormat format)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "text" or null or "":
                format = PayloadFormat.Text;
                return true;
            case "hex":
                format = PayloadFormat.Hex;
                return true;
            case "mixed":
                format = PayloadFormat.Mixed;
                return true;
            default:
                format = default;
                return false;
        }
    }

    private static bool TryParseLineEnding(string? value, out LineEndingKind lineEnding)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "none" or null or "":
                lineEnding = LineEndingKind.None;
                return true;
            case "lf":
                lineEnding = LineEndingKind.Lf;
                return true;
            case "cr":
                lineEnding = LineEndingKind.Cr;
                return true;
            case "crlf":
                lineEnding = LineEndingKind.CrLf;
                return true;
            default:
                lineEnding = default;
                return false;
        }
    }

    private static bool TryParseFailurePolicy(string? value, out SequenceFailurePolicy policy)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "stop" or null or "":
                policy = SequenceFailurePolicy.Stop;
                return true;
            case "retry_then_stop":
                policy = SequenceFailurePolicy.RetryThenStop;
                return true;
            case "continue":
                policy = SequenceFailurePolicy.Continue;
                return true;
            default:
                policy = default;
                return false;
        }
    }

    private static string StripControlCharacters(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return new string([.. text.Where(static character => !char.IsControl(character))]).Trim();
    }

    private static McpSequenceProgress ToProgress(InteractiveSequenceStatus status)
    {
        var last = status.StepResults.Count > 0 ? status.StepResults[^1] : default;
        return new McpSequenceProgress(
            status.CurrentStepIndex,
            status.TotalSteps,
            last.StepId ?? string.Empty,
            last.State.ToString().ToLowerInvariant(),
            status.CurrentLoopIteration);
    }

    private static McpRunSequenceResult ToRunResult(SequenceRunCompletion completion)
    {
        var final = completion.FinalStatus;
        var steps = final.StepResults
            .Select(static step => new McpSequenceStepOutcome(
                step.StepId,
                step.State.ToString().ToLowerInvariant(),
                step.TxSequenceId,
                step.BytesSent,
                step.AttemptsUsed,
                step.ElapsedMs,
                step.MatchedPreview))
            .ToList();

        var completed = !completion.WasStoppedExternally
            && !completion.WasDisconnected
            && final.FailedCount == 0;

        return new McpRunSequenceResult(steps, completed, completion.WasStoppedExternally, completion.WasDisconnected);
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
