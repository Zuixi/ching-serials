using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;

namespace ChingSerials.Mcp.Headless;

/// <summary>TX, sequence, waveform, pin, and capture operations for the headless agent (Spec 12 §6).</summary>
internal sealed partial class HeadlessSerialAgentService
{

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

        var payloadBytes = System.Text.Encoding.UTF8.GetByteCount(request.Payload ?? string.Empty);
        if (payloadBytes > _settings.MaxSendPayloadBytes)
        {
            return AgentResult<McpSendResult>.Fail(
                McpErrorCodes.PayloadTooLarge,
                $"The payload exceeds the {_settings.MaxSendPayloadBytes}-byte limit.");
        }

        var wireMs = WireTimeEstimator.EstimateWireTimeMs(payloadBytes, tab.Session.CurrentConfig);
        if (wireMs > WireTimeEstimator.MaxWireTimeMs)
        {
            return AgentResult<McpSendResult>.Fail(
                McpErrorCodes.PayloadTooLarge,
                $"The payload would take {wireMs:F0} ms on the wire, exceeding {WireTimeEstimator.MaxWireTimeMs} ms.");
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

        if (request.Expect is { } expect)
        {
            if (expect.TimeoutMs is < 1 or > WireTimeEstimator.ExpectTotalBudgetMs)
            {
                return AgentResult<McpSendResult>.Fail(
                    McpErrorCodes.InvalidArgument,
                    $"expect.timeout_ms must be between 1 and {WireTimeEstimator.ExpectTotalBudgetMs}.");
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
            Expectation: request.Expect is null ? null : ParseExpectation(request.Expect),
            DelayAfterMs: 0,
            OnFailure: SequenceFailurePolicy.Stop);

        if (request.Expect is null)
        {
            try
            {
                var outcome = await tab.Session
                    .SendWithResultAsync(step.ToSendRequest(FrameOrigin.Mcp), cancellationToken)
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
            catch (Exception ex) when (ex is SerialTransportException or InvalidOperationException or IOException)
            {
                return AgentResult<McpSendResult>.Fail(McpErrorCodes.TransportError, ex.Message);
            }
        }

        try
        {
            var result = await tab.Runner
                .ExecuteStepAsync(tab.Session, step, FrameOrigin.Mcp, cancellationToken)
                .ConfigureAwait(false);

            return result.State switch
            {
                SequenceStepState.Passed => AgentResult<McpSendResult>.Ok(new McpSendResult(
                    result.TxSequenceId ?? 0,
                    result.BytesSent,
                    WireTimeEstimator.EstimateWireTimeMs(result.BytesSent, tab.Session.CurrentConfig),
                    Matched: true,
                    TimedOut: false,
                    result.MatchedPreview,
                    McpFramingInfo.FromOptions(tab.Session.FramingOptions))),
                SequenceStepState.FailedTimeout => AgentResult<McpSendResult>.Fail(
                    McpErrorCodes.ExpectTimeout,
                    "The expected response did not arrive before the timeout."),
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

            if (inline.Expect is { TimeoutMs: < 1 or > WireTimeEstimator.ExpectTotalBudgetMs })
            {
                return AgentResult<McpRunSequenceResult>.Fail(
                    McpErrorCodes.InvalidArgument,
                    $"Step {index + 1} has an expect timeout outside 1..{WireTimeEstimator.ExpectTotalBudgetMs} ms.");
            }

            steps.Add(new SequenceStep(
                $"step-{index + 1}",
                string.IsNullOrWhiteSpace(inline.Name) ? $"step-{index + 1}" : inline.Name,
                inline.Payload ?? string.Empty,
                Format: format,
                Encoding: inline.Encoding,
                LineEnding: format == PayloadFormat.Hex ? LineEndingKind.None : lineEnding,
                ChecksumProviderId: inline.ChecksumId,
                Expectation: inline.Expect is null ? null : ParseExpectation(inline.Expect),
                DelayAfterMs: Math.Clamp(inline.DelayAfterMs, 0, 60_000),
                OnFailure: ParseFailurePolicy(inline.OnFailure),
                MaxRetries: Math.Clamp(inline.MaxRetries, 0, 10),
                RetryDelayMs: Math.Clamp(inline.RetryDelayMs, 0, 60_000),
                IsEnabled: true));
        }

        var definition = new SequenceDefinition(
            Id: Guid.NewGuid().ToString("N"),
            Name: string.IsNullOrWhiteSpace(request.SequenceName) ? "mcp-inline" : request.SequenceName,
            Steps: steps,
            LoopCount: Math.Clamp(request.LoopCount, 1, 100),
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

        tab.Runner.StatusChanged += OnStatus;
        SequenceRunCompletion completion;
        try
        {
            var timeout = Math.Clamp(request.TotalTimeoutMs, 500, MaxSequenceTimeoutMs);
            var handle = await tab.Runner
                .StartTrackedAsync(tab.Session, definition, FrameOrigin.Mcp, cancellationToken)
                .ConfigureAwait(false);

            completion = await handle.Completion
                .WaitAsync(TimeSpan.FromMilliseconds(timeout), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await tab.Runner.StopAsync().ConfigureAwait(false);
            return AgentResult<McpRunSequenceResult>.Fail(
                McpErrorCodes.Cancelled,
                "The sequence exceeded total_timeout_ms and was stopped.");
        }
        catch (InvalidOperationException ex)
        {
            return AgentResult<McpRunSequenceResult>.Fail(McpErrorCodes.TabBusy, ex.Message);
        }
        finally
        {
            tab.Runner.StatusChanged -= OnStatus;
        }

        var outcomes = completion.FinalStatus.StepResults
            .Select(static result => new McpSequenceStepOutcome(
                result.StepId,
                DescribeStepState(result.State),
                result.TxSequenceId,
                result.BytesSent,
                result.AttemptsUsed,
                result.ElapsedMs,
                result.MatchedPreview))
            .ToArray();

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
                            await Task.Delay(pulse, cancellationToken).ConfigureAwait(false);
                            tab.Session.SetDtr(true);
                            break;

                        case "rts_low":
                            tab.Session.SetRts(false);
                            await Task.Delay(pulse, cancellationToken).ConfigureAwait(false);
                            tab.Session.SetRts(true);
                            break;

                        case "esp32_reset":
                            tab.Session.SetDtr(false);
                            tab.Session.SetRts(false);
                            await Task.Delay(pulse, cancellationToken).ConfigureAwait(false);
                            tab.Session.SetDtr(true);
                            tab.Session.SetRts(true);
                            break;

                        default:
                            return AgentResult<PinControlResult>.Fail(
                                McpErrorCodes.InvalidArgument,
                                "reset_profile must be 'dtr_low', 'rts_low', or 'esp32_reset'.");
                    }

                    break;

                case McpLineAction.SendBreak:
                    await tab.Session
                        .SendBreakAsync(Math.Clamp(request.BreakMs, 10, 2_000), cancellationToken)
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

        return request.Action switch
        {
            McpLogAction.Note => AppendNote(tab, request),
            McpLogAction.CaptureStart => await StartCaptureAsync(tab, request, cancellationToken)
                .ConfigureAwait(false),
            McpLogAction.CaptureStop => await StopCaptureAsync(tab, cancellationToken).ConfigureAwait(false),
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

        var builder = new System.Text.StringBuilder(request.Text.Length);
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
        if (tab.Capture is not null)
        {
            return AgentResult<McpLogResult>.Fail(
                McpErrorCodes.CaptureAlreadyActive,
                "A capture is already active for this tab.");
        }

        var maxMegabytes = Math.Clamp(request.MaxMb, MinCaptureMegabytes, MaxCaptureMegabytes);
        var safeName = SanitizeCaptureFileName(request.FileName);
        var directory = _storagePaths.CapturesDirectory;
        string path;
        try
        {
            Directory.CreateDirectory(directory);
            ApplyCurrentUserOnlyAcl(directory);
            path = Path.GetFullPath(Path.Combine(directory, safeName));
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or InvalidOperationException
            or ArgumentException)
        {
            return AgentResult<McpLogResult>.Fail(McpErrorCodes.StorageError, ex.Message);
        }

        var comparison = StringComparison.OrdinalIgnoreCase;
        var prefix = Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, comparison))
        {
            return AgentResult<McpLogResult>.Fail(
                McpErrorCodes.InvalidArgument,
                "The capture file name must not escape the captures directory.");
        }

        var recorder = new FileRecorderTap(CaptureTapId);
        try
        {
            await recorder
                .StartAsync(path, ParseRecordingFormat(request.Format), TextEncodingKind.Utf8, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StorageException)
        {
            await recorder.DisposeAsync().ConfigureAwait(false);
            return AgentResult<McpLogResult>.Fail(McpErrorCodes.StorageError, ex.Message);
        }

        tab.Session.AttachTap(recorder);
        tab.Capture = recorder;
        tab.CapturePath = path;
        tab.CaptureStartedUtc = DateTimeOffset.UtcNow;
        tab.CaptureMaxBytes = maxMegabytes * 1024L * 1024L;

        return AgentResult<McpLogResult>.Ok(new McpLogResult(
            tab.TabId,
            "capture_start",
            CaptureActive: true,
            FilePath: path,
            CaptureBytes: 0,
            CaptureDurationMs: 0));
    }

    private static async Task<AgentResult<McpLogResult>> StopCaptureAsync(HeadlessTab tab, CancellationToken cancellationToken)
    {
        if (tab.Capture is not { } recorder)
        {
            return AgentResult<McpLogResult>.Fail(
                McpErrorCodes.CaptureNotActive,
                "No capture is active for this tab.");
        }

        var bytes = recorder.WrittenBytes;
        var path = tab.CapturePath;
        var duration = DescribeDuration(tab);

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
            tab.Capture = null;
            tab.CapturePath = null;
            tab.CaptureStartedUtc = null;
            tab.CaptureMaxBytes = 0;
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
        var recorder = tab.Capture;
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
            tab.CaptureMaxBytes > 0 && bytes >= tab.CaptureMaxBytes
                ? "capture_status_limit_reached"
                : "capture_status",
            CaptureActive: recorder.IsRecording,
            FilePath: tab.CapturePath,
            CaptureBytes: bytes,
            CaptureDurationMs: DescribeDuration(tab)));
    }

}
