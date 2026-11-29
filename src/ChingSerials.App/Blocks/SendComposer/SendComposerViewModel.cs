using System.Collections.ObjectModel;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Blocks.SendComposer;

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
    IDisposable
{
    private const int MaxHistoryEntries = 50;

    private readonly ISessionWorkspace _workspace;
    private readonly IChecksumRegistry _checksumRegistry;
    private readonly ILocalizationService _localization;
    private readonly IUiDispatcher _dispatcher;

    private int _historyCursor = -1;
    private readonly bool _isInitializing;

    [ObservableProperty]
    public partial string InputText { get; set; }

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

    public SendComposerViewModel(
        ISessionWorkspace workspace,
        IChecksumRegistry checksumRegistry,
        ILocalizationService localization,
        IUiDispatcher dispatcher)
    {
        _workspace = workspace;
        _checksumRegistry = checksumRegistry;
        _localization = localization;
        _dispatcher = dispatcher;

        History = new ObservableCollection<string>();
        LineEndingOptions = new ObservableCollection<LineEndingOptionItem>();
        ChecksumOptions = new ObservableCollection<ChecksumOptionItem>();

        _isInitializing = true;
        try
        {
            InputText = string.Empty;
            IsInputValid = true;
            ByteCountBadge = string.Empty;
            ChecksumPreviewTooltip = string.Empty;
            ValidationErrorText = string.Empty;
            PlaceholderText = string.Empty;
            PeriodicBadgeText = string.Empty;
            RebuildLineEndingOptions(LineEndingKind.CrLf);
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
        _localization.LanguageChanged += OnLanguageChanged;

        WeakReferenceMessenger.Default.Register<PopulateSendComposerMessage>(this);
        WeakReferenceMessenger.Default.Register<RequestComposerSnapshotMessage>(this);

        IsConnected = _workspace.Session.State == SessionState.Connected;
        UpdatePeriodicStatus(_workspace.PeriodicSender.Status);
        UpdatePlaceholder();
        ValidateAndComputePreview();
    }

    public ObservableCollection<string> History { get; }

    public ObservableCollection<LineEndingOptionItem> LineEndingOptions { get; }

    public ObservableCollection<ChecksumOptionItem> ChecksumOptions { get; }

    public bool EnterSends => _workspace.EnterSends;

    public bool IsTextMode => SelectedFormat == PayloadFormat.Text;

    public bool IsHexMode => SelectedFormat == PayloadFormat.Hex;

    public bool IsMixedMode => SelectedFormat == PayloadFormat.Mixed;

    public bool CanSend => IsConnected && IsInputValid && !string.IsNullOrEmpty(InputText);

    public bool CanSaveQuickCommand => IsInputValid && !string.IsNullOrWhiteSpace(InputText);

    public bool IsLineEndingActive => SelectedFormat != PayloadFormat.Hex;

    public bool IsHistoryEmpty => History.Count == 0;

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

        WeakReferenceMessenger.Default.Send(new SaveToQuickCommandMessage(BuildSendRequest()));
    }

    [RelayCommand]
    public async Task SendAsync()
    {
        if (!CanSend)
        {
            return;
        }

        var request = BuildSendRequest();
        try
        {
            await _workspace.Session.SendAsync(request);
            RecordHistory(InputText);
            _historyCursor = -1;
        }
        catch (SerialTransportException ex)
        {
            WeakReferenceMessenger.Default.Send(new ShowBannerMessage(
                _localization.GetString("Banner_ErrorTitle"),
                ErrorMessageMapper.FormatSerialError(_localization, ex.Kind, _workspace.Session.CurrentPort?.PortName, ex.Message),
                InfoBarSeverity.Error));
        }
        catch (InvalidOperationException)
        {
            WeakReferenceMessenger.Default.Send(new ShowBannerMessage(
                _localization.GetString("Banner_WarningTitle"),
                _localization.GetString("Error_NotConnected"),
                InfoBarSeverity.Warning));
        }
    }

    // RelayCommand target bound via ViewModel instance in XAML.
#pragma warning disable CA1822
    [RelayCommand]
    public void OpenPeriodicPanel() =>
        WeakReferenceMessenger.Default.Send(new OpenToolPanelMessage("periodic-send"));
#pragma warning restore CA1822

    [RelayCommand]
    public void SelectHistoryItem(string? item)
    {
        if (item is null)
        {
            return;
        }

        InputText = item;
        _historyCursor = History.IndexOf(item);
    }

    public void NavigateHistory(bool older)
    {
        if (History.Count == 0)
        {
            return;
        }

        if (older)
        {
            _historyCursor = Math.Min(History.Count - 1, _historyCursor + 1);
            InputText = History[_historyCursor];
        }
        else if (_historyCursor > 0)
        {
            _historyCursor--;
            InputText = History[_historyCursor];
        }
        else
        {
            _historyCursor = -1;
            InputText = string.Empty;
        }
    }

    public SendRequest BuildSendRequest()
    {
        var checksumId = SelectedChecksum is null || string.Equals(SelectedChecksum.Id, "none", StringComparison.OrdinalIgnoreCase)
            ? null
            : SelectedChecksum.Id;
        var lineEnding = SelectedFormat == PayloadFormat.Hex
            ? LineEndingKind.None
            : (SelectedLineEnding?.Kind ?? LineEndingKind.CrLf);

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
            SelectedFormat = message.Format;
            InputText = message.Payload;

            var lineEndingMatch = LineEndingOptions.FirstOrDefault(o => o.Kind == message.LineEnding);
            if (lineEndingMatch is not null)
            {
                SelectedLineEnding = lineEndingMatch;
            }

            var checksumId = string.IsNullOrWhiteSpace(message.ChecksumProviderId) ? "none" : message.ChecksumProviderId;
            var checksumMatch = ChecksumOptions.FirstOrDefault(c => c.Id.Equals(checksumId, StringComparison.OrdinalIgnoreCase));
            if (checksumMatch is not null)
            {
                SelectedChecksum = checksumMatch;
            }

            WeakReferenceMessenger.Default.Send(new FocusSendComposerMessage());
        });

    public void Receive(RequestComposerSnapshotMessage message) =>
        message.Reply(BuildSendRequest());

    partial void OnInputTextChanged(string value) => ValidateAndComputePreview();

    partial void OnSelectedFormatChanged(PayloadFormat value)
    {
        OnPropertyChanged(nameof(IsTextMode));
        OnPropertyChanged(nameof(IsHexMode));
        OnPropertyChanged(nameof(IsMixedMode));
        OnPropertyChanged(nameof(IsLineEndingActive));
        UpdatePlaceholder();
        ValidateAndComputePreview();
    }

    partial void OnSelectedLineEndingChanged(LineEndingOptionItem value) => ValidateAndComputePreview();

    partial void OnSelectedChecksumChanged(ChecksumOptionItem value) => ValidateAndComputePreview();

    partial void OnIsConnectedChanged(bool value) => OnPropertyChanged(nameof(CanSend));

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
            ByteCountBadge = _localization.Format("SendComposer_ByteCountFormat", 0);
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
        if (!string.Equals(SelectedChecksum.Id, "none", StringComparison.OrdinalIgnoreCase))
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

    private void RecordHistory(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var existing = History.IndexOf(text);
        if (existing >= 0)
        {
            History.RemoveAt(existing);
        }

        History.Insert(0, text);
        while (History.Count > MaxHistoryEntries)
        {
            History.RemoveAt(History.Count - 1);
        }

        OnPropertyChanged(nameof(IsHistoryEmpty));
    }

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
        var targetKind = preserveKind ?? SelectedLineEnding?.Kind ?? LineEndingKind.CrLf;
        LineEndingOptions.Clear();
        LineEndingOptions.Add(new LineEndingOptionItem { Kind = LineEndingKind.None, Label = _localization.GetString("SendComposer_LineEndingNone") });
        LineEndingOptions.Add(new LineEndingOptionItem { Kind = LineEndingKind.Lf, Label = "\\n" });
        LineEndingOptions.Add(new LineEndingOptionItem { Kind = LineEndingKind.Cr, Label = "\\r" });
        LineEndingOptions.Add(new LineEndingOptionItem { Kind = LineEndingKind.CrLf, Label = "\\r\\n" });

        SelectedLineEnding = LineEndingOptions.FirstOrDefault(o => o.Kind == targetKind) ?? LineEndingOptions[3];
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

    private void OnDisplayOptionsChanged(object? sender, DisplayOptions options) =>
        _dispatcher.Enqueue(ValidateAndComputePreview);

    private void OnLanguageChanged(object? sender, string e) =>
        _dispatcher.Enqueue(() =>
        {
            RebuildLineEndingOptions();
            RebuildChecksumOptions();
            UpdatePlaceholder();
            UpdatePeriodicStatus(_workspace.PeriodicSender.Status);
            ValidateAndComputePreview();
        });

    public void Dispose()
    {
        _workspace.Session.StateChanged -= OnSessionStateChanged;
        _workspace.PeriodicSender.StatusChanged -= OnPeriodicStatusChanged;
        _workspace.DisplayOptionsChanged -= OnDisplayOptionsChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
        WeakReferenceMessenger.Default.UnregisterAll(this);
    }
}
