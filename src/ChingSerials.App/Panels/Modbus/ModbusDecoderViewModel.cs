using System.Collections.Concurrent;
using System.Collections.ObjectModel;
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

public sealed record ModbusDecodedItemViewModel(
    long SequenceId,
    string TimestampText,
    string DirectionBadge,
    string SlaveBadge,
    string FunctionBadge,
    string CrcBadge,
    bool IsError,
    string Summary,
    string RawHex);

/// <summary>
/// Shared passive Modbus RTU frame decoder ViewModel used by both the Serial-tab Modbus panel
/// and the strictly-passive Bus Monitor Modbus decoder drawer. Holds a consumer lease only while
/// visible so closed/hidden views incur zero decoding overhead, and appends new frames incrementally.
/// </summary>
public sealed partial class ModbusDecoderViewModel : ObservableObject,
    IRecipient<BusChannelAliasesChangedMessage>,
    IDisposable
{
    private const int MaxDisplayedRows = 300;

    private readonly ITabWorkspaceBase _workspace;
    private readonly ILocalizationService _localization;
    private readonly IUiDispatcher _dispatcher;
    private readonly IMessenger _messenger;
    private readonly ConcurrentQueue<ModbusDecodedFrame> _pendingFrames = new();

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

        Items = new ObservableCollection<ModbusDecodedItemViewModel>();
        _workspace.ModbusDecoder.FrameDecoded += OnFrameDecoded;
        _workspace.ModbusDecoder.Cleared += OnDecoderCleared;
        _localization.LanguageChanged += OnLanguageChanged;
        _messenger.Register<BusChannelAliasesChangedMessage>(this);
    }

    public ObservableCollection<ModbusDecodedItemViewModel> Items { get; }

    public bool IsFilterAll => ActiveFilter == ModbusDecoderFilter.All;

    public bool IsFilterValid => ActiveFilter == ModbusDecoderFilter.ValidOnly;

    public bool IsFilterErrors => ActiveFilter == ModbusDecoderFilter.ErrorsOnly;

    public void Activate()
    {
        if (_disposed)
        {
            return;
        }

        _consumerLease ??= _workspace.ModbusDecoder.AcquireConsumer();

        if (!_backfilled)
        {
            _backfilled = true;
            var recent = new List<DataFrame>(ModbusDecoderTap.DefaultCapacity);
            if (_workspace.Frames.CopyLatest(recent, ModbusDecoderTap.DefaultCapacity) > 0)
            {
                _workspace.ModbusDecoder.Backfill(recent, ResolveActiveBaudRate());
            }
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

            Items.Clear();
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
        var addedAny = false;
        while (_pendingFrames.TryDequeue(out var frame))
        {
            var isErr = IsFrameError(frame);
            _totalCount = Math.Min(_totalCount + 1, ModbusDecoderTap.DefaultCapacity);
            if (isErr)
            {
                _errorCount++;
            }

            if (MatchesFilter(isErr))
            {
                Items.Insert(0, Project(frame, isErr));
                while (Items.Count > MaxDisplayedRows)
                {
                    Items.RemoveAt(Items.Count - 1);
                }
            }

            addedAny = true;
        }

        if (addedAny)
        {
            HasItems = Items.Count > 0;
            CountSummaryText = _localization.Format("Modbus_DecoderCountFormat", _totalCount, _errorCount);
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

        Items.Clear();
        for (var i = 0; i < filtered.Count; i++)
        {
            Items.Add(filtered[i]);
        }

        _totalCount = all.Count;
        _errorCount = errorCount;
        HasItems = Items.Count > 0;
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
        var kindTag = frame.Kind switch
        {
            ModbusFrameKind.Request => _localization.GetString("Modbus_KindReq"),
            ModbusFrameKind.Response => _localization.GetString("Modbus_KindResp"),
            ModbusFrameKind.Exception => _localization.GetString("Modbus_KindException"),
            ModbusFrameKind.Unsupported => _localization.GetString("Modbus_KindUnsupported"),
            ModbusFrameKind.Malformed => _localization.GetString("Modbus_KindMalformed"),
            _ => string.Empty,
        };
        var summary = string.IsNullOrEmpty(kindTag) ? frame.Summary : $"{kindTag} · {frame.Summary}";
        var spacedHex = FormatSpacedHex(Convert.ToHexString(frame.RawBytes));

        return new ModbusDecodedItemViewModel(
            frame.SequenceId,
            frame.Timestamp.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture),
            dirBadge,
            slaveBadge,
            fcBadge,
            crcBadge,
            isError,
            summary,
            spacedHex);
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

    private static string FormatSpacedHex(string compactHex)
    {
        if (compactHex.Length <= 2)
        {
            return compactHex;
        }

        var byteCount = compactHex.Length / 2;
        return string.Create((byteCount * 3) - 1, compactHex, static (span, src) =>
        {
            var dst = 0;
            for (var i = 0; i < src.Length; i += 2)
            {
                if (i > 0)
                {
                    span[dst++] = ' ';
                }

                span[dst++] = src[i];
                span[dst++] = src[i + 1];
            }
        });
    }
}
