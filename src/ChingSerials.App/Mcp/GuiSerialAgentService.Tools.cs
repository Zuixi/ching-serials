using ChingSerials.App.Shell;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Mcp;

namespace ChingSerials.App.Mcp;

/// <summary>Tool implementations for M11.4: send/expect, sequences, waveform, pins, and logs.</summary>
public sealed partial class GuiSerialAgentService
{
    private const int MaxInlineSteps = 32;
    private const int NoteRateLimitPerSecond = 5;

    public async Task<AgentResult<McpSendResult>> SendAsync(
        McpRequestContext context,
        McpSendRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(request);

        using var decision = _policyGate.Evaluate(new McpPolicyRequest(
            "serial_send",
            McpCapability.Write,
            context.Transport,
            context.ConnectionId,
            context.ClientProcessId,
            TabId: request.TabId,
            IsBlockingWait: request.Expect is not null));
        if (!decision.Allowed)
        {
            return Denied<McpSendResult>(decision);
        }

        var tab = FindTab(request.TabId);
        if (tab is null)
        {
            return AgentResult<McpSendResult>.Fail(McpErrorCodes.TabNotFound, "The requested tab does not exist.");
        }

        if (tab is not ISessionWorkspace serial)
        {
            return AgentResult<McpSendResult>.Fail(
                McpErrorCodes.BusMonitorReadOnly,
                "Bus Monitor tabs are read-only for MCP.");
        }

        if (!TryBuildOutbound(request, out var sendRequest, out var wireBytes, out var failureCode, out var failureMessage))
        {
            return AgentResult<McpSendResult>.Fail(failureCode, failureMessage);
        }

        var settings = _settingsStore.Current;
        var config = serial.Session.CurrentConfig;
        if (wireBytes.Length > settings.MaxSendPayloadBytes)
        {
            return AgentResult<McpSendResult>.Fail(
                McpErrorCodes.PayloadTooLarge,
                "The encoded payload exceeds MaxSendPayloadBytes.");
        }

        if (WireTimeEstimator.IsPayloadTooSlow(wireBytes.Length, config))
        {
            return AgentResult<McpSendResult>.Fail(
                McpErrorCodes.PayloadTooLarge,
                "The payload would take longer than 30 seconds on the wire.");
        }

        if (request.Expect is { } expect
            && WireTimeEstimator.ExceedsExpectTotalBudget(wireBytes.Length, config, expect.TimeoutMs))
        {
            return AgentResult<McpSendResult>.Fail(
                McpErrorCodes.InvalidArgument,
                "The write plus expect timeout would exceed the 55 second budget.");
        }

        var framing = McpFramingInfo.FromOptions(serial.Session.FramingOptions);
        var wireMs = WireTimeEstimator.EstimateWireTimeMs(wireBytes.Length, config);

        try
        {
            if (request.Expect is null)
            {
                var result = await serial
                    .SendFromMcpAsync(sendRequest, wireBytes.Length, context, ct)
                    .ConfigureAwait(false);
                if (!result.Success)
                {
                    if (result.ErrorCode == McpErrorCodes.SendTimeout)
                    {
                        return AgentResult<McpSendResult>.FailWithValue(
                            result.ErrorCode,
                            result.Message ?? result.ErrorCode,
                            new McpSendResult(
                                TxSequenceId: 0,
                                BytesSent: 0,
                                WireMsEstimate: wireMs,
                                Matched: false,
                                TimedOut: true,
                                MatchedPreview: null,
                                Framing: framing),
                            result.ConflictSource);
                    }

                    return AgentResult<McpSendResult>.Fail(
                        result.ErrorCode,
                        result.Message ?? result.ErrorCode,
                        result.ConflictSource);
                }

                var outcome = result.Value;

                return AgentResult<McpSendResult>.Ok(new McpSendResult(
                    outcome.SequenceId,
                    outcome.BytesSent,
                    wireMs,
                    Matched: false,
                    TimedOut: false,
                    MatchedPreview: null,
                    framing));
            }

            if (!TryToExpectation(request.Expect, out var expectation, out var expectCode, out var expectMessage))
            {
                return AgentResult<McpSendResult>.Fail(expectCode, expectMessage);
            }

            var step = new SequenceStep(
                Id: "mcp-send",
                Name: "MCP send",
                Payload: request.Payload,
                Format: sendRequest.Format,
                Encoding: request.Encoding,
                LineEnding: sendRequest.LineEnding,
                ChecksumProviderId: request.ChecksumId,
                Expectation: expectation,
                DelayAfterMs: 0,
                OnFailure: SequenceFailurePolicy.Stop);
            var stepResult = await serial.SendAndExpectFromMcpAsync(step, context, ct).ConfigureAwait(false);
            if (!stepResult.Success)
            {
                if (stepResult.ErrorCode == McpErrorCodes.ExpectTimeout && stepResult.Value is { } timedOut)
                {
                    return AgentResult<McpSendResult>.FailWithValue(
                        stepResult.ErrorCode,
                        stepResult.Message ?? stepResult.ErrorCode,
                        new McpSendResult(
                            timedOut.TxSequenceId ?? 0,
                            timedOut.BytesSent,
                            wireMs,
                            Matched: false,
                            TimedOut: true,
                            MatchedPreview: null,
                            framing),
                        stepResult.ConflictSource);
                }

                return AgentResult<McpSendResult>.Fail(
                    stepResult.ErrorCode,
                    stepResult.Message ?? stepResult.ErrorCode,
                    stepResult.ConflictSource);
            }

            var value = stepResult.Value;

            return AgentResult<McpSendResult>.Ok(new McpSendResult(
                value.TxSequenceId ?? 0,
                value.BytesSent,
                wireMs,
                Matched: value.State == SequenceStepState.Passed,
                TimedOut: value.State == SequenceStepState.FailedTimeout,
                value.MatchedPreview,
                framing));
        }
        catch (OperationCanceledException)
        {
            return Cancelled<McpSendResult>(request.TabId);
        }
    }

