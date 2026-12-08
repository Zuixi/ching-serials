using System.Collections.ObjectModel;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Blocks.SendComposer;

public sealed class SendHistoryItemViewModel(SendHistoryEntry entry)
{
    public SendHistoryEntry Entry { get; } = entry;

    public string Id => Entry.Id;

    public string Payload => Entry.Payload;

    public bool IsPinned => Entry.IsPinned;

    public string FormatBadge => Entry.Format switch
    {
        PayloadFormat.Hex => "HEX",
        PayloadFormat.Mixed => "MIX",
        _ => "TXT",
    };

    public string PinGlyph => Entry.IsPinned ? "\uE840" : "\uE718";
}

public sealed class ChecksumOptionItem
{
    public required string Id { get; init; }

    public required string Label { get; init; }

    public override string ToString() => Label;
}

public sealed class LineEndingOptionItem
{
    public required LineEndingKind Kind { get; init; }

    public required string Label { get; init; }

    public override string ToString() => Label;
}

public sealed partial class SendComposerViewModel : ObservableObject,
    IRecipient<PopulateSendComposerMessage>,
    IRecipient<RequestComposerSnapshotMessage>,
    IRecipient<SendControlKeyMessage>,
    IDisposable
{
    private readonly ISessionWorkspace _workspace;
    private readonly IChecksumRegistry _checksumRegistry;
    private readonly ISendHistoryStore _historyStore;
    private readonly ILocalizationService _localization;
    private readonly IUiDispatcher _dispatcher;
    private readonly IMessenger _messenger;
    private readonly McpOperationCoordinator _mcpOperationCoordinator;

    private IReadOnlyList<SendHistoryEntry> _allHistory = [];
    private int _historyCursor = -1;
    private int _sendInFlight;
    private readonly bool _isInitializing;
    private bool _isSyncingLineEnding;
    private bool _disposed;

    [ObservableProperty]
    public partial string InputText { get; set; }

    [ObservableProperty]
    public partial string HistorySearchQuery { get; set; }

    [ObservableProperty]
    public partial PayloadFormat SelectedFormat { get; set; }

    [ObservableProperty]
    public partial LineEndingOptionItem SelectedLineEnding { get; set; }

    [ObservableProperty]
    public partial ChecksumOptionItem SelectedChecksum { get; set; }

    [ObservableProperty]
    public partial bool IsConnected { get; set; }

    [ObservableProperty]
    public partial bool IsInputValid { get; set; }

    [ObservableProperty]
    public partial string ByteCountBadge { get; set; }

    [ObservableProperty]
    public partial string ChecksumPreviewTooltip { get; set; }

    [ObservableProperty]
    public partial string ValidationErrorText { get; set; }

    [ObservableProperty]
    public partial string PlaceholderText { get; set; }

    [ObservableProperty]
    public partial string PeriodicBadgeText { get; set; }

    [ObservableProperty]
    public partial bool IsPeriodicRunning { get; set; }

    [ObservableProperty]
    public partial string InputFontFamilySource { get; set; }

    /// <summary>True while the interactive sequence runner owns the port; manual TX is locked.</summary>
    [ObservableProperty]
    public partial bool IsManualTxBlocked { get; set; }

    /// <summary>True when the manual-TX lockout comes from an MCP operation (not the user's sequence runner).</summary>
    [ObservableProperty]
    public partial bool IsManualTxBlockedByMcp { get; set; }

    [ObservableProperty]
    public partial string SequenceLockText { get; set; }

    [ObservableProperty]
    public partial string McpLockText { get; set; }

    public SendComposerViewModel(
        ISessionWorkspace workspace,
        IChecksumRegistry checksumRegistry,
        ISendHistoryStore historyStore,
        ILocalizationService localization,
        IUiDispatcher dispatcher,
        IMessenger messenger,
        McpOperationCoordinator mcpOperationCoordinator)
    {
        _workspace = workspace;
        _checksumRegistry = checksumRegistry;
        _historyStore = historyStore;
        _localization = localization;
        _dispatcher = dispatcher;
        _messenger = messenger;
        _mcpOperationCoordinator = mcpOperationCoordinator;

        FilteredHistory = new ObservableCollection<SendHistoryItemViewModel>();
        LineEndingOptions = new ObservableCollection<LineEndingOptionItem>();
        ChecksumOptions = new ObservableCollection<ChecksumOptionItem>();

        _isInitializing = true;
        try
        {
            InputText = string.Empty;
            HistorySearchQuery = string.Empty;
            IsInputValid = true;
            ByteCountBadge = string.Empty;
            ChecksumPreviewTooltip = string.Empty;
            ValidationErrorText = string.Empty;
            PlaceholderText = string.Empty;
            PeriodicBadgeText = string.Empty;
            SequenceLockText = string.Empty;
            McpLockText = string.Empty;
            InputFontFamilySource = ViewportFontResolver.BuildFontFamilySource(_workspace.DisplayOptions.FontFamily);
            RebuildLineEndingOptions(_workspace.SendLineEnding);
            RebuildChecksumOptions();
            SelectedChecksum = ChecksumOptions[0];
        }
        finally
        {
            _isInitializing = false;
        }

        _workspace.Session.StateChanged += OnSessionStateChanged;
        _workspace.PeriodicSender.StatusChanged += OnPeriodicStatusChanged;
        _workspace.DisplayOptionsChanged += OnDisplayOptionsChanged;
        _workspace.SendLineEndingChanged += OnWorkspaceSendLineEndingChanged;
        _workspace.ManualTxBlockedChanged += OnManualTxBlockedChanged;
        _historyStore.Changed += OnHistoryStoreChanged;
        _localization.LanguageChanged += OnLanguageChanged;

        _messenger.Register<PopulateSendComposerMessage>(this);
        _messenger.Register<RequestComposerSnapshotMessage>(this);
        _messenger.Register<SendControlKeyMessage>(this);

        IsConnected = _workspace.Session.State == SessionState.Connected;
        IsManualTxBlocked = _workspace.IsManualTxBlocked;
        IsManualTxBlockedByMcp = _workspace.IsManualTxBlockedByMcp;
        UpdateSequenceLockText();
        RebuildFilteredHistory();
        UpdatePeriodicStatus(_workspace.PeriodicSender.Status);
        UpdatePlaceholder();
        ValidateAndComputePreview();
    }

    public ObservableCollection<SendHistoryItemViewModel> FilteredHistory { get; }

    public ObservableCollection<LineEndingOptionItem> LineEndingOptions { get; }

    public ObservableCollection<ChecksumOptionItem> ChecksumOptions { get; }

    public bool EnterSends => _workspace.EnterSends;

    public bool IsTextMode => SelectedFormat == PayloadFormat.Text;

    public bool IsHexMode => SelectedFormat == PayloadFormat.Hex;

    public bool IsMixedMode => SelectedFormat == PayloadFormat.Mixed;

    public bool CanSendControlKey => IsConnected && !IsManualTxBlocked;

    public bool CanSend => IsConnected && IsInputValid && !IsManualTxBlocked && (!string.IsNullOrEmpty(InputText) || CanSendEmptyLineEnding);

    internal bool IsSendInFlight => Volatile.Read(ref _sendInFlight) != 0;

    public bool CanSaveQuickCommand => IsInputValid && !string.IsNullOrWhiteSpace(InputText);

    public bool IsLineEndingActive => SelectedFormat != PayloadFormat.Hex;

    public bool IsHistoryEmpty => FilteredHistory.Count == 0;

    public bool HasUnpinnedHistory => _allHistory.Any(static e => !e.IsPinned);

    private bool IsNoneChecksum =>
        SelectedChecksum is null || string.Equals(SelectedChecksum.Id, "none", StringComparison.OrdinalIgnoreCase);

    private bool CanSendEmptyLineEnding =>
        string.IsNullOrEmpty(InputText)
        && SelectedFormat != PayloadFormat.Hex
        && SelectedLineEnding is { Kind: not LineEndingKind.None }
        && IsNoneChecksum;

    [RelayCommand]
    public void SetTextMode() => SelectedFormat = PayloadFormat.Text;

    [RelayCommand]
    public void SetHexMode() => SelectedFormat = PayloadFormat.Hex;

    [RelayCommand]
    public void SetMixedMode() => SelectedFormat = PayloadFormat.Mixed;

    [RelayCommand]
    public void SaveAsQuickCommand()
    {
        if (!CanSaveQuickCommand)
        {
            return;
        }

        _messenger.Send(new SaveToQuickCommandMessage(BuildSendRequest()));
    }

    // AllowConcurrentExecutions keeps SendButton from flickering Disabled/Normal at 30 Hz on Enter key-repeat;
    // _sendInFlight enforces strict single-flight serialization so slow ports never pile up stale writes.
    [RelayCommand(AllowConcurrentExecutions = true)]
    public async Task SendAsync()
    {
        if (!CanSend)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _sendInFlight, 1, 0) != 0)
        {
            return;
        }

        var request = BuildSendRequest();
        try
        {
            await _workspace.Session.SendAsync(request);
            _historyCursor = -1;
            if (!string.IsNullOrWhiteSpace(request.RawInput))
            {
                TryRecordHistoryIfNeeded(request);
            }
        }
        catch (SerialTransportException ex)
        {
            ShowSerialSendError(ex);
        }
        catch (InvalidOperationException)
        {
            ShowNotConnectedWarning();
        }
        finally
        {
            Volatile.Write(ref _sendInFlight, 0);
        }
    }

    [RelayCommand]
    public void OpenPeriodicPanel() =>
        _messenger.Send(new OpenToolPanelMessage("periodic-send"));

    [RelayCommand]
    public void StopAiOperation() =>
        _mcpOperationCoordinator.CancelTabOperation(_workspace.TabId, "user_stop");

    public SendRequest BuildSendRequest()
    {
        var checksumId = IsNoneChecksum ? null : SelectedChecksum.Id;
        var lineEnding = SelectedFormat == PayloadFormat.Hex
            ? LineEndingKind.None
            : (SelectedLineEnding?.Kind ?? _workspace.SendLineEnding);

        return new SendRequest(
            RawInput: InputText,
            Format: SelectedFormat,
            Encoding: _workspace.DisplayOptions.Encoding,
            LineEnding: lineEnding,
            ChecksumProviderId: checksumId);
    }

    public void Receive(PopulateSendComposerMessage message) =>
        _dispatcher.Enqueue(() =>
        {
            // Preserve the connected device's active SendLineEnding (DeviceProfile) when loading a
            // command into the composer; line ending is owned by the device link, not by a draft.
            SelectedFormat = message.Format;
            InputText = message.Payload;

            var checksumId = string.IsNullOrWhiteSpace(message.ChecksumProviderId) ? "none" : message.ChecksumProviderId;
            var checksumMatch = ChecksumOptions.FirstOrDefault(c => c.Id.Equals(checksumId, StringComparison.OrdinalIgnoreCase));
            if (checksumMatch is not null)
            {
                SelectedChecksum = checksumMatch;
            }

            _messenger.Send(new FocusSendComposerMessage());
        });

    public void Receive(RequestComposerSnapshotMessage message) =>
        message.Reply(BuildSendRequest());

    partial void OnInputTextChanged(string value) => ValidateAndComputePreview();

    partial void OnHistorySearchQueryChanged(string value)
    {
        if (!_isInitializing)
        {
            RebuildFilteredHistory();
        }
    }

    partial void OnSelectedFormatChanged(PayloadFormat value)
    {
        OnPropertyChanged(nameof(IsTextMode));
        OnPropertyChanged(nameof(IsHexMode));
        OnPropertyChanged(nameof(IsMixedMode));
        OnPropertyChanged(nameof(IsLineEndingActive));
        UpdatePlaceholder();
        ValidateAndComputePreview();
    }

    partial void OnSelectedLineEndingChanged(LineEndingOptionItem value)
    {
        if (!_isInitializing && !_isSyncingLineEnding && value is not null && _workspace.SendLineEnding != value.Kind)
        {
            _workspace.SetUserSendLineEnding(value.Kind);
        }

        ValidateAndComputePreview();
    }

    partial void OnSelectedChecksumChanged(ChecksumOptionItem value) => ValidateAndComputePreview();

    partial void OnIsConnectedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(CanSendControlKey));
    }

    partial void OnIsManualTxBlockedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(CanSendControlKey));
        UpdateSequenceLockText();
    }

    private void UpdateSequenceLockText()
    {
        SequenceLockText = IsManualTxBlocked
            ? _localization.GetString("SequenceRunner_ManualTxLockedShort")
            : string.Empty;
        McpLockText = _localization.GetString("McpLock_ManualTx");
    }

    private void ValidateAndComputePreview()
    {
        if (_isInitializing || SelectedLineEnding is null || SelectedChecksum is null)
        {
            return;
        }

        if (string.IsNullOrEmpty(InputText))
        {
            IsInputValid = true;
            ValidationErrorText = string.Empty;
            var emptyByteCount = CanSendEmptyLineEnding
                ? LineEndingHelper.Append([], SelectedLineEnding.Kind).Length
                : 0;
            ByteCountBadge = _localization.Format("SendComposer_ByteCountFormat", emptyByteCount);
            ChecksumPreviewTooltip = SelectedChecksum.Label;
            OnPropertyChanged(nameof(CanSend));
            OnPropertyChanged(nameof(CanSaveQuickCommand));
            return;
        }

        byte[] baseBytes;
        if (SelectedFormat == PayloadFormat.Hex)
        {
            var parsed = HexCodec.TryParse(InputText);
            if (!parsed.IsSuccess)
            {
                IsInputValid = false;
                var errorKey = parsed.ErrorCode ?? HexCodec.ErrorInvalidChar;
                ValidationErrorText = _localization.Format(errorKey, (parsed.ErrorPosition ?? 0) + 1);
                ByteCountBadge = string.Empty;
                ChecksumPreviewTooltip = SelectedChecksum.Label;
                OnPropertyChanged(nameof(CanSend));
                OnPropertyChanged(nameof(CanSaveQuickCommand));
                return;
            }

            baseBytes = parsed.Bytes;
        }
        else if (SelectedFormat == PayloadFormat.Mixed)
        {
            var parsed = MixedPayloadCodec.TryParse(InputText, _workspace.DisplayOptions.Encoding);
            if (!parsed.IsSuccess)
            {
                IsInputValid = false;
                var errorKey = parsed.ErrorCode ?? MixedPayloadCodec.ErrorInvalidEscape;
                ValidationErrorText = _localization.Format(errorKey, (parsed.ErrorPosition ?? 0) + 1);
                ByteCountBadge = string.Empty;
                ChecksumPreviewTooltip = SelectedChecksum.Label;
                OnPropertyChanged(nameof(CanSend));
                OnPropertyChanged(nameof(CanSaveQuickCommand));
                return;
            }

            baseBytes = parsed.Bytes;
        }
        else
        {
            var encoding = EncodingRegistry.GetEncoding(_workspace.DisplayOptions.Encoding);
            baseBytes = encoding.GetBytes(InputText);
        }

        var withEol = SelectedFormat == PayloadFormat.Hex ? baseBytes : LineEndingHelper.Append(baseBytes, SelectedLineEnding.Kind);
        var checksumLen = 0;
        var checksumPreview = SelectedChecksum.Label;
        if (!IsNoneChecksum)
        {
            var provider = _checksumRegistry.FindById(SelectedChecksum.Id);
            if (provider is not null)
            {
                var checksumBytes = provider.Compute(withEol);
                checksumLen = checksumBytes.Length;
                if (checksumLen > 0)
                {
                    checksumPreview = _localization.Format(
                        "SendComposer_ChecksumPreviewFormat",
                        SelectedChecksum.Label,
                        HexCodec.FormatHex(checksumBytes.Span));
                }
            }
        }

        IsInputValid = true;
        ValidationErrorText = string.Empty;
        ByteCountBadge = _localization.Format("SendComposer_ByteCountFormat", withEol.Length + checksumLen);
        ChecksumPreviewTooltip = checksumPreview;
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(CanSaveQuickCommand));
    }

    private void ShowSerialSendError(SerialTransportException ex) =>
        _messenger.Send(new ShowBannerMessage(
            _localization.GetString("Banner_ErrorTitle"),
            ErrorMessageMapper.FormatSerialError(_localization, ex.Kind, _workspace.Session.CurrentPort?.PortName, ex.Message),
            InfoBarSeverity.Error));

    private void ShowNotConnectedWarning() =>
        _messenger.Send(new ShowBannerMessage(
            _localization.GetString("Banner_WarningTitle"),
            _localization.GetString("Error_NotConnected"),
            InfoBarSeverity.Warning));

    private void UpdatePlaceholder() =>
        PlaceholderText = SelectedFormat switch
        {
            PayloadFormat.Hex => _localization.GetString("SendComposer_InputBoxHexPlaceholder"),
            PayloadFormat.Mixed => _localization.GetString("SendComposer_InputBoxMixedPlaceholder"),
            _ => _localization.GetString("SendComposer_InputBoxTextPlaceholder"),
        };

    private void UpdatePeriodicStatus(PeriodicSendStatus status)
    {
        IsPeriodicRunning = status.IsRunning;
        PeriodicBadgeText = status.IsRunning
            ? _localization.Format("SendComposer_PeriodicActiveFormat", status.SentCount)
            : _localization.GetString("SendComposer_PeriodicIdle");
    }

    private void RebuildLineEndingOptions(LineEndingKind? preserveKind = null)
    {
        var targetKind = preserveKind ?? SelectedLineEnding?.Kind ?? _workspace.SendLineEnding;
        LineEndingOptions.Clear();
        LineEndingOptions.Add(new LineEndingOptionItem { Kind = LineEndingKind.None, Label = _localization.GetString("SendComposer_LineEndingNone") });
        LineEndingOptions.Add(new LineEndingOptionItem { Kind = LineEndingKind.Lf, Label = "\\n" });
        LineEndingOptions.Add(new LineEndingOptionItem { Kind = LineEndingKind.Cr, Label = "\\r" });
        LineEndingOptions.Add(new LineEndingOptionItem { Kind = LineEndingKind.CrLf, Label = "\\r\\n" });

        var prevSync = _isSyncingLineEnding;
        _isSyncingLineEnding = true;
        try
        {
            SelectedLineEnding = LineEndingOptions.FirstOrDefault(o => o.Kind == targetKind) ?? LineEndingOptions[2];
        }
        finally
        {
            _isSyncingLineEnding = prevSync;
        }
    }

    private void RebuildChecksumOptions()
    {
        var previousId = SelectedChecksum?.Id ?? "none";
        ChecksumOptions.Clear();
        foreach (var provider in _checksumRegistry.All)
        {
            ChecksumOptions.Add(new ChecksumOptionItem
            {
                Id = provider.Id,
                Label = _localization.GetString(provider.DisplayNameKey),
            });
        }

        SelectedChecksum = ChecksumOptions.FirstOrDefault(c => c.Id.Equals(previousId, StringComparison.OrdinalIgnoreCase))
            ?? ChecksumOptions[0];
    }

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e) =>
        _dispatcher.Enqueue(() => IsConnected = e.NewState == SessionState.Connected);

    private void OnPeriodicStatusChanged(object? sender, PeriodicSendStatus status) =>
        _dispatcher.Enqueue(() => UpdatePeriodicStatus(status));

    private void OnManualTxBlockedChanged(object? sender, bool blocked) =>
        _dispatcher.Enqueue(() =>
        {
            IsManualTxBlocked = blocked;
            IsManualTxBlockedByMcp = _workspace.IsManualTxBlockedByMcp;
        });

    private void OnDisplayOptionsChanged(object? sender, DisplayOptions options) =>
        _dispatcher.Enqueue(() =>
        {
            InputFontFamilySource = ViewportFontResolver.BuildFontFamilySource(options.FontFamily);
            ValidateAndComputePreview();
        });

    private void OnWorkspaceSendLineEndingChanged(object? sender, LineEndingKind kind) =>
        _dispatcher.Enqueue(() =>
        {
            if (_disposed)
            {
                return;
            }

            var match = LineEndingOptions.FirstOrDefault(o => o.Kind == kind);
            if (match is null || ReferenceEquals(SelectedLineEnding, match))
            {
                return;
            }

            var prevSync = _isSyncingLineEnding;
            _isSyncingLineEnding = true;
            try
            {
                SelectedLineEnding = match;
            }
            finally
            {
                _isSyncingLineEnding = prevSync;
            }
        });

    private void OnLanguageChanged(object? sender, string e) =>
        _dispatcher.Enqueue(() =>
        {
            RebuildLineEndingOptions();
            RebuildChecksumOptions();
            UpdatePlaceholder();
            UpdatePeriodicStatus(_workspace.PeriodicSender.Status);
            UpdateSequenceLockText();
            ValidateAndComputePreview();
        });

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _workspace.Session.StateChanged -= OnSessionStateChanged;
        _workspace.PeriodicSender.StatusChanged -= OnPeriodicStatusChanged;
        _workspace.DisplayOptionsChanged -= OnDisplayOptionsChanged;
        _workspace.SendLineEndingChanged -= OnWorkspaceSendLineEndingChanged;
        _workspace.ManualTxBlockedChanged -= OnManualTxBlockedChanged;
        _historyStore.Changed -= OnHistoryStoreChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
        _messenger.UnregisterAll(this);
    }
}
