using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Modbus;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Windows.ApplicationModel.DataTransfer;

namespace ChingSerials.App.Panels.Modbus;

public enum ModbusDecoderFilter : byte
{
    All = 0,
    ValidOnly = 1,
    ErrorsOnly = 2,
}

public sealed class ModbusDecodedItemViewModel(
    long sequenceId,
    string timestampText,
    string directionBadge,
    string slaveBadge,
    string functionBadge,
    string crcBadge,
    bool isError,
    string summary,
    byte[] rawBytes)
{
    private readonly byte[] _rawBytes = rawBytes;
    private string? _rawHex;

    public long SequenceId { get; } = sequenceId;

    public string TimestampText { get; } = timestampText;

    public string DirectionBadge { get; } = directionBadge;

    public string SlaveBadge { get; } = slaveBadge;

    public string FunctionBadge { get; } = functionBadge;

    public string CrcBadge { get; } = crcBadge;

    public bool IsError { get; } = isError;

    public string Summary { get; } = summary;

    /// <summary>
    /// Lazily formatted in a single pass from <see cref="_rawBytes"/> when a virtualized row is
    /// realized or copied, avoiding double hex allocations and off-screen string churn.
    /// </summary>
    public string RawHex => _rawHex ??= FormatSpacedHex(_rawBytes);

    private static string FormatSpacedHex(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return string.Empty;
        }

        return string.Create((bytes.Length * 3) - 1, bytes, static (span, src) =>
        {
            const string Hex = "0123456789ABCDEF";
            var dst = 0;
            for (var i = 0; i < src.Length; i++)
            {
                if (i > 0)
                {
                    span[dst++] = ' ';
                }

                var b = src[i];
                span[dst++] = Hex[b >> 4];
                span[dst++] = Hex[b & 0x0F];
            }
        });
    }
}

