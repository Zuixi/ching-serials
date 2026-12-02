using System.Collections.ObjectModel;
using System.Globalization;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Panels.SequenceRunner;

/// <summary>Selectable persisted sequence definition shown in the toolbar picker.</summary>
public sealed record SequenceOption(SequenceDefinition Definition)
{
    public string DisplayName => Definition.Name;

    public override string ToString() => DisplayName;
}

/// <summary>
/// Backs the interactive Send + Expect sequence runner panel. Execution commands live in
/// <c>SequenceRunnerViewModel.Execution.cs</c>; definition editing lives in
/// <c>SequenceRunnerViewModel.Editing.cs</c>.
/// </summary>
public sealed partial class SequenceRunnerViewModel : ObservableObject, IDisposable
{
    private readonly ISessionWorkspace _workspace;
    private readonly ISequenceDefinitionStore _store;
    private readonly IQuickCommandStore _quickCommandStore;
    private readonly IChecksumRegistry _checksumRegistry;
    private readonly ILocalizationService _localization;
    private readonly IDialogService _dialogService;
    private readonly IUiDispatcher _dispatcher;
    private readonly IMessenger _messenger;

    private string? _selectedSequenceId;
    private bool _isSyncing;
    private bool _disposed;
    private readonly HashSet<string> _reportedTransportFailures = new(StringComparer.Ordinal);

    [ObservableProperty]
    public partial SequenceOption? SelectedSequence { get; set; }

    [ObservableProperty]
    public partial double LoopCount { get; set; }

    [ObservableProperty]
    public partial string LoopPillText { get; set; }

    [ObservableProperty]
    public partial string SummaryText { get; set; }

    [ObservableProperty]
    public partial bool IsConnected { get; set; }

    [ObservableProperty]
    public partial bool IsRunning { get; set; }

    [ObservableProperty]
    public partial bool IsExecutingAll { get; set; }

    [ObservableProperty]
    public partial bool IsStepInFlight { get; set; }

    [ObservableProperty]
    public partial bool CanRun { get; set; }

    [ObservableProperty]
    public partial bool CanStop { get; set; }

    [ObservableProperty]
    public partial bool CanStep { get; set; }

    [ObservableProperty]
    public partial bool CanReset { get; set; }

    [ObservableProperty]
    public partial bool CanEditSteps { get; set; }

    [ObservableProperty]
    public partial bool HasSelection { get; set; }

    [ObservableProperty]
    public partial bool HasSteps { get; set; }

    public SequenceRunnerViewModel(
        ISessionWorkspace workspace,
        ISequenceDefinitionStore store,
        IQuickCommandStore quickCommandStore,
        IChecksumRegistry checksumRegistry,
        ILocalizationService localization,
        IDialogService dialogService,
        IUiDispatcher dispatcher,
        IMessenger messenger)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(quickCommandStore);
        ArgumentNullException.ThrowIfNull(checksumRegistry);
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(messenger);

        _workspace = workspace;
        _store = store;
        _quickCommandStore = quickCommandStore;
        _checksumRegistry = checksumRegistry;
        _localization = localization;
        _dialogService = dialogService;
        _dispatcher = dispatcher;
        _messenger = messenger;

        Sequences = [];
        Steps = [];
        LoopPillText = string.Empty;
        SummaryText = string.Empty;
        LoopCount = 1;

        IsConnected = _workspace.Session.State == SessionState.Connected;

        _store.Changed += OnStoreChanged;
        _workspace.Session.StateChanged += OnSessionStateChanged;
        _workspace.InteractiveSequenceRunner.StatusChanged += OnRunnerStatusChanged;
        _localization.LanguageChanged += OnLanguageChanged;

