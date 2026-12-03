using System.Diagnostics;
using System.Text;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;

namespace ChingSerials.Mcp.Headless;

/// <summary>TX, sequence, waveform, pin, and capture operations for the headless agent (Spec 12 §6).</summary>
internal sealed partial class HeadlessSerialAgentService
{
    private const int MinExpectTimeoutMs = 50;
    private const int MaxExpectTimeoutMs = 30_000;
    private const int MaxCaptureDurationSeconds = 86_400;
    private const int CapturePollIntervalMs = 250;

    public async Task<AgentResult<McpSendResult>> SendAsync(
        McpRequestContext context,
        McpSendRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var decision = Evaluate(
            context,
            "serial_send",
            McpCapability.Write,
            request.TabId,
            isBlockingWait: request.Expect is not null);

        if (!decision.Allowed)
        {
            return Deny<McpSendResult>(decision);
        }

        var tab = FindTab(request.TabId);
        if (tab is null)
        {
            return AgentResult<McpSendResult>.Fail(
                McpErrorCodes.TabNotFound,
                "The requested tab does not exist.");
        }

        if (tab.IsReleasedForFlash)
        {
            return AgentResult<McpSendResult>.Fail(
                McpErrorCodes.ReleasedForFlash,
                "The tab was released for flashing; use serial_connection reconnect.");
        }

        if (tab.Session.State != SessionState.Connected)
        {
            return AgentResult<McpSendResult>.Fail(
                McpErrorCodes.NotConnected,
                "The tab is not connected.");
        }

        if (!TryParsePayloadFormat(request.Format, out var format))
        {
            return AgentResult<McpSendResult>.Fail(
                McpErrorCodes.InvalidArgument,
                "format must be 'text', 'hex', or 'mixed'.");
        }

        if (!TryParseLineEnding(request.LineEnding, out var lineEnding))
        {
            return AgentResult<McpSendResult>.Fail(
                McpErrorCodes.InvalidArgument,
                "line_ending must be 'none', 'lf', 'cr', or 'crlf'.");
        }

        if (!TryBuildWireBytes(
            request.Payload,
            format,
            request.Encoding,
            lineEnding,
            request.ChecksumId,
            out var wireBytes,
            out var parseErrorCode,
            out var parseErrorMessage))
        {
            return AgentResult<McpSendResult>.Fail(parseErrorCode, parseErrorMessage);
        }

        if (wireBytes.Length > _settings.MaxSendPayloadBytes)
        {
            return AgentResult<McpSendResult>.Fail(
                McpErrorCodes.PayloadTooLarge,
                $"The payload exceeds the {_settings.MaxSendPayloadBytes}-byte limit.");
        }

        var wireMs = WireTimeEstimator.EstimateWireTimeMs(wireBytes.Length, tab.Session.CurrentConfig);
        if (wireMs > WireTimeEstimator.MaxWireTimeMs)
        {
            return AgentResult<McpSendResult>.Fail(
                McpErrorCodes.PayloadTooLarge,
                $"The payload would take {wireMs:F0} ms on the wire, exceeding {WireTimeEstimator.MaxWireTimeMs} ms.");
        }

        var expectMode = AutoReplyMatchMode.Contains;
        if (request.Expect is { } expect)
        {
            if (!TryParseMatchMode(expect.MatchMode, out expectMode))
            {
                return AgentResult<McpSendResult>.Fail(
                    McpErrorCodes.InvalidArgument,
                    "match_mode must be 'contains', 'equals', 'starts_with', 'regex', or 'hex_prefix'.");
            }

            if (expect.TimeoutMs is < MinExpectTimeoutMs or > MaxExpectTimeoutMs)
            {
                return AgentResult<McpSendResult>.Fail(
                    McpErrorCodes.InvalidArgument,
                    $"expect.timeout_ms must be between {MinExpectTimeoutMs} and {MaxExpectTimeoutMs}.");
            }

            if (wireMs + expect.TimeoutMs > WireTimeEstimator.ExpectTotalBudgetMs)
            {
                return AgentResult<McpSendResult>.Fail(
                    McpErrorCodes.InvalidArgument,
                    $"Wire time ({wireMs:F0} ms) plus expect timeout ({expect.TimeoutMs} ms) exceeds the {WireTimeEstimator.ExpectTotalBudgetMs} ms budget.");
            }
        }

        var step = new SequenceStep(
            "mcp-send",
            "mcp-send",
            request.Payload ?? string.Empty,
            Format: format,
            Encoding: request.Encoding,
            LineEnding: format == PayloadFormat.Hex ? LineEndingKind.None : lineEnding,
            ChecksumProviderId: request.ChecksumId,
            Expectation: request.Expect is null ? null : ParseExpectation(request.Expect, expectMode),
            DelayAfterMs: 0,
            OnFailure: SequenceFailurePolicy.Stop);

        using var linked = _coordinator.CreateLinkedOperationCts(
            context.ConnectionId,
            request.TabId,
            context.IsHttp,
            cancellationToken);

        if (request.Expect is null)
        {
            var writeTimeoutMs = WireTimeEstimator.ComputeWriteTimeoutMs(wireBytes.Length, tab.Session.CurrentConfig);
            using var writeTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
            writeTimeoutCts.CancelAfter(writeTimeoutMs);
            try
            {
                var outcome = await tab.Session
                    .SendWithResultAsync(step.ToSendRequest(FrameOrigin.Mcp), writeTimeoutCts.Token)
                    .ConfigureAwait(false);

                return AgentResult<McpSendResult>.Ok(new McpSendResult(
                    outcome.SequenceId,
                    outcome.BytesSent,
                    WireTimeEstimator.EstimateWireTimeMs(outcome.BytesSent, tab.Session.CurrentConfig),
                    Matched: false,
                    TimedOut: false,
                    MatchedPreview: null,
                    McpFramingInfo.FromOptions(tab.Session.FramingOptions)));
            }
            catch (OperationCanceledException) when (!linked.Token.IsCancellationRequested)
            {
                return AgentResult<McpSendResult>.FailWithValue(
                    McpErrorCodes.SendTimeout,
                    "The serial write timed out before completing.",
                    new McpSendResult(
                        TxSequenceId: 0,
                        BytesSent: 0,
                        WireMsEstimate: wireMs,
                        Matched: false,
                        TimedOut: true,
                        MatchedPreview: null,
                        Framing: McpFramingInfo.FromOptions(tab.Session.FramingOptions)));
            }
            catch (OperationCanceledException)
            {
                return AgentResult<McpSendResult>.Fail(McpErrorCodes.Cancelled, "The send was cancelled.");
            }
            catch (Exception ex) when (ex is SerialTransportException or InvalidOperationException or IOException)
            {
                return AgentResult<McpSendResult>.Fail(McpErrorCodes.TransportError, ex.Message);
            }
        }

        try
        {
            var result = await tab.Runner
                .ExecuteStepAsync(tab.Session, step, FrameOrigin.Mcp, linked.Token)
                .ConfigureAwait(false);

            var framing = McpFramingInfo.FromOptions(tab.Session.FramingOptions);
            var actualWireMs = WireTimeEstimator.EstimateWireTimeMs(result.BytesSent, tab.Session.CurrentConfig);
            return result.State switch
            {
                SequenceStepState.Passed => AgentResult<McpSendResult>.Ok(new McpSendResult(
                    result.TxSequenceId ?? 0,
                    result.BytesSent,
                    actualWireMs,
                    Matched: true,
                    TimedOut: false,
                    result.MatchedPreview,
                    framing)),
                SequenceStepState.FailedTimeout => AgentResult<McpSendResult>.FailWithValue(
                    McpErrorCodes.ExpectTimeout,
                    "The expected response did not arrive before the timeout.",
                    new McpSendResult(
                        result.TxSequenceId ?? 0,
                        result.BytesSent,
                        actualWireMs,
                        Matched: false,
                        TimedOut: true,
                        MatchedPreview: null,
                        framing)),
                SequenceStepState.FailedQueueOverflow => AgentResult<McpSendResult>.Fail(
                    McpErrorCodes.WaitOverflow,
                    "Expected RX was lost because the runner queue filled."),
                SequenceStepState.FailedTransport => AgentResult<McpSendResult>.Fail(
                    McpErrorCodes.TransportError,
                    "The send failed at the transport layer."),
                SequenceStepState.Cancelled => AgentResult<McpSendResult>.Fail(
                    McpErrorCodes.Cancelled,
                    "The send was cancelled."),
                _ => AgentResult<McpSendResult>.Fail(
                    McpErrorCodes.TransportError,
                    "The send did not complete."),
            };
        }
        catch (OperationCanceledException)
        {
            return AgentResult<McpSendResult>.Fail(McpErrorCodes.Cancelled, "The send was cancelled.");
        }
        catch (InvalidOperationException ex)
        {
            return AgentResult<McpSendResult>.Fail(McpErrorCodes.TabBusy, ex.Message);
        }
    }

