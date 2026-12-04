using System.Diagnostics;
using System.Threading.Channels;

namespace ChingSerials.Core.Waveform;

public sealed partial class WaveformTap : IWaveformEngine
{
    public const int IngressChannelCapacity = 1024;
    private const double SameTimestampMicroStepSeconds = 1e-6;
    private const double MaxInterpolationSpanSeconds = 0.25;
    private const int RoutineStatusNotifyIntervalMs = 250;

    private readonly Channel<WaveformQueuedFrame> _channel;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _workerTask;

    // Strict lock ordering whenever both locks are acquired: _channelsLock -> _stateLock.
    private readonly Lock _channelsLock = new();
    private readonly Lock _stateLock = new();

    private readonly Dictionary<WaveformProtocolKind, IWaveformParser> _parsers;
    private readonly List<WaveformChannelBuffer> _channels = new(IWaveformEngine.MaxChannels);
    private readonly Dictionary<string, WaveformChannelBuffer> _channelByKey = new(StringComparer.Ordinal);
    private readonly List<ParsedChannelValue> _pendingValuesScratch = new(64);
    private readonly List<PendingRowRange> _pendingRowRangesScratch = new(32);

    private WaveformParserOptions _options = new();
    private int _capacityPerChannel = IWaveformEngine.DefaultCapacityPerChannel;
    private int _configEpoch;
    private int _clearEpoch;
    private int _discontinuityEpoch;
    private bool _disabledAfterData;
    private long _ingressSeq;
    private long _epochBaseIngressSeq;
    private long _sampleRowSeq;
    private long _totalRowsParsed;
    private long _rejectedNonFiniteCount;
    private long _resyncCount;
    private long _droppedFramesCount;
    private string? _lastParserError;

    private bool _isEnabled;
    private bool _disposed;

    // Worker-only state (touched exclusively by RunWorkerAsync).
    private IWaveformParser _activeParser;
    private int _workerConfigEpoch = -1;
    private int _workerClearEpoch = -1;
    private int _workerDiscontinuityEpoch;
    private long _lastConsumedIngressSeq;
    private long _lastParserRejectedSnapshot;
    private long _lastParserResyncSnapshot;
    private long _lastRoutineStatusNotifyTick;
    private DateTimeOffset? _captureStartTimestamp;
    private double _prevFrameTimestampSeconds;
    private double _lastSampleTimestampSeconds;
    private bool _hasPreviousFrameTimestamp;

    public WaveformTap(int channelCapacity = IngressChannelCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channelCapacity);

        _parsers = new Dictionary<WaveformProtocolKind, IWaveformParser>
        {
            [WaveformProtocolKind.CsvFireWater] = new CsvFireWaterWaveformParser(),
            [WaveformProtocolKind.KeyValueRegex] = new KeyValueRegexWaveformParser(),
            [WaveformProtocolKind.JustFloat] = new JustFloatWaveformParser(),
        };

        _activeParser = _parsers[_options.Protocol];
        _channel = Channel.CreateBounded<WaveformQueuedFrame>(new BoundedChannelOptions(channelCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });

