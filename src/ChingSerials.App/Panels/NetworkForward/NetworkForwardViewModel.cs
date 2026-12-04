using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Forwarding;
using ChingSerials.Core.Session;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Dispatching;

namespace ChingSerials.App.Panels.NetworkForward;

/// <summary>
/// Drives the Network Forwarding panel. The engine is always obtained through
/// <see cref="ISessionWorkspace.Forwarder"/> (one instance per tab); resolving
/// <see cref="IPortForwarderEngine"/> from DI here would create a second engine with its own
/// sockets and counters. Nothing is ever started on construction or after loading the store.
/// </summary>
public sealed partial class NetworkForwardViewModel : ObservableObject, IDisposable
{
    private const int StatusThrottleMs = 80;
    private const int RateDecayCheckMs = 1000;

    private readonly ISessionWorkspace _workspace;
    private readonly IForwardRuleStore _store;
    private readonly ILocalizationService _localization;
    private readonly IDialogService _dialogService;
    private readonly IUiDispatcher _dispatcher;
    private readonly IMessenger _messenger;
    private readonly Lock _statusLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly HashSet<string> _stoppingOrphans = new(StringComparer.OrdinalIgnoreCase);

    private DispatcherQueueTimer? _rateDecayTimer;
    private IReadOnlyList<ForwardRuleSnapshot> _latestRules = [];
    private bool _latestIsRunning;
    private bool _lastDispatchedRunning;
    private long _lastTotalBytes;
    private long _lastSampleTimestamp;
    private double _lastRateBytesPerSecond;
    private int _statusFlushScheduled;
    private bool _disposed;

    private string _offBadgeLabel = string.Empty;
    private string _masterStartLabel = string.Empty;
    private string _masterStopLabel = string.Empty;
    private string _directionBidirLabel = string.Empty;
    private string _directionRxLabel = string.Empty;
    private string _stateListeningLabel = string.Empty;
    private string _stateConnectingLabel = string.Empty;
    private string _stateReconnectingLabel = string.Empty;
    private string _stateConnectedLabel = string.Empty;
    private string _stateFaultedLabel = string.Empty;
    private string _stateStoppedLabel = string.Empty;
    private string _ruleStartLabel = string.Empty;
    private string _ruleStopLabel = string.Empty;
    private string _lanExposedTooltip = string.Empty;
    private string _dropTooltip = string.Empty;
    private string _suppressedTooltip = string.Empty;
    private string _suppressedSeqText = string.Empty;
    private string _suppressedOfflineText = string.Empty;
    private string _copyInteropTip = string.Empty;
    private string _copyInteropDisabledTip = string.Empty;
    private string _copyInteropTcpOnlyTip = string.Empty;

    [ObservableProperty]
    public partial bool HasRules { get; set; }

    [ObservableProperty]
    public partial bool IsAnyRunning { get; set; }

    [ObservableProperty]
    public partial bool IsTransitioning { get; set; }

    [ObservableProperty]
    public partial string SummaryText { get; set; }

    [ObservableProperty]
    public partial string OffBadgeText { get; set; }

    [ObservableProperty]
    public partial string MasterActionText { get; set; }

    public NetworkForwardViewModel(
        ISessionWorkspace workspace,
        IForwardRuleStore store,
        ILocalizationService localization,
        IDialogService dialogService,
        IUiDispatcher dispatcher,
        IMessenger messenger)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(messenger);

        _workspace = workspace;
        _store = store;
        _localization = localization;
        _dialogService = dialogService;
        _dispatcher = dispatcher;
        _messenger = messenger;

        Rules = [];
        SummaryText = string.Empty;
        OffBadgeText = string.Empty;
        MasterActionText = string.Empty;

        RefreshStaticLabels();

        _latestRules = _workspace.Forwarder.Snapshots;
        _latestIsRunning = _workspace.Forwarder.IsRunning;
        _lastDispatchedRunning = _latestIsRunning;

        _store.Changed += OnStoreChanged;
        _workspace.Forwarder.StatusChanged += OnForwarderStatusChanged;
        _workspace.ManualTxBlockedChanged += OnManualTxBlockedChanged;
        _workspace.Session.StateChanged += OnSessionStateChanged;
        _localization.LanguageChanged += OnLanguageChanged;