    public async Task<AgentResult<McpRunSequenceResult>> RunSequenceAsync(
        McpRequestContext context,
        McpRunSequenceRequest request,
        IProgress<McpSequenceProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var decision = Evaluate(
            context,
            "serial_run_sequence",
            McpCapability.Write,
            request.TabId,
            isBlockingWait: true);

        if (!decision.Allowed)
        {
            return Deny<McpRunSequenceResult>(decision);
        }

        var tab = FindTab(request.TabId);
        if (tab is null)
        {
            return AgentResult<McpRunSequenceResult>.Fail(
                McpErrorCodes.TabNotFound,
                "The requested tab does not exist.");
        }

        if (tab.IsReleasedForFlash)
        {
            return AgentResult<McpRunSequenceResult>.Fail(
                McpErrorCodes.ReleasedForFlash,
                "The tab was released for flashing; use serial_connection reconnect.");
        }

        if (tab.Session.State != SessionState.Connected)
        {
            return AgentResult<McpRunSequenceResult>.Fail(
                McpErrorCodes.NotConnected,
                "The tab is not connected.");
        }

        if (request.Steps is null || request.Steps.Count == 0)
        {
            var error = string.IsNullOrWhiteSpace(request.SequenceName)
                ? McpErrorCodes.InvalidArgument
                : McpErrorCodes.SequenceNotFound;
            var message = string.IsNullOrWhiteSpace(request.SequenceName)
                ? "steps must contain at least one inline step."
                : "Named sequence definitions are not available in headless mode; send inline steps.";

            return AgentResult<McpRunSequenceResult>.Fail(error, message);
        }

        if (request.Steps.Count > 32)
        {
            return AgentResult<McpRunSequenceResult>.Fail(
                McpErrorCodes.InvalidArgument,
                "steps may not contain more than 32 entries.");
        }

        if (request.LoopCount == 0)
        {
            return AgentResult<McpRunSequenceResult>.Fail(
                McpErrorCodes.InfiniteLoopNotAllowed,
                "LoopCount must be at least 1 in headless mode.");
        }

        var loopCount = Math.Clamp(request.LoopCount, 1, 100);
        var timeout = Math.Clamp(request.TotalTimeoutMs, 500, MaxSequenceTimeoutMs);
        long aggregateBytes = 0;

        var steps = new List<SequenceStep>(request.Steps.Count);
        for (var index = 0; index < request.Steps.Count; index++)
        {
            var inline = request.Steps[index];
            if (!TryParsePayloadFormat(inline.Format, out var format)
                || !TryParseLineEnding(inline.LineEnding, out var lineEnding))
            {
                return AgentResult<McpRunSequenceResult>.Fail(
                    McpErrorCodes.InvalidArgument,
                    $"Step {index + 1} has an invalid format or line_ending.");
            }

            var expectMode = AutoReplyMatchMode.Contains;
            if (inline.Expect is { } stepExpect)
            {
                if (!TryParseMatchMode(stepExpect.MatchMode, out expectMode))
                {
                    return AgentResult<McpRunSequenceResult>.Fail(
                        McpErrorCodes.InvalidArgument,
                        $"Step {index + 1} has an invalid match_mode.");
                }

                if (stepExpect.TimeoutMs is < MinExpectTimeoutMs or > MaxExpectTimeoutMs)
                {
                    return AgentResult<McpRunSequenceResult>.Fail(
                        McpErrorCodes.InvalidArgument,
                        $"Step {index + 1} has an expect timeout outside {MinExpectTimeoutMs}..{MaxExpectTimeoutMs} ms.");
                }
            }

            if (!TryParseFailurePolicy(inline.OnFailure, out var onFailure))
            {
                return AgentResult<McpRunSequenceResult>.Fail(
                    McpErrorCodes.InvalidArgument,
                    $"Step {index + 1} has an invalid on_failure policy.");
            }

            if (!TryBuildWireBytes(
                inline.Payload,
                format,
                inline.Encoding,
                lineEnding,
                inline.ChecksumId,
                out var stepBytes,
                out var parseErrorCode,
                out var parseErrorMessage))
            {
                return AgentResult<McpRunSequenceResult>.Fail(
                    parseErrorCode,
                    $"Step {index + 1}: {parseErrorMessage}");
            }

            if (stepBytes.Length > _settings.MaxSendPayloadBytes)
            {
                return AgentResult<McpRunSequenceResult>.Fail(
                    McpErrorCodes.PayloadTooLarge,
                    $"Step {index + 1} exceeds the {_settings.MaxSendPayloadBytes}-byte payload limit.");
            }

            aggregateBytes += stepBytes.Length;

            steps.Add(new SequenceStep(
                $"step-{index + 1}",
                string.IsNullOrWhiteSpace(inline.Name) ? $"step-{index + 1}" : inline.Name,
                inline.Payload ?? string.Empty,
                Format: format,
                Encoding: inline.Encoding,
                LineEnding: format == PayloadFormat.Hex ? LineEndingKind.None : lineEnding,
                ChecksumProviderId: inline.ChecksumId,
                Expectation: inline.Expect is null ? null : ParseExpectation(inline.Expect, expectMode),
                DelayAfterMs: Math.Clamp(inline.DelayAfterMs, 0, 60_000),
                OnFailure: onFailure,
                MaxRetries: Math.Clamp(inline.MaxRetries, 0, 10),
                RetryDelayMs: Math.Clamp(inline.RetryDelayMs, 0, 10_000),
                IsEnabled: true));
        }

        var totalBytes = aggregateBytes * loopCount;
        if (totalBytes > MaxSequenceAggregatePayloadBytes)
        {
            return AgentResult<McpRunSequenceResult>.Fail(
                McpErrorCodes.PayloadTooLarge,
                $"Aggregate sequence payload ({totalBytes} bytes) exceeds the {MaxSequenceAggregatePayloadBytes}-byte limit.");
        }

        var totalWireMs = WireTimeEstimator.EstimateWireTimeMs((int)totalBytes, tab.Session.CurrentConfig);
        if (totalWireMs > timeout)
        {
            return AgentResult<McpRunSequenceResult>.Fail(
                McpErrorCodes.PayloadTooLarge,
                $"Estimated sequence wire time ({totalWireMs:F0} ms) exceeds total_timeout_ms ({timeout} ms).");
        }

        var definition = new SequenceDefinition(
            Id: Guid.NewGuid().ToString("N"),
            Name: string.IsNullOrWhiteSpace(request.SequenceName) ? "mcp-inline" : request.SequenceName,
            Steps: steps,
            LoopCount: loopCount,
            LoopIntervalMs: Math.Clamp(request.LoopIntervalMs, 0, 60_000),
            Order: 0);

        var totalSteps = steps.Count;
        var reported = 0;
        void OnStatus(object? sender, InteractiveSequenceStatus status)
        {
            if (progress is null)
            {
                return;
            }

            while (reported < status.StepResults.Count)
            {
                var result = status.StepResults[reported];
                progress.Report(new McpSequenceProgress(
                    reported + 1,
                    totalSteps,
                    result.StepId,
                    DescribeStepState(result.State),
                    status.CurrentLoopIteration));
                reported++;
            }
        }

        using var linked = _coordinator.CreateLinkedOperationCts(
            context.ConnectionId,
            request.TabId,
            context.IsHttp,
            cancellationToken);

        tab.Runner.StatusChanged += OnStatus;
        SequenceRunCompletion completion;
        try
        {
            var handle = await tab.Runner
                .StartTrackedAsync(tab.Session, definition, FrameOrigin.Mcp, linked.Token)
                .ConfigureAwait(false);

            completion = await handle.Completion
                .WaitAsync(TimeSpan.FromMilliseconds(timeout), linked.Token)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await tab.Runner.StopAsync().ConfigureAwait(false);
            var partialOutcomes = MapStepOutcomes(tab.Runner.Status.StepResults);
            return AgentResult<McpRunSequenceResult>.FailWithValue(
                McpErrorCodes.Cancelled,
                "The sequence exceeded total_timeout_ms and was stopped.",
                new McpRunSequenceResult(
                    partialOutcomes,
                    Completed: false,
                    true,
                    false));
        }
        catch (OperationCanceledException)
        {
            await tab.Runner.StopAsync().ConfigureAwait(false);
            return AgentResult<McpRunSequenceResult>.Fail(
                McpErrorCodes.Cancelled,
                "The sequence was cancelled.");
        }
        catch (InvalidOperationException ex)
        {
            return AgentResult<McpRunSequenceResult>.Fail(McpErrorCodes.TabBusy, ex.Message);
        }
        finally
        {
            tab.Runner.StatusChanged -= OnStatus;
        }

        var outcomes = MapStepOutcomes(completion.FinalStatus.StepResults);
        var completed = !completion.WasStoppedExternally
            && !completion.WasDisconnected
            && outcomes.All(static outcome => outcome.State == "passed");

        return AgentResult<McpRunSequenceResult>.Ok(new McpRunSequenceResult(
            outcomes,
            completed,
            completion.WasStoppedExternally,
            completion.WasDisconnected));
    }

