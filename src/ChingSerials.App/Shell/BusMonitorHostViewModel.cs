using ChingSerials.App.Services;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Shell;

/// <summary>
/// Host state for a strictly passive Bus Monitor tab. Tool shelf, send composer, periodic sender,
/// auto-reply, and line-signal controls are intentionally absent.
/// </summary>
public sealed partial class BusMonitorHostViewModel : ObservableObject,
    IRecipient<ShowBannerMessage>,
    IRecipient<ToggleBusModbusDecoderMessage>,
    IDisposable
{
    private readonly IBusMonitorWorkspace _workspace;
    private readonly ITabShellCoordinator _tabShellCoordinator;
    private readonly ILocalizationService _localization;
    private readonly IUiDispatcher _dispatcher;
    private readonly IMessenger _messenger;

    private Guid? _bannerSwitchToTabId;

    [ObservableProperty]
    public partial bool IsBannerOpen { get; set; }

    [ObservableProperty]
    public partial string BannerTitle { get; set; }

    [ObservableProperty]
    public partial string BannerMessage { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity BannerSeverity { get; set; }

    [ObservableProperty]
    public partial bool HasBannerAction { get; set; }

    [ObservableProperty]
    public partial string BannerActionLabel { get; set; }

    [ObservableProperty]
    public partial bool IsModbusDecoderOpen { get; set; }

    public BusMonitorHostViewModel(
        IBusMonitorWorkspace workspace,
        ITabShellCoordinator tabShellCoordinator,
        ILocalizationService localization,
        IUiDispatcher dispatcher,
        IMessenger messenger)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(tabShellCoordinator);
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(messenger);

        _workspace = workspace;
        _tabShellCoordinator = tabShellCoordinator;
        _localization = localization;
        _dispatcher = dispatcher;
        _messenger = messenger;

        BannerTitle = string.Empty;
        BannerMessage = string.Empty;
        BannerActionLabel = string.Empty;
        BannerSeverity = InfoBarSeverity.Error;

        _workspace.Recorder.ErrorOccurred += OnRecorderError;
        _localization.LanguageChanged += OnLanguageChanged;
        _messenger.Register<ShowBannerMessage>(this);
        _messenger.Register<ToggleBusModbusDecoderMessage>(this);
    }

    [RelayCommand]
    public void CloseModbusDecoder() => SetModbusDecoderOpen(false);

    public void Receive(ToggleBusModbusDecoderMessage message) =>
        _dispatcher.Enqueue(() => SetModbusDecoderOpen(!IsModbusDecoderOpen));

    private void SetModbusDecoderOpen(bool open)
    {
        if (IsModbusDecoderOpen == open)
        {
            return;
        }

        IsModbusDecoderOpen = open;
        _messenger.Send(new BusModbusDecoderStateChangedMessage(open));
    }

    [RelayCommand]
    public void DismissBanner() => IsBannerOpen = false;

    [RelayCommand]
    public void ExecuteBannerAction()
    {
        IsBannerOpen = false;
        if (_bannerSwitchToTabId is { } targetTabId)
        {
            _tabShellCoordinator.ActivateTab(targetTabId);
        }
    }

    public void Receive(ShowBannerMessage message) =>
        _dispatcher.Enqueue(() =>
        {
            BannerTitle = message.Title;
            BannerMessage = message.Message;
            BannerSeverity = message.Severity;
            _bannerSwitchToTabId = message.SwitchToTabId;
            BannerActionLabel = message.SwitchToTabId is null
                ? string.Empty
                : _localization.GetString("Banner_SwitchToTabButton");
            HasBannerAction = message.SwitchToTabId is not null;
            IsBannerOpen = true;
        });

    private void OnRecorderError(object? sender, FileRecorderErrorEventArgs e) =>
        Receive(new ShowBannerMessage(
            _localization.GetString("Banner_RecordingErrorTitle"),
            ErrorMessageMapper.FormatStorageError(_localization, e.Kind, e.Detail, e.FilePath),
            InfoBarSeverity.Error));

    private void OnLanguageChanged(object? sender, string e) =>
        _dispatcher.Enqueue(() =>
        {
            if (_bannerSwitchToTabId is not null)
            {
                BannerActionLabel = _localization.GetString("Banner_SwitchToTabButton");
            }
        });

    public void Dispose()
    {
        _workspace.Recorder.ErrorOccurred -= OnRecorderError;
        _localization.LanguageChanged -= OnLanguageChanged;
        _messenger.UnregisterAll(this);
    }
}