        SyncRules();
        ApplyStatus(_latestIsRunning, _latestRules, resetRate: true);
    }

    internal static string FormatError(ILocalizationService localization, string errorKey) =>
        errorKey switch
        {
            "Forward_Error_RuleLimit" =>
                localization.Format(errorKey, ForwardingLimits.MaxRulesPerSession),
            "Forward_Error_InvalidMaxClients" =>
                localization.Format(errorKey, 1, ForwardingLimits.HardMaxClients),
            "Forward_Error_InvalidTtl" =>
                localization.Format(
                    errorKey,
                    ForwardingLimits.MinUdpPeerIdleTtlSeconds,
                    ForwardingLimits.MaxUdpPeerIdleTtlSeconds),
            _ => localization.GetString(errorKey),
        };

    public ObservableCollection<ForwardRuleListItem> Rules { get; }

    /// <summary>True when the master Start All / Stop All action can run.</summary>
    public bool CanToggleMaster => !IsTransitioning && HasRules;

    /// <summary>Rule count is capped by the engine's per-session limit.</summary>
    public bool CanAddRule => !IsTransitioning && Rules.Count < ForwardingLimits.MaxRulesPerSession;

    /// <summary>True while row-level start/stop actions can begin.</summary>
    public bool CanRunEngineAction => !IsTransitioning;

    partial void OnHasRulesChanged(bool value) => OnPropertyChanged(nameof(CanToggleMaster));

    partial void OnIsTransitioningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanToggleMaster));
        OnPropertyChanged(nameof(CanAddRule));
        OnPropertyChanged(nameof(CanRunEngineAction));
        foreach (var item in Rules)
        {
            item.IsStartStopEnabled = !value;
        }
    }

    public void Dispose()
    {
        lock (_statusLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _store.Changed -= OnStoreChanged;
        _workspace.Forwarder.StatusChanged -= OnForwarderStatusChanged;
        _workspace.ManualTxBlockedChanged -= OnManualTxBlockedChanged;
        _workspace.Session.StateChanged -= OnSessionStateChanged;
        _localization.LanguageChanged -= OnLanguageChanged;

        var timer = _rateDecayTimer;
        _rateDecayTimer = null;
        if (timer is not null)
        {
            _dispatcher.Enqueue(() =>
            {
                timer.Stop();
                timer.Tick -= OnRateDecayTick;
            });
        }

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        _disposeCts.Dispose();
    }

    private void RefreshStaticLabels()
    {
        _offBadgeLabel = _localization.GetString("Forward_OffBadge");
        _masterStartLabel = _localization.GetString("Forward_MasterStart");
        _masterStopLabel = _localization.GetString("Forward_MasterStop");
        _directionBidirLabel = _localization.GetString("Forward_DirectionBidirectional");
        _directionRxLabel = _localization.GetString("Forward_DirectionRxOnly");
        _stateListeningLabel = _localization.GetString("Forward_State_Listening");
        _stateConnectingLabel = _localization.GetString("Forward_State_Connecting");
        _stateReconnectingLabel = _localization.GetString("Forward_State_Reconnecting");
        _stateConnectedLabel = _localization.GetString("Forward_State_Connected");
        _stateFaultedLabel = _localization.GetString("Forward_State_Faulted");
        _stateStoppedLabel = _localization.GetString("Forward_State_Stopped");
        _ruleStartLabel = _localization.GetString("Forward_RuleStart");
        _ruleStopLabel = _localization.GetString("Forward_RuleStop");
        _lanExposedTooltip = _localization.GetString("Forward_LanExposedTooltip");
        _dropTooltip = _localization.GetString("Forward_DropTooltip");
        _suppressedTooltip = _localization.GetString("Forward_SuppressedTooltip");
        _suppressedSeqText = _localization.GetString("Forward_InboundSuppressedSequence");
        _suppressedOfflineText = _localization.GetString("Forward_InboundSuppressedDisconnected");
        _copyInteropTip = _localization.GetString("Forward_CopyInterop.AutomationProperties.Name");
        _copyInteropDisabledTip = _localization.GetString("Forward_CopyInteropDisabledHint");
        _copyInteropTcpOnlyTip = _localization.GetString("Forward_CopyInteropTcpOnlyHint");
    }

    private void SyncRules()
    {
        if (_disposed)
        {
            return;
        }

        var all = _store.GetAll();
        var ruleIds = new HashSet<string>(all.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var rule in all)
        {
            ruleIds.Add(rule.Id);
        }

        IReadOnlyList<ForwardRuleSnapshot> latestRules;
        lock (_statusLock)
        {
            latestRules = _latestRules;
        }

        var snapshots = new Dictionary<string, ForwardRuleSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var snapshot in latestRules)
        {
            if (string.IsNullOrEmpty(snapshot.RuleId))
            {
                continue;
            }

            if (!ruleIds.Contains(snapshot.RuleId))
            {
                // A sibling tab may have deleted this rule from the shared store while running here.
                if (snapshot.State != ForwardRuleState.Stopped)
                {
                    bool shouldStop;
                    lock (_statusLock)
                    {
                        shouldStop = _stoppingOrphans.Add(snapshot.RuleId);
                    }

                    if (shouldStop)
                    {
                        StopOrphanRuleAsync(snapshot.RuleId).Forget();
                    }
                }

                continue;
            }

            snapshots[snapshot.RuleId] = snapshot;
        }

        var sameStructure = Rules.Count == all.Count;
        if (sameStructure)
        {
            for (var i = 0; i < all.Count; i++)
            {
                if (!Rules[i].Id.Equals(all[i].Id, StringComparison.OrdinalIgnoreCase))
                {
                    sameStructure = false;
                    break;
                }
            }
        }

        if (sameStructure)
        {
            for (var i = 0; i < all.Count; i++)
            {
                snapshots.TryGetValue(all[i].Id, out var snapshot);
                Rules[i].ApplyFrom(BuildItem(all[i], snapshot, i, all.Count));
            }
        }
        else
        {
            Rules.Clear();
            for (var i = 0; i < all.Count; i++)
            {
                var rule = all[i];
                snapshots.TryGetValue(rule.Id, out var snapshot);
                Rules.Add(BuildItem(rule, snapshot, i, all.Count));
            }
        }

        HasRules = Rules.Count > 0;
        OnPropertyChanged(nameof(CanAddRule));
    }

    private async Task StopOrphanRuleAsync(string ruleId)
    {
        try
        {
            await _workspace.StopForwardingAsync(ruleId);
        }
        finally
        {
            lock (_statusLock)
            {
                _stoppingOrphans.Remove(ruleId);
            }
        }
    }

    private ForwardRuleListItem BuildItem(ForwardRule rule, ForwardRuleSnapshot snapshot, int index, int total)
    {
        var state = snapshot.RuleId is null ? ForwardRuleState.Stopped : snapshot.State;
        var isRunning = state is ForwardRuleState.Listening or ForwardRuleState.Connecting or ForwardRuleState.Connected;
        var isBidirectional = rule.Direction == ForwardDirection.Bidirectional;
        var isSuppressed = isRunning
            && isBidirectional
            && (_workspace.IsManualTxBlocked || _workspace.Session.State != SessionState.Connected);

        var stateLabel = FormatState(rule, snapshot, state);
        var stateTooltip = string.IsNullOrWhiteSpace(snapshot.LastErrorKey)
            ? stateLabel
            : FormatError(_localization, snapshot.LastErrorKey);

        var suppressedText = _workspace.IsManualTxBlocked
            ? _suppressedSeqText
            : _suppressedOfflineText;

        var canCopyInterop = rule.Mode == ForwardMode.TcpServer
            && isRunning
            && snapshot.BoundPort is > 0;
        var copyInteropTooltip = rule.Mode != ForwardMode.TcpServer
            ? _copyInteropTcpOnlyTip
            : canCopyInterop
                ? _copyInteropTip
                : _copyInteropDisabledTip;

        return new ForwardRuleListItem(
            rule: rule,
            name: rule.Name,
            modeLabel: FormatMode(rule, snapshot),
            directionLabel: isBidirectional ? _directionBidirLabel : _directionRxLabel,
            isBidirectional: isBidirectional,
            stateLabel: stateLabel,
            stateTooltip: stateTooltip,
            isFaulted: state == ForwardRuleState.Faulted,
            countersText: _localization.Format(
                "Forward_CountersFormat",
                FormatBytes(snapshot.BytesSerialToNetwork),
                FormatBytes(snapshot.BytesNetworkToSerial)),
            dropText: _localization.Format("Forward_DropFormat", snapshot.DroppedOutbound),
            dropTooltip: _dropTooltip,
            hasDrop: snapshot.DroppedOutbound > 0,
            suppressedText: _localization.Format("Forward_SuppressedFormat", snapshot.SuppressedInbound),
            suppressedTooltip: _suppressedTooltip,
            hasSuppressed: snapshot.SuppressedInbound > 0,
            inboundSuppressedText: suppressedText,
            hasInboundSuppressed: isSuppressed,
            isLanExposed: ForwardRuleValidator.IsLanExposed(rule),
            lanExposedTooltip: _lanExposedTooltip,
            canCopyInterop: canCopyInterop,
            copyInteropTooltip: copyInteropTooltip,
            boundPort: snapshot.BoundPort,
            isRunning: isRunning,
            isStartStopEnabled: !IsTransitioning,
            startStopText: isRunning ? _ruleStopLabel : _ruleStartLabel,
            canMoveUp: index > 0,
            canMoveDown: index < total - 1);
    }

    private string FormatState(ForwardRule rule, ForwardRuleSnapshot snapshot, ForwardRuleState state) =>
        state switch
        {
            ForwardRuleState.Listening => _stateListeningLabel,
            ForwardRuleState.Connecting => rule.Mode == ForwardMode.TcpClient && !string.IsNullOrWhiteSpace(snapshot.LastErrorKey)
                ? _stateReconnectingLabel
                : _stateConnectingLabel,
            ForwardRuleState.Connected => rule.Mode == ForwardMode.TcpServer
                ? _localization.Format("Forward_State_ConnectedFormat", snapshot.ActiveClients, rule.MaxClients)
                : _stateConnectedLabel,
            ForwardRuleState.Faulted => _stateFaultedLabel,
            _ => _stateStoppedLabel,
        };

    private string FormatMode(ForwardRule rule, ForwardRuleSnapshot snapshot)
    {
        var port = snapshot.BoundPort ?? rule.ListenPort;
        return rule.Mode switch
        {
            ForwardMode.TcpClient => _localization.Format(
                "Forward_Mode_TcpClientFormat",
                rule.RemoteHost ?? "?",
                rule.RemotePort?.ToString(CultureInfo.InvariantCulture) ?? "?"),
            ForwardMode.Udp when !string.IsNullOrWhiteSpace(rule.RemoteHost) => _localization.Format(
                "Forward_Mode_UdpClientFormat",
                rule.RemoteHost,
                rule.RemotePort?.ToString(CultureInfo.InvariantCulture) ?? "?"),
            ForwardMode.Udp => _localization.Format("Forward_Mode_UdpFormat", port),
            _ => _localization.Format("Forward_Mode_TcpServerFormat", port),
        };
    }

    private void ApplyStatus(bool isRunning, IReadOnlyList<ForwardRuleSnapshot> rules, bool resetRate)
    {
        IsAnyRunning = isRunning;
        OffBadgeText = _offBadgeLabel;
        MasterActionText = isRunning ? _masterStopLabel : _masterStartLabel;
        UpdateRateDecayTimer(isRunning);

        var runningCount = 0;
        var clients = 0;
        long totalBytes = 0;

        foreach (var rule in rules)
        {
            switch (rule.State)
            {
                case ForwardRuleState.Listening:
                case ForwardRuleState.Connecting:
                case ForwardRuleState.Connected:
                    runningCount++;
                    break;
            }

            clients += rule.ActiveClients + rule.UdpPeerCount;
            if (rule.Mode == ForwardMode.TcpClient && rule.State == ForwardRuleState.Connected)
            {
                clients++;
            }

            totalBytes += rule.BytesSerialToNetwork + rule.BytesNetworkToSerial;
        }

        var now = Stopwatch.GetTimestamp();
        if (resetRate || !isRunning || _lastSampleTimestamp == 0)
        {
            _lastSampleTimestamp = now;
            _lastTotalBytes = totalBytes;
            _lastRateBytesPerSecond = 0;
        }
        else
        {
            var elapsedSeconds = (now - _lastSampleTimestamp) / (double)Stopwatch.Frequency;
            var byteDelta = totalBytes - _lastTotalBytes;
            if (byteDelta > 0 && elapsedSeconds >= 0.05)
            {
                _lastRateBytesPerSecond = byteDelta / elapsedSeconds;
                _lastTotalBytes = totalBytes;
                _lastSampleTimestamp = now;
            }
            else if (byteDelta < 0)
            {
                // Counters restarted (e.g. rule restart or reset).
                _lastTotalBytes = totalBytes;
                _lastSampleTimestamp = now;
                _lastRateBytesPerSecond = 0;
            }
            else if (elapsedSeconds >= 1.0)
            {
                _lastTotalBytes = totalBytes;
                _lastSampleTimestamp = now;
                _lastRateBytesPerSecond = 0;
            }
        }

        SummaryText = _localization.Format(
            "Forward_SummaryFormat",
            runningCount,
            clients,
            FormatBytes((long)Math.Round(_lastRateBytesPerSecond, MidpointRounding.AwayFromZero)) + "/s");

        OnPropertyChanged(nameof(CanToggleMaster));
    }

    private void UpdateRateDecayTimer(bool isRunning)
    {
        if (!isRunning || _disposed)
        {
            _rateDecayTimer?.Stop();
            return;
        }

        if (_rateDecayTimer is null && DispatcherQueue.GetForCurrentThread() is { } queue)
        {
            _rateDecayTimer = queue.CreateTimer();
            _rateDecayTimer.Interval = TimeSpan.FromMilliseconds(RateDecayCheckMs);
            _rateDecayTimer.Tick += OnRateDecayTick;
        }

        if (_rateDecayTimer is { IsRunning: false })
        {
            _rateDecayTimer.Start();
        }
    }

    private void OnRateDecayTick(DispatcherQueueTimer sender, object args)
    {
        if (_disposed)
        {
            sender.Stop();
            return;
        }

        IReadOnlyList<ForwardRuleSnapshot> rules;
        bool isRunning;
        lock (_statusLock)
        {
            rules = _latestRules;
            isRunning = _latestIsRunning;
        }

        ApplyStatus(isRunning, rules, resetRate: false);
    }

    private void OnStoreChanged(object? sender, EventArgs e) => _dispatcher.Enqueue(SyncRules);

    private void OnManualTxBlockedChanged(object? sender, bool blocked) => _dispatcher.Enqueue(SyncRules);

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e) =>
        _dispatcher.Enqueue(SyncRules);

    private void OnForwarderStatusChanged(object? sender, ForwardEngineStatus status)
    {
        bool immediate;
        CancellationToken disposeToken;
        lock (_statusLock)
        {
            if (_disposed)
            {
                return;
            }

            disposeToken = _disposeCts.Token;
            _latestRules = status.Rules;
            _latestIsRunning = status.IsRunning;
            immediate = status.IsRunning != _lastDispatchedRunning;
            if (immediate)
            {
                _lastDispatchedRunning = status.IsRunning;
            }
        }

        if (immediate)
        {
            _dispatcher.Enqueue(FlushLatestStatus);
            return;
        }

        // Coalesce counter-only bursts (~12 Hz) so 921600 floods never saturate the dispatcher.
        if (Interlocked.CompareExchange(ref _statusFlushScheduled, 1, 0) == 0)
        {
            ScheduleStatusFlushAsync(disposeToken).Forget();
        }
    }

    private async Task ScheduleStatusFlushAsync(CancellationToken disposeToken)
    {
        try
        {
            await Task.Delay(StatusThrottleMs, disposeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            Interlocked.Exchange(ref _statusFlushScheduled, 0);
        }

        if (!_disposed)
        {
            _dispatcher.Enqueue(FlushLatestStatus);
        }
    }

    private void FlushLatestStatus()
    {
        IReadOnlyList<ForwardRuleSnapshot> rules;
        bool isRunning;
        lock (_statusLock)
        {
            if (_disposed)
            {
                return;
            }

            rules = _latestRules;
            isRunning = _latestIsRunning;
            _lastDispatchedRunning = isRunning;
        }

        ApplyStatus(isRunning, rules, resetRate: false);
        SyncRules();
    }

    private void OnLanguageChanged(object? sender, string language) =>
        _dispatcher.Enqueue(() =>
        {
            if (_disposed)
            {
                return;
            }

            RefreshStaticLabels();
            IReadOnlyList<ForwardRuleSnapshot> rules;
            bool isRunning;
            lock (_statusLock)
            {
                rules = _latestRules;
                isRunning = _latestIsRunning;
            }

            ApplyStatus(isRunning, rules, resetRate: false);
            SyncRules();
        });

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        }

        if (bytes < 1024L * 1024L)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:F1} KB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):F2} MB");
    }
}