/// <summary>
/// Shared passive Modbus RTU frame decoder ViewModel used by both the Serial-tab Modbus panel
/// and the strictly-passive Bus Monitor Modbus decoder drawer. Holds a consumer lease only while
/// visible so closed/hidden views incur zero decoding overhead, runs historical backfill off the
/// UI thread, and drains live frames in bounded per-tick batches.
/// </summary>
public sealed partial class ModbusDecoderViewModel : ObservableObject,
    IRecipient<BusChannelAliasesChangedMessage>,
    IDisposable
{
    private const int MaxDisplayedRows = 300;
    private const int MaxFramesPerTick = 64;

    private readonly ITabWorkspaceBase _workspace;
    private readonly ILocalizationService _localization;
    private readonly IUiDispatcher _dispatcher;
    private readonly IMessenger _messenger;
    private readonly ConcurrentQueue<ModbusDecodedFrame> _pendingFrames = new();
    private readonly List<ModbusDecodedItemViewModel> _drainBatch = new(MaxFramesPerTick);
    private readonly BatchObservableCollection<ModbusDecodedItemViewModel> _items = [];

    private IDisposable? _consumerLease;
    private int _drainScheduled;
    private int _totalCount;
    private int _errorCount;
    private bool _backfilled;
    private bool _disposed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFilterAll))]
    [NotifyPropertyChangedFor(nameof(IsFilterValid))]
    [NotifyPropertyChangedFor(nameof(IsFilterErrors))]
    public partial ModbusDecoderFilter ActiveFilter { get; set; } = ModbusDecoderFilter.All;

    [ObservableProperty]
    public partial string CountSummaryText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasItems { get; set; }

    public ModbusDecoderViewModel(
        ITabWorkspaceBase workspace,
        ILocalizationService localization,
        IUiDispatcher dispatcher,
        IMessenger messenger)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(messenger);

        _workspace = workspace;
        _localization = localization;
        _dispatcher = dispatcher;
        _messenger = messenger;

        _workspace.ModbusDecoder.FrameDecoded += OnFrameDecoded;
        _workspace.ModbusDecoder.Cleared += OnDecoderCleared;
        _localization.LanguageChanged += OnLanguageChanged;
        _messenger.Register<BusChannelAliasesChangedMessage>(this);
    }

    public ObservableCollection<ModbusDecodedItemViewModel> Items => _items;

    public bool IsFilterAll => ActiveFilter == ModbusDecoderFilter.All;

    public bool IsFilterValid => ActiveFilter == ModbusDecoderFilter.ValidOnly;

    public bool IsFilterErrors => ActiveFilter == ModbusDecoderFilter.ErrorsOnly;

    public void Activate()
    {
        if (_disposed)
        {
            return;
        }

        // Acquire live consumer FIRST so no frame arriving mid-activation is ever missed (N4);
        // Backfill deduplicates against _firstLiveTimestamp and runs off the UI thread (P7).
        _consumerLease ??= _workspace.ModbusDecoder.AcquireConsumer();

        List<DataFrame>? snapshot = null;
        if (!_backfilled)
        {
            _backfilled = true;
            var recent = new List<DataFrame>(ModbusDecoderTap.DefaultCapacity);
            if (_workspace.Frames.CopyLatest(recent, ModbusDecoderTap.DefaultCapacity) > 0)
            {
                snapshot = recent;
            }
        }

        if (snapshot is not null)
        {
            var baudRate = ResolveActiveBaudRate();
            RunBackfillAsync(snapshot, baudRate).Forget();
            return;
        }

        DrainPendingQueueDiscard();
        RebuildVisibleItems();
    }

    public void Deactivate()
    {
        var lease = Interlocked.Exchange(ref _consumerLease, null);
        lease?.Dispose();
    }

    [RelayCommand]
    private void SetFilterAll()
    {
        ActiveFilter = ModbusDecoderFilter.All;
        RebuildVisibleItems();
    }

    [RelayCommand]
    private void SetFilterValid()
    {
        ActiveFilter = ModbusDecoderFilter.ValidOnly;
        RebuildVisibleItems();
    }

    [RelayCommand]
    private void SetFilterErrors()
    {
        ActiveFilter = ModbusDecoderFilter.ErrorsOnly;
        RebuildVisibleItems();
    }

    [RelayCommand]
    private void Clear() => _workspace.ModbusDecoder.Clear();

    public static void CopyHex(ModbusDecodedItemViewModel? item)
    {
        if (item is null || string.IsNullOrEmpty(item.RawHex))
        {
            return;
        }

        try
        {
            var package = new DataPackage();
            package.SetText(item.RawHex);
            Clipboard.SetContent(package);
        }
        catch (Exception)
        {
            // Clipboard access can transiently fail when locked by another process.
        }
    }

    public void Receive(BusChannelAliasesChangedMessage message) =>
        _dispatcher.Enqueue(() =>
        {
            if (!_disposed)
            {
                RebuildVisibleItems();
            }
        });

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Deactivate();
        _workspace.ModbusDecoder.FrameDecoded -= OnFrameDecoded;
        _workspace.ModbusDecoder.Cleared -= OnDecoderCleared;
        _localization.LanguageChanged -= OnLanguageChanged;
        _messenger.UnregisterAll(this);
    }

    private async Task RunBackfillAsync(List<DataFrame> snapshot, int baudRate)
    {
        try
        {
            await Task.Run(() => _workspace.ModbusDecoder.Backfill(snapshot, baudRate)).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (_disposed)
        {
            return;
        }

        _dispatcher.Enqueue(() =>
        {
            if (!_disposed && _consumerLease is not null)
            {
                DrainPendingQueueDiscard();
                RebuildVisibleItems();
            }
        });
    }

    private void OnFrameDecoded(object? sender, ModbusDecodedFrame frame)
    {
        if (_disposed || _consumerLease is null)
        {
            return;
        }

        _pendingFrames.Enqueue(frame);
        ScheduleIncrementalDrain();
    }

    private void OnDecoderCleared(object? sender, EventArgs e)
    {
        DrainPendingQueueDiscard();
        _dispatcher.Enqueue(() =>
        {
            if (_disposed)
            {
                return;
            }

            _items.Clear();
            _totalCount = 0;
            _errorCount = 0;
            HasItems = false;
            CountSummaryText = _localization.Format("Modbus_DecoderCountFormat", 0, 0);
        });
    }

    private void OnLanguageChanged(object? sender, string e) =>
        _dispatcher.Enqueue(() =>
        {
            if (!_disposed)
            {
                RebuildVisibleItems();
            }
        });

    private void ScheduleIncrementalDrain()
    {
        if (_disposed || Interlocked.Exchange(ref _drainScheduled, 1) != 0)
        {
            return;
        }

        _dispatcher.Enqueue(() =>
        {
            Interlocked.Exchange(ref _drainScheduled, 0);
            if (!_disposed)
            {
                DrainPendingIncrementally();
            }
        });
    }

    private void DrainPendingIncrementally()
    {
        _drainBatch.Clear();
        var processed = 0;

        while (processed < MaxFramesPerTick && _pendingFrames.TryDequeue(out var frame))
        {
            processed++;
            var isErr = IsFrameError(frame);
            _totalCount = Math.Min(_totalCount + 1, ModbusDecoderTap.DefaultCapacity);
            if (isErr)
            {
                _errorCount++;
            }

            if (MatchesFilter(isErr))
            {
                _drainBatch.Add(Project(frame, isErr));
            }
        }

        if (_drainBatch.Count > 0)
        {
            // _drainBatch is oldest-to-newest; reverse in place so newest is at index 0.
            _drainBatch.Reverse();
            _items.PrependBatch(_drainBatch, MaxDisplayedRows);
        }

        if (processed > 0)
        {
            HasItems = _items.Count > 0;
            CountSummaryText = _localization.Format("Modbus_DecoderCountFormat", _totalCount, _errorCount);
        }

        // Yield between bounded batches if more frames queued while we were draining.
        if (!_pendingFrames.IsEmpty && !_disposed)
        {
            ScheduleIncrementalDrain();
        }
    }

    private void DrainPendingQueueDiscard()
    {
        while (_pendingFrames.TryDequeue(out _))
        {
        }
    }

    private void RebuildVisibleItems()
    {
        var all = _workspace.ModbusDecoder.GetFrames();
        var filtered = new List<ModbusDecodedItemViewModel>(Math.Min(all.Count, MaxDisplayedRows));
        var errorCount = 0;

        for (var i = all.Count - 1; i >= 0; i--)
        {
            var frame = all[i];
            var isErr = IsFrameError(frame);
            if (isErr)
            {
                errorCount++;
            }

            if (MatchesFilter(isErr) && filtered.Count < MaxDisplayedRows)
            {
                filtered.Add(Project(frame, isErr));
            }
        }

        _items.ReplaceAll(filtered);
        _totalCount = all.Count;
        _errorCount = errorCount;
        HasItems = _items.Count > 0;
        CountSummaryText = _localization.Format("Modbus_DecoderCountFormat", _totalCount, _errorCount);
    }

    private bool MatchesFilter(bool isError) => ActiveFilter switch
    {
        ModbusDecoderFilter.ValidOnly => !isError,
        ModbusDecoderFilter.ErrorsOnly => isError,
        _ => true,
    };

    private static bool IsFrameError(ModbusDecodedFrame frame) =>
        !frame.IsCrcValid || frame.Kind is ModbusFrameKind.Exception or ModbusFrameKind.InvalidCrc or ModbusFrameKind.Malformed;

    private ModbusDecodedItemViewModel Project(ModbusDecodedFrame frame, bool isError)
    {
        var dirBadge = ResolveDirectionBadge(frame);
        var slaveBadge = string.Create(CultureInfo.InvariantCulture, $"#{frame.SlaveId}");
        var fcBadge = frame.Kind == ModbusFrameKind.Exception
            ? string.Create(CultureInfo.InvariantCulture, $"EX{frame.FunctionCodeRaw:X2}")
            : string.Create(CultureInfo.InvariantCulture, $"FC{frame.FunctionCodeRaw:X2}");
        var crcBadge = frame.IsCrcValid
            ? _localization.GetString("Modbus_CrcOk")
            : _localization.GetString("Modbus_CrcErr");
        var summary = ModbusTextFormatter.FormatFrameSummary(_localization, frame);

        return new ModbusDecodedItemViewModel(
            frame.SequenceId,
            frame.Timestamp.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture),
            dirBadge,
            slaveBadge,
            fcBadge,
            crcBadge,
            isError,
            summary,
            frame.RawBytes);
    }

    private string ResolveDirectionBadge(ModbusDecodedFrame frame)
    {
        if (_workspace is IBusMonitorWorkspace bus)
        {
            return frame.ChannelId switch
            {
                BusChannelIds.ChannelA => bus.AliasA,
                BusChannelIds.ChannelB => bus.AliasB,
                _ => "RX",
            };
        }

        return frame.Direction == FrameDirection.Tx ? "TX" : "RX";
    }

    private int ResolveActiveBaudRate() => _workspace switch
    {
        ISessionWorkspace serial => serial.Session.CurrentConfig.BaudRate,
        IBusMonitorWorkspace bus => bus.SharedOrChannelAConfig.BaudRate,
        _ => 115200,
    };

    private sealed class BatchObservableCollection<T> : ObservableCollection<T>
    {
        private const int IncrementalInsertThreshold = 8;

        private static readonly PropertyChangedEventArgs _countChanged = new("Count");
        private static readonly PropertyChangedEventArgs _indexerChanged = new("Item[]");
        private static readonly NotifyCollectionChangedEventArgs _resetArgs = new(NotifyCollectionChangedAction.Reset);

        public void ReplaceAll(List<T> items)
        {
            CheckReentrancy();
            Items.Clear();
            for (var i = 0; i < items.Count; i++)
            {
                Items.Add(items[i]);
            }

            OnPropertyChanged(_countChanged);
            OnPropertyChanged(_indexerChanged);
            OnCollectionChanged(_resetArgs);
        }

        public void PrependBatch(List<T> newestFirst, int maxCount)
        {
            if (newestFirst.Count == 0)
            {
                return;
            }

            // Use incremental Insert(0) for normal polling/interactive batches (<= 8 frames/tick)
            // so ItemsRepeater preserves viewport scroll/realized items without a full Reset rebuild;
            // fall back to a single Reset only for heavy bursts.
            if (newestFirst.Count <= IncrementalInsertThreshold)
            {
                for (var i = newestFirst.Count - 1; i >= 0; i--)
                {
                    Insert(0, newestFirst[i]);
                }

                while (Count > maxCount)
                {
                    RemoveAt(Count - 1);
                }

                return;
            }

            CheckReentrancy();
            var keepOld = Math.Max(0, maxCount - newestFirst.Count);
            var existingToKeep = Math.Min(Items.Count, keepOld);
            var merged = new List<T>(Math.Min(maxCount, newestFirst.Count + existingToKeep));

            var addCount = Math.Min(newestFirst.Count, maxCount);
            for (var i = 0; i < addCount; i++)
            {
                merged.Add(newestFirst[i]);
            }

            for (var i = 0; i < existingToKeep; i++)
            {
                merged.Add(Items[i]);
            }

            Items.Clear();
            for (var i = 0; i < merged.Count; i++)
            {
                Items.Add(merged[i]);
            }

            OnPropertyChanged(_countChanged);
            OnPropertyChanged(_indexerChanged);
            OnCollectionChanged(_resetArgs);
        }
    }
}