    public Task<AgentResult<McpWaveformSummaryResult>> GetWaveformSummaryAsync(
        McpRequestContext context,
        McpWaveformSummaryRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var decision = Evaluate(
            context,
            "serial_waveform_summary",
            McpCapability.Read,
            request.TabId);

        return Task.FromResult(
            decision.Allowed
                ? AgentResult<McpWaveformSummaryResult>.Fail(
                    McpErrorCodes.NoWaveformParser,
                    "No waveform parser is configured for a headless serial session.")
                : Deny<McpWaveformSummaryResult>(decision));
    }

    public async Task<AgentResult<PinControlResult>> ControlPinsAsync(
        McpRequestContext context,
        McpLineControlRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var decision = Evaluate(
            context,
            "serial_control_pins",
            McpCapability.HardwareControl,
            request.TabId,
            isBlockingWait: request.Action is McpLineAction.PulseReset or McpLineAction.SendBreak);

        if (!decision.Allowed)
        {
            return Deny<PinControlResult>(decision);
        }

        var tab = FindTab(request.TabId);
        if (tab is null)
        {
            return AgentResult<PinControlResult>.Fail(
                McpErrorCodes.TabNotFound,
                "The requested tab does not exist.");
        }

        if (tab.IsReleasedForFlash)
        {
            return AgentResult<PinControlResult>.Fail(
                McpErrorCodes.ReleasedForFlash,
                "The tab was released for flashing; use serial_connection reconnect.");
        }

        if (tab.Session.State != SessionState.Connected)
        {
            return AgentResult<PinControlResult>.Fail(
                McpErrorCodes.NotConnected,
                "The tab is not connected.");
        }

        using var linked = _coordinator.CreateLinkedOperationCts(
            context.ConnectionId,
            request.TabId,
            context.IsHttp,
            cancellationToken);

        try
        {
            switch (request.Action)
            {
                case McpLineAction.Set:
                    if (request.Dtr is { } dtr)
                    {
                        tab.Session.SetDtr(dtr);
                    }

                    if (request.Rts is { } rts)
                    {
                        tab.Session.SetRts(rts);
                    }

                    break;

                case McpLineAction.PulseReset:
                    var profile = (request.ResetProfile ?? "dtr_low").Trim().ToLowerInvariant();
                    var pulse = Math.Clamp(request.PulseMs, 10, 2_000);
                    switch (profile)
                    {
                        case "dtr_low":
                            tab.Session.SetDtr(false);
                            try
                            {
                                await Task.Delay(pulse, linked.Token).ConfigureAwait(false);
                            }
                            finally
                            {
                                TryRestorePin(tab, static session => session.SetDtr(true));
                            }

                            break;

                        case "rts_low":
                            tab.Session.SetRts(false);
                            try
                            {
                                await Task.Delay(pulse, linked.Token).ConfigureAwait(false);
                            }
                            finally
                            {
                                TryRestorePin(tab, static session => session.SetRts(true));
                            }

                            break;

                        case "esp32_reset":
                            tab.Session.SetDtr(false);
                            tab.Session.SetRts(false);
                            try
                            {
                                await Task.Delay(pulse, linked.Token).ConfigureAwait(false);
                            }
                            finally
                            {
                                TryRestorePin(tab, static session =>
                                {
                                    session.SetDtr(true);
                                    session.SetRts(true);
                                });
                            }

                            break;

                        default:
                            return AgentResult<PinControlResult>.Fail(
                                McpErrorCodes.InvalidArgument,
                                "reset_profile must be 'dtr_low', 'rts_low', or 'esp32_reset'.");
                    }

                    break;

                case McpLineAction.SendBreak:
                    await tab.Session
                        .SendBreakAsync(Math.Clamp(request.BreakMs, 10, 2_000), linked.Token)
                        .ConfigureAwait(false);
                    break;

                default:
                    return AgentResult<PinControlResult>.Fail(
                        McpErrorCodes.InvalidArgument,
                        "Unknown line-control action.");
            }

            return AgentResult<PinControlResult>.Ok(
                new PinControlResult(tab.TabId, tab.Session.CurrentPins, Completed: true));
        }
        catch (OperationCanceledException)
        {
            return AgentResult<PinControlResult>.Fail(
                McpErrorCodes.Cancelled,
                "The line-control operation was cancelled.");
        }
        catch (Exception ex) when (ex is SerialTransportException or InvalidOperationException or IOException)
        {
            return AgentResult<PinControlResult>.Fail(McpErrorCodes.TransportError, ex.Message);
        }
    }