        RebuildSequences();
        ApplyStatus(_workspace.InteractiveSequenceRunner.Status);
    }

    public ObservableCollection<SequenceOption> Sequences { get; }

    public ObservableCollection<SequenceStepItem> Steps { get; }

    public bool ShowNoSequence => !HasSelection;

    public bool ShowNoSteps => HasSelection && !HasSteps;

    public ILocalizationService Localization => _localization;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _store.Changed -= OnStoreChanged;
        _workspace.Session.StateChanged -= OnSessionStateChanged;
        _workspace.InteractiveSequenceRunner.StatusChanged -= OnRunnerStatusChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
        ClearStepHandlers();
    }

    partial void OnSelectedSequenceChanged(SequenceOption? value)
    {
        if (_isSyncing)
        {
            return;
        }

        _selectedSequenceId = value?.Definition.Id;
        LoadSelectedSteps();
    }

    partial void OnLoopCountChanged(double value)
    {
        UpdateLoopPillText();
        if (!_isSyncing && CanEditSteps)
        {
            PersistStepsAsync().Forget();
        }
    }

    partial void OnCanEditStepsChanged(bool value)
    {
        foreach (var item in Steps)
        {
            item.IsEditable = value;
        }
    }

    private void OnStoreChanged(object? sender, EventArgs e) =>
        _dispatcher.Enqueue(RebuildSequences);

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e) =>
        _dispatcher.Enqueue(() =>
        {
            IsConnected = e.NewState == SessionState.Connected;
            RefreshCommandStates();
        });

    private void OnRunnerStatusChanged(object? sender, InteractiveSequenceStatus status) =>
        _dispatcher.Enqueue(() => ApplyStatus(status));

    private void OnLanguageChanged(object? sender, string e) =>
        _dispatcher.Enqueue(() =>
        {
            RebuildSequences();
            ApplyStatus(_workspace.InteractiveSequenceRunner.Status);
        });

    private void RebuildSequences()
    {
        if (_disposed)
        {
            return;
        }

        var all = _store.GetAll();
        var targetId = _selectedSequenceId ?? SelectedSequence?.Definition.Id;

        _isSyncing = true;
        try
        {
            Sequences.Clear();
            foreach (var definition in all)
            {
                Sequences.Add(new SequenceOption(definition));
            }

            SelectedSequence = Sequences.FirstOrDefault(item =>
                    string.Equals(item.Definition.Id, targetId, StringComparison.OrdinalIgnoreCase))
                ?? Sequences.FirstOrDefault();
        }
        finally
        {
            _isSyncing = false;
        }

        _selectedSequenceId = SelectedSequence?.Definition.Id;
        LoadSelectedSteps();
    }

    private void LoadSelectedSteps()
    {
        ClearStepHandlers();
        _isSyncing = true;
        try
        {
            Steps.Clear();
            var definition = SelectedSequence?.Definition;
            if (definition is not null)
            {
                for (var i = 0; i < definition.Steps.Count; i++)
                {
                    Steps.Add(CreateStepItem(definition.Steps[i], i + 1));
                }

                LoopCount = definition.LoopCount;
            }
            else
            {
                LoopCount = 1;
            }
        }
        finally
        {
            _isSyncing = false;
        }

        UpdateLoopPillText();
        HasSelection = SelectedSequence is not null;
        HasSteps = Steps.Count > 0;
        OnPropertyChanged(nameof(ShowNoSequence));
        OnPropertyChanged(nameof(ShowNoSteps));
        RefreshCommandStates();
        ApplyStatus(_workspace.InteractiveSequenceRunner.Status);
    }

    private void ClearStepHandlers()
    {
        foreach (var item in Steps)
        {
            item.EnabledChanged -= OnStepEnabledChanged;
        }
    }

    private SequenceStepItem CreateStepItem(SequenceStep step, int number)
    {
        var item = new SequenceStepItem(
            step,
            number,
            BuildFormatBadge(step),
            BuildExpectationBadge(step),
            _localization)
        {
            IsEditable = CanEditSteps,
        };
        item.EnabledChanged += OnStepEnabledChanged;
        return item;
    }

    private void OnStepEnabledChanged(object? sender, EventArgs e)
    {
        if (!CanEditSteps)
        {
            return;
        }

        PersistStepsAsync().Forget();
    }

    private void ApplyStatus(InteractiveSequenceStatus status)
    {
        IsRunning = status.Mode != SequenceRunMode.Idle;
        IsExecutingAll = status.Mode == SequenceRunMode.RunningAll;
        IsStepInFlight = status.IsStepInFlight;

        ReportTransportFailures(status);
        var matchesSelected = SelectedSequence is { } selected
            && !string.IsNullOrEmpty(status.ActiveSequenceId)
            && string.Equals(status.ActiveSequenceId, selected.Definition.Id, StringComparison.OrdinalIgnoreCase);

        if (!matchesSelected)
        {
            // Results and live badges belong to the sequence that produced them; never leak
            // completion state onto whichever definition the picker happens to show.
            foreach (var item in Steps)
            {
                item.ApplyStatus(null, isCurrent: false, isInFlight: false, _localization);
            }

            SummaryText = _localization.GetString("SequenceRunner_SummaryIdle");
            RefreshCommandStates();
            return;
        }

        var resultsById = new Dictionary<string, SequenceStepResult>(StringComparer.Ordinal);
        foreach (var result in status.StepResults)
        {
            resultsById[result.StepId] = result;
        }

        for (var i = 0; i < Steps.Count; i++)
        {
            var item = Steps[i];
            SequenceStepResult? result = resultsById.TryGetValue(item.Step.Id, out var value) ? value : null;
            item.ApplyStatus(result, status.CurrentStepIndex == i, status.IsStepInFlight, _localization);
        }

        SummaryText = BuildSummary(status);
        RefreshCommandStates();
    }

    /// <summary>
    /// A background run that stops because the port rejected a write leaves only a small badge on
    /// the step. Raise one banner per failing step per run so the user learns why it stopped.
    /// </summary>
    private void ReportTransportFailures(InteractiveSequenceStatus status)
    {
        if (status.Mode == SequenceRunMode.RunningAll && status.CurrentLoopIteration <= 1 && status.StepResults.Count == 0)
        {
            _reportedTransportFailures.Clear();
        }

        foreach (var result in status.StepResults)
        {
            if (result.State != SequenceStepState.FailedTransport
                || !_reportedTransportFailures.Add(result.StepId))
            {
                continue;
            }

            ShowError(_localization.GetString("SequenceRunner_TransportFailedNotice"));
        }
    }
    private string BuildSummary(InteractiveSequenceStatus status)
    {
        if (status.Mode == SequenceRunMode.Idle && status.StepResults.Count == 0)
        {
            return _localization.GetString("SequenceRunner_SummaryIdle");
        }

        var targetLoops = status.TargetLoopCount <= 0
            ? _localization.GetString("SequenceRunner_LoopInfinite")
            : status.TargetLoopCount.ToString(CultureInfo.InvariantCulture);

        return _localization.Format(
            "SequenceRunner_SummaryFormat",
            status.PassedCount,
            status.TotalSteps,
            status.CurrentLoopIteration,
            targetLoops);
    }

    private void RefreshCommandStates()
    {
        var hasEnabledStep = Steps.Any(static step => step.IsEnabled);
        CanRun = IsConnected && hasEnabledStep && !IsExecutingAll;
        CanStop = IsRunning;
        CanStep = IsConnected && hasEnabledStep && !IsExecutingAll && !IsStepInFlight;
        CanReset = !IsStepInFlight;
        CanEditSteps = !IsRunning;
    }

    private void UpdateLoopPillText()
    {
        var normalized = NormalizeLoopCount(LoopCount);
        LoopPillText = normalized <= 0
            ? _localization.GetString("SequenceRunner_LoopInfinite")
            : _localization.Format("SequenceRunner_LoopPillFormat", normalized);
    }

    private SequenceDefinition? BuildDefinition()
    {
        if (SelectedSequence is not { } selected)
        {
            return null;
        }

        return selected.Definition with
        {
            Steps = Steps.Select(static item => item.Step).ToArray(),
            LoopCount = NormalizeLoopCount(LoopCount),
        };
    }

    private async Task PersistStepsAsync()
    {
        if (_isSyncing || _disposed || BuildDefinition() is not { } definition)
        {
            return;
        }

        try
        {
            await _store.UpsertAsync(definition);
        }
        catch (StorageException ex)
        {
            ShowStorageError(ex);
        }
    }

    private string BuildFormatBadge(SequenceStep step)
    {
        var parts = new List<string>(3) { step.Format switch
        {
            PayloadFormat.Hex => _localization.GetString("SequenceRunner_BadgeHex"),
            PayloadFormat.Mixed => _localization.GetString("SequenceRunner_BadgeMixed"),
            _ => _localization.GetString("SequenceRunner_BadgeText"),
        } };

        if (step.Format != PayloadFormat.Hex && step.LineEnding != LineEndingKind.None)
        {
            parts.Add(step.LineEnding switch
            {
                LineEndingKind.CrLf => "\\r\\n",
                LineEndingKind.Lf => "\\n",
                LineEndingKind.Cr => "\\r",
                _ => string.Empty,
            });
        }

        if (!string.IsNullOrWhiteSpace(step.ChecksumProviderId))
        {
            var provider = _checksumRegistry.FindById(step.ChecksumProviderId);
            if (provider is not null)
            {
                parts.Add(_localization.GetString(provider.DisplayNameKey));
            }
        }

        return string.Join(" · ", parts);
    }

    private string BuildExpectationBadge(SequenceStep step)
    {
        if (step.Expectation is not { } expectation)
        {
            return string.Empty;
        }

        var modeLabel = _localization.GetString(expectation.MatchMode switch
        {
            AutoReplyMatchMode.Equals => "AutoReply_MatchEquals",
            AutoReplyMatchMode.StartsWith => "AutoReply_MatchStartsWith",
            AutoReplyMatchMode.Regex => "AutoReply_MatchRegex",
            AutoReplyMatchMode.HexPrefix => "AutoReply_MatchHexPrefix",
            _ => "AutoReply_MatchContains",
        });

        var pattern = string.IsNullOrWhiteSpace(expectation.MatchPattern) ? "—" : expectation.MatchPattern;
        return _localization.Format("SequenceRunner_WaitBadgeFormat", modeLabel, pattern, expectation.TimeoutMs);
    }

    private void ShowStorageError(StorageException ex) =>
        _messenger.Send(new ShowBannerMessage(
            _localization.GetString("Banner_ErrorTitle"),
            ErrorMessageMapper.FormatStorageError(_localization, ex.Kind, ex.Message, ex.FilePath),
            InfoBarSeverity.Error));

    private void ShowWarning(string messageKey) =>
        _messenger.Send(new ShowBannerMessage(
            _localization.GetString("Banner_WarningTitle"),
            _localization.GetString(messageKey),
            InfoBarSeverity.Warning));

    private void ShowInfo(string messageKey, params object[] args) =>
        _messenger.Send(new ShowBannerMessage(
            _localization.GetString("Banner_InfoTitle"),
            args.Length == 0 ? _localization.GetString(messageKey) : _localization.Format(messageKey, args),
            InfoBarSeverity.Success));

    private static int NormalizeLoopCount(double value)
    {
        if (double.IsNaN(value))
        {
            return 1;
        }

        return (int)Math.Round(Math.Clamp(value, 0, 10_000));
    }
}