        _workerTask = Task.Run(() => RunWorkerAsync(_disposeCts.Token), CancellationToken.None);
    }

    public string Id => "waveform";

    public bool IsEnabled
    {
        get => Volatile.Read(ref _isEnabled);
        set
        {
            var changed = false;
            lock (_stateLock)
            {
                if (_isEnabled != value)
                {
                    if (!value)
                    {
                        if (_ingressSeq > _epochBaseIngressSeq)
                        {
                            _disabledAfterData = true;
                        }
                    }
                    else if (_disabledAfterData)
                    {
                        _disabledAfterData = false;
                        _discontinuityEpoch++;
                    }

                    _isEnabled = value;
                    changed = true;
                }
            }

            if (changed)
            {
                RaiseStatusChanged();
            }
        }
    }

    public WaveformParserOptions Options
    {
        get
        {
            lock (_stateLock)
            {
                return _options;
            }
        }
    }

    public int CapacityPerChannel
    {
        get
        {
            lock (_channelsLock)
            {
                return _capacityPerChannel;
            }
        }
    }

    public WaveformEngineStatus Status
    {
        get
        {
            lock (_channelsLock)
            {
                var channelCount = _channels.Count;
                lock (_stateLock)
                {
                    return new WaveformEngineStatus(
                        IsActive: _isEnabled,
                        ActiveProtocol: _options.Protocol,
                        ChannelCount: channelCount,
                        TotalRowsParsed: Volatile.Read(ref _totalRowsParsed),
                        RejectedNonFiniteCount: Volatile.Read(ref _rejectedNonFiniteCount),
                        ResyncCount: Volatile.Read(ref _resyncCount),
                        DroppedFramesCount: Volatile.Read(ref _droppedFramesCount),
                        LastParserError: _lastParserError);
                }
            }
        }
    }

    public event EventHandler<WaveformEngineStatus>? StatusChanged;

    public event EventHandler? ChannelsChanged;

    public void OnFrame(in DataFrame frame)
    {
        if (!Volatile.Read(ref _isEnabled) || Volatile.Read(ref _disposed))
        {
            return;
        }

        if (frame.Direction == FrameDirection.Tx)
        {
            return;
        }

        long tapIngressSeq;
        int configEpoch;
        int clearEpoch;
        int discontinuityEpoch;
        lock (_stateLock)
        {
            if (!_isEnabled || _disposed)
            {
                return;
            }

            if (_options.SourceChannelFilter != 0 && frame.ChannelId != _options.SourceChannelFilter)
            {
                return;
            }

            tapIngressSeq = ++_ingressSeq;
            configEpoch = _configEpoch;
            clearEpoch = _clearEpoch;
            discontinuityEpoch = _discontinuityEpoch;
        }

        _channel.Writer.TryWrite(new WaveformQueuedFrame(
            tapIngressSeq,
            configEpoch,
            clearEpoch,
            discontinuityEpoch,
            frame));
    }

    public void Configure(WaveformParserOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        string? validationError = null;
        if (options.Protocol == WaveformProtocolKind.KeyValueRegex)
        {
            KeyValueRegexWaveformParser.ValidateCustomPattern(options.CustomRegexPattern, out validationError);
        }

        lock (_stateLock)
        {
            _options = options;
            _lastParserError = validationError;
            _disabledAfterData = false;
            Volatile.Write(ref _configEpoch, _configEpoch + 1);
            _epochBaseIngressSeq = _ingressSeq;
        }

        RaiseStatusChanged();
    }

    public void SetCapacity(int samplesPerChannel)
    {
        var clamped = WaveformChannelBuffer.ClampCapacity(samplesPerChannel);

        lock (_channelsLock)
        {
            if (_capacityPerChannel == clamped)
            {
                return;
            }

            _capacityPerChannel = clamped;
            for (var i = 0; i < _channels.Count; i++)
            {
                _channels[i].SetCapacity(clamped);
            }
        }
    }

    public bool RenameChannel(int channelIndex, string displayName)
    {
        WaveformChannelBuffer? channel;
        lock (_channelsLock)
        {
            if (channelIndex < 0 || channelIndex >= _channels.Count)
            {
                return false;
            }

            channel = _channels[channelIndex];
        }

        channel.Rename(displayName);
        ChannelsChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public IReadOnlyList<WaveformChannelInfo> GetChannels()
    {
        WaveformChannelBuffer[] snapshot;
        lock (_channelsLock)
        {
            if (_channels.Count == 0)
            {
                return [];
            }

            snapshot = [.. _channels];
        }

        var result = new WaveformChannelInfo[snapshot.Length];
        for (var i = 0; i < snapshot.Length; i++)
        {
            result[i] = snapshot[i].GetInfo();
        }

        return result;
    }

    public int CopyOrderedWindow(int channelIndex, Span<double> xs, Span<double> ys, out long latestSampleSeq) =>
        CopyOrderedWindow(channelIndex, xs, ys, WaveformXAxisMode.TimeSeconds, out latestSampleSeq);

    public int CopyOrderedWindow(
        int channelIndex,
        Span<double> xs,
        Span<double> ys,
        WaveformXAxisMode xAxisMode,
        out long latestSampleSeq)
    {
        WaveformChannelBuffer? channel;
        lock (_channelsLock)
        {
            if (channelIndex < 0 || channelIndex >= _channels.Count)
            {
                latestSampleSeq = 0;
                return 0;
            }

            channel = _channels[channelIndex];
        }

        return channel.CopyOrderedWindow(xs, ys, xAxisMode, out latestSampleSeq);
    }

    public IReadOnlyList<WaveformSamplePoint> SnapshotChannel(int channelIndex)
    {
        WaveformChannelBuffer? channel;
        lock (_channelsLock)
        {
            if (channelIndex < 0 || channelIndex >= _channels.Count)
            {
                return [];
            }

            channel = _channels[channelIndex];
        }

        return channel.Snapshot();
    }

    public Task ExportCsvAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        string[] headers;
        IReadOnlyList<WaveformSamplePoint>[] snapshots;

        lock (_channelsLock)
        {
            var channelCount = _channels.Count;
            headers = new string[channelCount];
            snapshots = new IReadOnlyList<WaveformSamplePoint>[channelCount];
            for (var i = 0; i < channelCount; i++)
            {
                headers[i] = _channels[i].DisplayName;
                snapshots[i] = _channels[i].Snapshot();
            }
        }

        return WaveformCsvExporter.ExportAsync(filePath, headers, snapshots, ct);
    }

    public void Clear()
    {
        bool hadChannels;
        lock (_channelsLock)
        {
            hadChannels = _channels.Count > 0;
            _channels.Clear();
            _channelByKey.Clear();

            lock (_stateLock)
            {
                Volatile.Write(ref _clearEpoch, _clearEpoch + 1);
                _epochBaseIngressSeq = _ingressSeq;
                _disabledAfterData = false;
                Volatile.Write(ref _totalRowsParsed, 0);
                Volatile.Write(ref _rejectedNonFiniteCount, 0);
                Volatile.Write(ref _resyncCount, 0);
                Volatile.Write(ref _droppedFramesCount, 0);
            }
        }

        if (hadChannels)
        {
            ChannelsChanged?.Invoke(this, EventArgs.Empty);
        }

        RaiseStatusChanged();
    }

    internal async Task DrainAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sentinel = new WaveformQueuedFrame(0, 0, 0, 0, default, tcs);

        try
        {
            await _channel.Writer.WriteAsync(sentinel, linkedCts.Token);
            await tcs.Task.WaitAsync(linkedCts.Token);
        }
        catch (ChannelClosedException)
        {
            // Disposed while draining.
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // Disposed while draining.
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _isEnabled = false;
        }

        _channel.Writer.TryComplete();
        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        try
        {
            await _workerTask;
        }
        catch (OperationCanceledException)
        {
            // Expected during disposal.
        }
        finally
        {
            _disposeCts.Dispose();
        }
    }

    private void RaiseStatusChanged()
    {
        var handler = StatusChanged;
        if (handler is not null)
        {
            handler(this, Status);
            _lastRoutineStatusNotifyTick = Stopwatch.GetTimestamp();
        }
    }

    private void RaiseRoutineStatusChangedThrottled()
    {
        var handler = StatusChanged;
        if (handler is null)
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var elapsedMs = (now - _lastRoutineStatusNotifyTick) * 1000.0 / Stopwatch.Frequency;
        if (elapsedMs >= RoutineStatusNotifyIntervalMs)
        {
            _lastRoutineStatusNotifyTick = now;
            handler(this, Status);
        }
    }

    private readonly record struct WaveformQueuedFrame(
        long TapIngressSeq,
        int ConfigEpoch,
        int ClearEpoch,
        int DiscontinuityEpoch,
        DataFrame Frame,
        TaskCompletionSource? DrainSignal = null);

    private readonly record struct PendingRowRange(int Offset, int Count);
}
