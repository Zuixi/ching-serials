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

namespace ChingSerials.App.Panels.PeriodicSend;

public sealed class PeriodicChecksumOption
{
    public required string Id { get; init; }

    public required string Label { get; init; }

    public override string ToString() => Label;
}

public sealed partial class PeriodicSendViewModel : ObservableObject, IDisposable
{
    private readonly ISessionWorkspace _workspace;
    private readonly IChecksumRegistry _checksumRegistry;
    private readonly ILocalizationService _localization;
    private readonly IUiDispatcher _dispatcher;
    private readonly IMessenger _messenger;

    [ObservableProperty]
    public partial string PayloadText { get; set; }

    [ObservableProperty]
    public partial PayloadFormat SelectedFormat { get; set; }

    [ObservableProperty]
    public partial LineEndingKind SelectedLineEnding { get; set; }

    [ObservableProperty]
    public partial PeriodicChecksumOption? SelectedChecksum { get; set; }

    [ObservableProperty]
    public partial double IntervalMs { get; set; }

    [ObservableProperty]
    public partial double MaxCount { get; set; }

    [ObservableProperty]
    public partial bool IsRunning { get; set; }

    [ObservableProperty]
    public partial bool IsConnected { get; set; }

    [ObservableProperty]
    public partial string ToggleButtonLabel { get; set; }

    [ObservableProperty]
    public partial string SentCountText { get; set; }

    [ObservableProperty]
    public partial string ValidationError { get; set; }

    public PeriodicSendViewModel(
        ISessionWorkspace workspace,
        IChecksumRegistry checksumRegistry,
        ILocalizationService localization,
        IUiDispatcher dispatcher,
        IMessenger messenger)
    {
        _workspace = workspace;
        _checksumRegistry = checksumRegistry;
        _localization = localization;
        _dispatcher = dispatcher;
        _messenger = messenger;

        PayloadText = string.Empty;
        SelectedFormat = PayloadFormat.Text;
        SelectedLineEnding = LineEndingKind.CrLf;
        IntervalMs = 1000;
        ToggleButtonLabel = string.Empty;
        SentCountText = string.Empty;
        ValidationError = string.Empty;

        Formats = [PayloadFormat.Text, PayloadFormat.Hex, PayloadFormat.Mixed];
        LineEndings = [LineEndingKind.None, LineEndingKind.Lf, LineEndingKind.Cr, LineEndingKind.CrLf];
        Checksums = new ObservableCollection<PeriodicChecksumOption>();
        RebuildChecksums();
        SelectedChecksum = Checksums[0];

        IsConnected = _workspace.Session.State == SessionState.Connected;
        UpdateStatus(_workspace.PeriodicSender.Status);

        _workspace.Session.StateChanged += OnSessionStateChanged;
        _workspace.PeriodicSender.StatusChanged += OnPeriodicStatusChanged;
        _localization.LanguageChanged += OnLanguageChanged;
    }

    public PayloadFormat[] Formats { get; }

    public LineEndingKind[] LineEndings { get; }

    public ObservableCollection<PeriodicChecksumOption> Checksums { get; }

    public bool CanEditOptions => !IsRunning;

    public bool CanToggle => IsRunning || (IsConnected && !string.IsNullOrEmpty(PayloadText));

    [RelayCommand]
    public void UseComposerText()
    {
        var response = _messenger.Send(new RequestComposerSnapshotMessage());
        if (response.HasReceivedResponse && response.Response is { } req)
        {
            PayloadText = req.RawInput;
            SelectedFormat = req.Format;
            SelectedLineEnding = req.LineEnding;
            var checksumId = string.IsNullOrWhiteSpace(req.ChecksumProviderId) ? "none" : req.ChecksumProviderId;
            var match = Checksums.FirstOrDefault(c => c.Id.Equals(checksumId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                SelectedChecksum = match;
            }
        }
    }

    [RelayCommand]
    public async Task ToggleStartStopAsync()
    {
        ValidationError = string.Empty;

        if (IsRunning)
        {
            await _workspace.PeriodicSender.StopAsync();
            return;
        }

        var interval = double.IsNaN(IntervalMs) ? 1000 : Math.Max(10, (int)Math.Round(IntervalMs));
        int? maxRepeat = double.IsNaN(MaxCount) || MaxCount <= 0 ? null : (int)Math.Round(MaxCount);
        var checksumId = SelectedChecksum is null || string.Equals(SelectedChecksum.Id, "none", StringComparison.OrdinalIgnoreCase)
            ? null
            : SelectedChecksum.Id;

        var request = new SendRequest(
            RawInput: PayloadText,
            Format: SelectedFormat,
            Encoding: _workspace.DisplayOptions.Encoding,
            LineEnding: SelectedFormat == PayloadFormat.Hex ? LineEndingKind.None : SelectedLineEnding,
            ChecksumProviderId: checksumId);

        try
        {
            // Reverse mutual exclusion: end any interactive sequence before the first periodic
            // frame goes out, so the two TX sources can never overlap on the wire.
            await _workspace.StopInteractiveSequenceAsync();
            _workspace.PeriodicSender.Start(_workspace.Session, new PeriodicSendOptions(request, interval, maxRepeat));
        }
        catch (SerialTransportException ex)
        {
            ValidationError = ErrorMessageMapper.FormatSerialError(_localization, ex.Kind, _workspace.Session.CurrentPort?.PortName, ex.Message);
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_ErrorTitle"),
                ValidationError,
                InfoBarSeverity.Error));
        }
        catch (ArgumentOutOfRangeException ex)
        {
            ValidationError = ex.Message;
        }
    }

    partial void OnPayloadTextChanged(string value) => OnPropertyChanged(nameof(CanToggle));

    partial void OnIsConnectedChanged(bool value) => OnPropertyChanged(nameof(CanToggle));

    partial void OnIsRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEditOptions));
        OnPropertyChanged(nameof(CanToggle));
    }

    private void UpdateStatus(PeriodicSendStatus status)
    {
        IsRunning = status.IsRunning;
        ToggleButtonLabel = status.IsRunning
            ? _localization.GetString("PeriodicSend_StopLabel")
            : _localization.GetString("PeriodicSend_StartLabel");
        SentCountText = _localization.Format("PeriodicSend_SentCountFormat", status.SentCount);
    }

    private void RebuildChecksums()
    {
        var previousId = SelectedChecksum?.Id ?? "none";
        Checksums.Clear();
        foreach (var provider in _checksumRegistry.All)
        {
            Checksums.Add(new PeriodicChecksumOption
            {
                Id = provider.Id,
                Label = _localization.GetString(provider.DisplayNameKey),
            });
        }

        SelectedChecksum = Checksums.FirstOrDefault(c => c.Id.Equals(previousId, StringComparison.OrdinalIgnoreCase))
            ?? (Checksums.Count > 0 ? Checksums[0] : null);
    }

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e) =>
        _dispatcher.Enqueue(() => IsConnected = e.NewState == SessionState.Connected);

    private void OnPeriodicStatusChanged(object? sender, PeriodicSendStatus status) =>
        _dispatcher.Enqueue(() => UpdateStatus(status));

    private void OnLanguageChanged(object? sender, string e) =>
        _dispatcher.Enqueue(() =>
        {
            RebuildChecksums();
            UpdateStatus(_workspace.PeriodicSender.Status);
        });

    public void Dispose()
    {
        _workspace.Session.StateChanged -= OnSessionStateChanged;
        _workspace.PeriodicSender.StatusChanged -= OnPeriodicStatusChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
    }
}