    public async Task<AgentResult<McpLogResult>> ExecuteLogAsync(
        McpRequestContext context,
        McpLogRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var capability = request.Action == McpLogAction.Note
            ? McpCapability.Write
            : McpCapability.Capture;

        using var decision = Evaluate(
            context,
            "serial_log",
            capability,
            request.TabId,
            isBlockingWait: false);

        if (!decision.Allowed)
        {
            return Deny<McpLogResult>(decision);
        }

        var tab = FindTab(request.TabId);
        if (tab is null)
        {
            return AgentResult<McpLogResult>.Fail(
                McpErrorCodes.TabNotFound,
                "The requested tab does not exist.");
        }

        using var linked = _coordinator.CreateLinkedOperationCts(
            context.ConnectionId,
            request.TabId,
            context.IsHttp,
            cancellationToken);

        return request.Action switch
        {
            McpLogAction.Note => AppendNote(tab, request),
            McpLogAction.CaptureStart => await StartCaptureAsync(tab, request, linked.Token)
                .ConfigureAwait(false),
            McpLogAction.CaptureStop => await StopCaptureAsync(tab).ConfigureAwait(false),
            McpLogAction.CaptureStatus => CaptureStatus(tab),
            _ => AgentResult<McpLogResult>.Fail(
                McpErrorCodes.InvalidArgument,
                "Unknown log action."),
        };
    }