    public async Task<AgentResult<McpRunSequenceResult>> RunSequenceAsync(
        McpRequestContext context,
        McpRunSequenceRequest request,
        IProgress<McpSequenceProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(request);

        using var decision = _policyGate.Evaluate(new McpPolicyRequest(
            "serial_run_sequence",
            McpCapability.Write,
            context.Transport,
            context.ConnectionId,
            context.ClientProcessId,
            TabId: request.TabId,
            IsBlockingWait: true));
        if (!decision.Allowed)
        {
            return Denied<McpRunSequenceResult>(decision);
        }

        var tab = FindTab(request.TabId);
        if (tab is null)
        {
            return AgentResult<McpRunSequenceResult>.Fail(
                McpErrorCodes.TabNotFound,
                "The requested tab does not exist.");
        }

        if (tab is not ISessionWorkspace serial)
        {
            return AgentResult<McpRunSequenceResult>.Fail(
                McpErrorCodes.BusMonitorReadOnly,
                "Bus Monitor tabs are read-only for MCP.");
        }

        if (request.TotalTimeoutMs is < 500 or > WireTimeEstimator.ExpectTotalBudgetMs)
        {
            return AgentResult<McpRunSequenceResult>.Fail(
                McpErrorCodes.InvalidArgument,
                "total_timeout_ms must be between 500 and 55000.");
        }

        if (!TryBuildSequence(
            request,
            serial.Session.CurrentConfig,
            out var sequence,
            out var failureCode,
            out var failureMessage))
        {
            return AgentResult<McpRunSequenceResult>.Fail(failureCode, failureMessage);
        }

        var totalTimeoutMs = request.TotalTimeoutMs;
        var inlineProgress = progress is null
            ? null
            : new InlineProgress<InteractiveSequenceStatus>(status => progress.Report(ToProgress(status)));

        try
        {
            var result = await serial
                .RunSequenceFromMcpAsync(sequence, inlineProgress, context, totalTimeoutMs, ct)
                .ConfigureAwait(false);

            if (!result.Success || result.Value is null)
            {
                if (string.Equals(result.ConflictSource, "total_timeout", StringComparison.Ordinal)
                    && result.Value is { } partial)
                {
                    var partialRun = ToRunResult(partial);
                    return AgentResult<McpRunSequenceResult>.Ok(partialRun with { Completed = false });
                }

                return AgentResult<McpRunSequenceResult>.Fail(
                    result.ErrorCode,
                    result.Message ?? result.ErrorCode,
                    result.ConflictSource);
            }

            return AgentResult<McpRunSequenceResult>.Ok(ToRunResult(result.Value));
        }
        catch (OperationCanceledException)
        {
            return Cancelled<McpRunSequenceResult>(request.TabId);
        }
    }

    public Task<AgentResult<McpWaveformSummaryResult>> GetWaveformSummaryAsync(
        McpRequestContext context,
        McpWaveformSummaryRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        using var decision = _policyGate.Evaluate(new McpPolicyRequest(
            "serial_waveform_summary",
            McpCapability.Read,
            context.Transport,
            context.ConnectionId,
            context.ClientProcessId,
            TabId: request.TabId));
        if (!decision.Allowed)
        {
            return Task.FromResult(Denied<McpWaveformSummaryResult>(decision));
        }

        var tab = FindTab(request.TabId);
        if (tab is null)
        {
            return Task.FromResult(AgentResult<McpWaveformSummaryResult>.Fail(
                McpErrorCodes.TabNotFound,
                "The requested tab does not exist."));
        }

        if (!tab.Waveform.IsEnabled)
        {
            return Task.FromResult(AgentResult<McpWaveformSummaryResult>.Fail(
                McpErrorCodes.NoWaveformParser,
                "No waveform parser is active on this tab."));
        }

        var channels = tab.Waveform.GetChannels();

        var windowSamples = Math.Clamp(request.WindowSamples, 1, 5_000);
        var maxPoints = Math.Clamp(request.MaxPoints, 0, 100);
        var requestedNames = request.Channels?
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var summaries = new List<McpWaveformChannelSummary>();
        foreach (var channel in channels)
        {
            if (requestedNames is { Count: > 0 }
                && !requestedNames.Contains(channel.Key)
                && !requestedNames.Contains(channel.DisplayName))
            {
                continue;
            }

            var samples = tab.Waveform.SnapshotChannel(channel.Index);
            var values = new double[Math.Min(samples.Count, windowSamples)];
            var start = Math.Max(0, samples.Count - windowSamples);
            for (var i = 0; i < values.Length; i++)
            {
                values[i] = samples[start + i].Value;
            }

            if (values.Length == 0)
            {
                summaries.Add(new McpWaveformChannelSummary(
                    channel.DisplayName,
                    SampleCount: 0,
                    Min: 0,
                    Max: 0,
                    Mean: 0,
                    Last: 0));
                continue;
            }

            var min = double.MaxValue;
            var max = double.MinValue;
            var sum = 0.0;
            foreach (var value in values)
            {
                min = Math.Min(min, value);
                max = Math.Max(max, value);
                sum += value;
            }

            IReadOnlyList<double>? points = null;
            if (maxPoints > 0)
            {
                var stride = Math.Max(1, (int)Math.Ceiling(values.Length / (double)maxPoints));
                var sampled = new List<double>(Math.Min(maxPoints, values.Length));
                for (var i = 0; i < values.Length && sampled.Count < maxPoints; i += stride)
                {
                    sampled.Add(values[i]);
                }

                points = sampled;
            }

            summaries.Add(new McpWaveformChannelSummary(
                channel.DisplayName,
                values.Length,
                min,
                max,
                sum / values.Length,
                values[^1],
                points));
        }

        return Task.FromResult(AgentResult<McpWaveformSummaryResult>.Ok(
            new McpWaveformSummaryResult(summaries)));
    }