    private static AgentResult<McpLogResult> AppendNote(HeadlessTab tab, McpLogRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Text))
        {
            return AgentResult<McpLogResult>.Fail(
                McpErrorCodes.InvalidArgument,
                "text is required for a serial_log note and must contain 1..200 printable characters.");
        }

        var builder = new StringBuilder(request.Text.Length);
        foreach (var character in request.Text)
        {
            if (!char.IsControl(character))
            {
                builder.Append(character);
            }
        }

        var text = builder.ToString().Trim();
        if (text.Length == 0)
        {
            return AgentResult<McpLogResult>.Fail(
                McpErrorCodes.InvalidArgument,
                "text is required for a serial_log note and must contain 1..200 printable characters.");
        }

        if (text.Length > 200)
        {
            text = text[..200];
        }

        lock (tab.CaptureGate)
        {
            var now = Stopwatch.GetTimestamp();
            while (tab.RecentNoteTicks.Count > 0
                && Stopwatch.GetElapsedTime(tab.RecentNoteTicks.Peek(), now).TotalSeconds >= 1.0)
            {
                tab.RecentNoteTicks.Dequeue();
            }

            if (tab.RecentNoteTicks.Count >= MaxNotesPerSecond)
            {
                return AgentResult<McpLogResult>.Fail(
                    McpErrorCodes.RateLimited,
                    $"Notes are limited to {MaxNotesPerSecond} per second per tab.");
            }

            tab.RecentNoteTicks.Enqueue(now);
        }

        tab.Session.AppendMarker($"marker:agent_note:{text}", FrameOrigin.Mcp);
        var sequenceId = tab.Session.Frames.LatestSequenceId;

        return AgentResult<McpLogResult>.Ok(new McpLogResult(
            tab.TabId,
            "note",
            MarkerSequenceId: sequenceId,
            CaptureActive: tab.Capture?.IsRecording == true,
            FilePath: tab.CapturePath));
    }

    private async Task<AgentResult<McpLogResult>> StartCaptureAsync(
        HeadlessTab tab,
        McpLogRequest request,
        CancellationToken cancellationToken)
    {
        var directory = _storagePaths.CapturesDirectory;
        if (McpFileSecurity.IsUncOrRemotePath(directory))
        {
            return AgentResult<McpLogResult>.Fail(
                McpErrorCodes.StorageError,
                "Captures are blocked on UNC or remote storage paths.");
        }

        var maxMegabytes = Math.Clamp(request.MaxMb, MinCaptureMegabytes, MaxCaptureMegabytes);
        var maxDurationSeconds = Math.Clamp(request.MaxDurationSeconds, 10, MaxCaptureDurationSeconds);
        if (!TryParseRecordingFormat(request.Format, out var recordingFormat))
        {
            return AgentResult<McpLogResult>.Fail(
                McpErrorCodes.InvalidArgument,
                "format must be one of raw, text, or hex.");
        }

        var safeName = SanitizeCaptureFileName(request.FileName, tab.TabId, recordingFormat);
        var maxBytes = maxMegabytes * 1024L * 1024L;
        var quotaBytes = MaxCaptureMegabytes * 1024L * 1024L;

        lock (tab.CaptureGate)
        {
            if (tab.Capture is not null || tab.CaptureStarting)
            {
                return AgentResult<McpLogResult>.Fail(
                    McpErrorCodes.CaptureAlreadyActive,
                    "A capture is already active for this tab.");
            }

            tab.CaptureStarting = true;
        }

        FileRecorderTap? recorder = null;
        try
        {
            var existingAndReserved = MeasureCapturesDirectoryBytes(directory) + SumActiveReservedBytes();
            if (existingAndReserved + maxBytes > quotaBytes)
            {
                return AgentResult<McpLogResult>.Fail(
                    McpErrorCodes.CaptureLimitExceeded,
                    $"The captures directory would exceed the {MaxCaptureMegabytes} MB total quota.");
            }

            string path;
            try
            {
                path = Path.GetFullPath(Path.Combine(directory, safeName));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return AgentResult<McpLogResult>.Fail(McpErrorCodes.StorageError, ex.Message);
            }

            var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return AgentResult<McpLogResult>.Fail(
                    McpErrorCodes.InvalidArgument,
                    "The capture file name must not escape the captures directory.");
            }

            if (File.Exists(path))
            {
                return AgentResult<McpLogResult>.Fail(
                    McpErrorCodes.StorageError,
                    "A capture file with that name already exists.");
            }

            try
            {
                Directory.CreateDirectory(directory);
                McpFileSecurity.ApplyCurrentUserOnlyDaclToDirectory(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return AgentResult<McpLogResult>.Fail(McpErrorCodes.StorageError, ex.Message);
            }

#pragma warning disable CA2000 // Ownership transfers to tab.Capture; catch block disposes on failure.
            recorder = new FileRecorderTap(CaptureTapId);
#pragma warning restore CA2000
            try
            {
                await recorder
                    .StartAsync(path, recordingFormat, TextEncodingKind.Utf8, createNew: true, cancellationToken)
                    .ConfigureAwait(false);
                McpFileSecurity.ApplyCurrentUserOnlyDacl(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StorageException or OperationCanceledException)
            {
                await recorder.DisposeAsync().ConfigureAwait(false);
                recorder = null;
                return ex is OperationCanceledException
                    ? AgentResult<McpLogResult>.Fail(McpErrorCodes.Cancelled, "Capture start was cancelled.")
                    : AgentResult<McpLogResult>.Fail(McpErrorCodes.StorageError, ex.Message);
            }

            var monitorCts = new CancellationTokenSource();
            tab.Session.AttachTap(recorder);

            lock (tab.CaptureGate)
            {
                tab.Capture = recorder;
                tab.CapturePath = path;
                tab.CaptureStartedUtc = DateTimeOffset.UtcNow;
                tab.CaptureMaxBytes = maxBytes;
                tab.CaptureMaxDurationSeconds = maxDurationSeconds;
                tab.CaptureMonitorCts = monitorCts;
                tab.CaptureMonitorTask = MonitorCaptureAsync(tab, recorder, directory, quotaBytes, monitorCts.Token);
                tab.CaptureStarting = false;
            }

            recorder = null;

            return AgentResult<McpLogResult>.Ok(new McpLogResult(
                tab.TabId,
                "capture_start",
                CaptureActive: true,
                FilePath: path,
                CaptureBytes: 0,
                CaptureDurationMs: 0));
        }
        finally
        {
            if (recorder is not null)
            {
                await recorder.DisposeAsync().ConfigureAwait(false);
            }

            lock (tab.CaptureGate)
            {
                tab.CaptureStarting = false;
            }
        }
    }

    private static async Task MonitorCaptureAsync(
        HeadlessTab tab,
        FileRecorderTap recorder,
        string directory,
        long quotaBytes,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(CapturePollIntervalMs));
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                var limitReached = !recorder.IsRecording
                    || (tab.CaptureMaxBytes > 0 && recorder.WrittenBytes >= tab.CaptureMaxBytes)
                    || (tab.CaptureMaxDurationSeconds > 0
                        && DescribeDuration(tab) >= tab.CaptureMaxDurationSeconds * 1_000L)
                    || MeasureCapturesDirectoryBytes(directory) >= quotaBytes;

                if (!limitReached)
                {
                    continue;
                }

                await StopCaptureInternalAsync(tab, expectedRecorder: recorder, fromMonitor: true)
                    .ConfigureAwait(false);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped explicitly or tab disposed.
        }
    }

    private static Task<AgentResult<McpLogResult>> StopCaptureAsync(HeadlessTab tab) =>
        StopCaptureInternalAsync(tab, expectedRecorder: null, fromMonitor: false);

    private static async Task<AgentResult<McpLogResult>> StopCaptureInternalAsync(
        HeadlessTab tab,
        FileRecorderTap? expectedRecorder,
        bool fromMonitor)
    {
        FileRecorderTap? recorder;
        string? path;
        long duration;
        CancellationTokenSource? monitorCts;
        Task? monitorTask;

        lock (tab.CaptureGate)
        {
            if (tab.Capture is null || (expectedRecorder is not null && !ReferenceEquals(tab.Capture, expectedRecorder)))
            {
                return AgentResult<McpLogResult>.Fail(
                    McpErrorCodes.CaptureNotActive,
                    "No capture is active for this tab.");
            }

            recorder = tab.Capture;
            path = tab.CapturePath;
            duration = DescribeDuration(tab);
            monitorCts = tab.CaptureMonitorCts;
            monitorTask = tab.CaptureMonitorTask;

            tab.Capture = null;
            tab.CapturePath = null;
            tab.CaptureStartedUtc = null;
            tab.CaptureMaxBytes = 0;
            tab.CaptureMaxDurationSeconds = 0;
            tab.CaptureMonitorCts = null;
            tab.CaptureMonitorTask = null;
        }

        if (monitorCts is not null)
        {
            try
            {
                await monitorCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }

            monitorCts.Dispose();
        }

        if (!fromMonitor && monitorTask is not null)
        {
            try
            {
                await monitorTask.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                // Best effort.
            }
        }

        var bytes = recorder.WrittenBytes;
        tab.Session.DetachTap(recorder.Id);
        try
        {
            await recorder.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            return AgentResult<McpLogResult>.Fail(McpErrorCodes.StorageError, ex.Message);
        }
        finally
        {
            await recorder.DisposeAsync().ConfigureAwait(false);
        }

        return AgentResult<McpLogResult>.Ok(new McpLogResult(
            tab.TabId,
            "capture_stop",
            CaptureActive: false,
            FilePath: path,
            CaptureBytes: bytes,
            CaptureDurationMs: duration));
    }

    private static AgentResult<McpLogResult> CaptureStatus(HeadlessTab tab)
    {
        FileRecorderTap? recorder;
        string? path;
        long maxBytes;
        long duration;
        lock (tab.CaptureGate)
        {
            recorder = tab.Capture;
            path = tab.CapturePath;
            maxBytes = tab.CaptureMaxBytes;
            duration = DescribeDuration(tab);
        }

        if (recorder is null)
        {
            return AgentResult<McpLogResult>.Ok(new McpLogResult(
                tab.TabId,
                "capture_status",
                CaptureActive: false));
        }

        var bytes = recorder.WrittenBytes;
        return AgentResult<McpLogResult>.Ok(new McpLogResult(
            tab.TabId,
            maxBytes > 0 && bytes >= maxBytes
                ? "capture_status_limit_reached"
                : "capture_status",
            CaptureActive: recorder.IsRecording,
            FilePath: path,
            CaptureBytes: bytes,
            CaptureDurationMs: duration));
    }

    private bool TryBuildWireBytes(
        string? payload,
        PayloadFormat format,
        TextEncodingKind encoding,
        LineEndingKind lineEnding,
        string? checksumId,
        out byte[] wireBytes,
        out string errorCode,
        out string errorMessage)
    {
        var text = payload ?? string.Empty;
        byte[] baseBytes;
        switch (format)
        {
            case PayloadFormat.Text:
                baseBytes = EncodingRegistry.GetEncoding(encoding).GetBytes(text);
                break;

            case PayloadFormat.Hex:
                var hexParsed = HexCodec.TryParse(text);
                if (!hexParsed.IsSuccess)
                {
                    wireBytes = [];
                    errorCode = McpErrorCodes.InvalidHex;
                    errorMessage = hexParsed.ErrorCode ?? "The payload is not valid hex.";
                    return false;
                }

                baseBytes = hexParsed.Bytes;
                break;

            case PayloadFormat.Mixed:
                var mixedParsed = MixedPayloadCodec.TryParse(text, encoding);
                if (!mixedParsed.IsSuccess)
                {
                    wireBytes = [];
                    errorCode = McpErrorCodes.InvalidMixed;
                    errorMessage = mixedParsed.ErrorCode ?? "The payload is not valid mixed text/hex.";
                    return false;
                }

                baseBytes = mixedParsed.Bytes;
                break;

            default:
                wireBytes = [];
                errorCode = McpErrorCodes.InvalidArgument;
                errorMessage = "format must be 'text', 'hex', or 'mixed'.";
                return false;
        }

        IChecksumProvider? checksum = null;
        if (!string.IsNullOrWhiteSpace(checksumId))
        {
            checksum = _checksumRegistry.FindById(checksumId);
            if (checksum is null)
            {
                wireBytes = [];
                errorCode = McpErrorCodes.UnknownChecksum;
                errorMessage = $"Unknown checksum provider '{checksumId}'.";
                return false;
            }
        }

        var effectiveLineEnding = format == PayloadFormat.Hex ? LineEndingKind.None : lineEnding;
        var withLineEnding = LineEndingHelper.Append(baseBytes, effectiveLineEnding);
        if (checksum is null)
        {
            wireBytes = withLineEnding;
            errorCode = string.Empty;
            errorMessage = string.Empty;
            return true;
        }

        var checkBytes = checksum.Compute(withLineEnding);
        wireBytes = [.. withLineEnding, .. checkBytes.Span];
        errorCode = string.Empty;
        errorMessage = string.Empty;
        return true;
    }

    private long SumActiveReservedBytes()
    {
        HeadlessTab[] tabs;
        lock (_tabsLock)
        {
            tabs = _tabs.Values.ToArray();
        }

        long total = 0;
        foreach (var tab in tabs)
        {
            lock (tab.CaptureGate)
            {
                if (tab.Capture is not null && tab.CaptureMaxBytes > 0)
                {
                    total += tab.CaptureMaxBytes;
                }
            }
        }

        return total;
    }

    private static long MeasureCapturesDirectoryBytes(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch (IOException)
                {
                    // Skip files that disappeared mid-scan.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }

        return total;
    }

    private static McpSequenceStepOutcome[] MapStepOutcomes(IReadOnlyList<SequenceStepResult> results) =>
        results.Select(static result => new McpSequenceStepOutcome(
                result.StepId,
                DescribeStepState(result.State),
                result.TxSequenceId,
                result.BytesSent,
                result.AttemptsUsed,
                result.ElapsedMs,
                result.MatchedPreview))
            .ToArray();

    private static void TryRestorePin(HeadlessTab tab, Action<Core.Session.PortSession> restore)
    {
        try
        {
            if (tab.Session.State == SessionState.Connected)
            {
                restore(tab.Session);
            }
        }
        catch (Exception ex) when (ex is SerialTransportException or InvalidOperationException or IOException)
        {
            // Best-effort pin restoration on cancellation.
        }
    }
}