    public async Task<AgentResult<PinControlResult>> ControlPinsAsync(
        McpRequestContext context,
        McpLineControlRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(request);

        using var decision = _policyGate.Evaluate(new McpPolicyRequest(
            "serial_control_pins",
            McpCapability.HardwareControl,
            context.Transport,
            context.ConnectionId,
            context.ClientProcessId,
            TabId: request.TabId));
        if (!decision.Allowed)
        {
            return Denied<PinControlResult>(decision);
        }

        var tab = FindTab(request.TabId);
        if (tab is null)
        {
            return AgentResult<PinControlResult>.Fail(
                McpErrorCodes.TabNotFound,
                "The requested tab does not exist.");
        }

        if (tab is not ISessionWorkspace serial)
        {
            return AgentResult<PinControlResult>.Fail(
                McpErrorCodes.BusMonitorReadOnly,
                "Bus Monitor tabs are read-only for MCP.");
        }

        try
        {
            return await serial.ControlLineFromMcpAsync(request, context, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Cancelled<PinControlResult>(request.TabId);
        }
    }

    public async Task<AgentResult<McpLogResult>> ExecuteLogAsync(
        McpRequestContext context,
        McpLogRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(request);

        var tab = FindTab(request.TabId);

        // Bus Monitor tabs are read-only for MCP, except serial_log(note) which only appends a
        // [MCP] marker into the merged store. Pass the real TabId with AllowOnBusMonitor so both
        // audit trails and PerTab authorization denials are recorded uniformly (Spec 12 §2.4).
        var isBusNote = request.Action == McpLogAction.Note && tab is IBusMonitorWorkspace;
        var capability = request.Action == McpLogAction.Note ? McpCapability.Write : McpCapability.Capture;
        using var decision = _policyGate.Evaluate(new McpPolicyRequest(
            "serial_log",
            capability,
            context.Transport,
            context.ConnectionId,
            context.ClientProcessId,
            TabId: request.TabId,
            AllowOnBusMonitor: isBusNote));
        if (!decision.Allowed)
        {
            return Denied<McpLogResult>(decision);
        }

        if (tab is null)
        {
            return AgentResult<McpLogResult>.Fail(McpErrorCodes.TabNotFound, "The requested tab does not exist.");
        }

        try
        {
            switch (request.Action)
            {
                case McpLogAction.Note:
                    return await ExecuteNoteAsync(tab, request, ct).ConfigureAwait(false);

                case McpLogAction.CaptureStart:
                    {
                        var result = await _captures.StartAsync(request, ct).ConfigureAwait(false);
                        if (result.Success)
                        {
                            _notifier.NotifySessionsChanged();
                        }

                        return result;
                    }

                case McpLogAction.CaptureStop:
                    {
                        var result = await _captures.StopAsync(request.TabId, ct).ConfigureAwait(false);
                        _notifier.NotifySessionsChanged();
                        return result;
                    }

                case McpLogAction.CaptureStatus:
                    return _captures.GetStatus(request.TabId);

                default:
                    return AgentResult<McpLogResult>.Fail(
                        McpErrorCodes.InvalidArgument,
                        "Unknown log action.");
            }
        }
        catch (OperationCanceledException)
        {
            return Cancelled<McpLogResult>(request.TabId);
        }
    }

    private async Task<AgentResult<McpLogResult>> ExecuteNoteAsync(
        ITabWorkspaceBase tab,
        McpLogRequest request,
        CancellationToken ct)
    {
        var text = StripControlCharacters(request.Text);
        if (text.Length is < 1 or > 200)
        {
            return AgentResult<McpLogResult>.Fail(
                McpErrorCodes.InvalidArgument,
                "A note requires text of 1-200 characters.");
        }

        if (!TryPassNoteRateLimit(request.TabId))
        {
            return AgentResult<McpLogResult>.Fail(
                McpErrorCodes.RateLimited,
                "Agent notes are limited to 5 per second per tab.");
        }

        var result = tab switch
        {
            ISessionWorkspace serial => await serial.AppendMcpNoteAsync(text, ct).ConfigureAwait(false),
            IBusMonitorWorkspace bus => await bus.AppendMcpNoteAsync(text, ct).ConfigureAwait(false),
            _ => AgentResult<long>.Fail(McpErrorCodes.TabNotFound, "The requested tab does not exist."),
        };

        if (!result.Success)
        {
            return AgentResult<McpLogResult>.Fail(
                result.ErrorCode,
                result.Message ?? result.ErrorCode);
        }

        var markerId = result.Value;

        return AgentResult<McpLogResult>.Ok(new McpLogResult(
            request.TabId,
            "note",
            MarkerSequenceId: markerId,
            CaptureActive: _captures.IsActive(request.TabId)));
    }

    private bool TryPassNoteRateLimit(Guid tabId)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_noteGate)
        {
            if (!_noteCalls.TryGetValue(tabId, out var calls))
            {
                calls = new Queue<DateTimeOffset>();
                _noteCalls[tabId] = calls;
            }

            var cutoff = now - TimeSpan.FromSeconds(1);
            while (calls.Count > 0 && calls.Peek() <= cutoff)
            {
                calls.Dequeue();
            }

            if (calls.Count >= NoteRateLimitPerSecond)
            {
                return false;
            }

            calls.Enqueue(now);
            return true;
        }
    }
}
