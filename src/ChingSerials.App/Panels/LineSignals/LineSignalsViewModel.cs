using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Panels.LineSignals;

public sealed partial class LineSignalsViewModel : ObservableObject, IDisposable
{
    private readonly ISessionWorkspace _workspace;
    private readonly ILocalizationService _localization;
    private readonly IUiDispatcher _dispatcher;
    private readonly IMessenger _messenger;

    private bool _syncingFromPins;

    [ObservableProperty]
    public partial bool IsConnected { get; set; }

    [ObservableProperty]
    public partial bool CanControlRts { get; set; }

    [ObservableProperty]
    public partial bool DtrEnabled { get; set; }

    [ObservableProperty]
    public partial bool RtsEnabled { get; set; }

    [ObservableProperty]
    public partial bool CtsHolding { get; set; }

    [ObservableProperty]
    public partial bool DsrHolding { get; set; }

    [ObservableProperty]
    public partial bool CdHolding { get; set; }

    [ObservableProperty]
    public partial bool RiHolding { get; set; }

    [ObservableProperty]
    public partial bool ShowCdcDtrHint { get; set; }

    [ObservableProperty]
    public partial string RtsTooltip { get; set; }

    public LineSignalsViewModel(
        ISessionWorkspace workspace,
        ILocalizationService localization,
        IUiDispatcher dispatcher,
        IMessenger messenger)
    {
        _workspace = workspace;
        _localization = localization;
        _dispatcher = dispatcher;
        _messenger = messenger;

        RtsTooltip = string.Empty;

        _workspace.Session.StateChanged += OnSessionStateChanged;
        _workspace.Session.PinChanged += OnPinChanged;
        _localization.LanguageChanged += OnLanguageChanged;

        RefreshFromSession();
    }

    [RelayCommand]
    public async Task SendBreakAsync()
    {
        if (!IsConnected)
        {
            return;
        }

        try
        {
            await _workspace.Session.SendBreakAsync(250);
        }
        catch (SerialTransportException ex)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_ErrorTitle"),
                ErrorMessageMapper.FormatSerialError(_localization, ex.Kind, _workspace.Session.CurrentPort?.PortName, ex.Message),
                InfoBarSeverity.Error));
        }
    }

    partial void OnDtrEnabledChanged(bool value)
    {
        if (_syncingFromPins || !IsConnected)
        {
            return;
        }

        _workspace.Session.SetDtr(value);
        UpdateCdcHint();
    }

    partial void OnRtsEnabledChanged(bool value)
    {
        if (_syncingFromPins || !CanControlRts)
        {
            return;
        }

        _workspace.Session.SetRts(value);
    }

    private void RefreshFromSession()
    {
        var session = _workspace.Session;
        IsConnected = session.State == SessionState.Connected;
        var hwRts = session.CurrentConfig.FlowControl is SerialFlowControl.RtsCts or SerialFlowControl.RtsCtsXonXoff;
        CanControlRts = IsConnected && !hwRts;
        RtsTooltip = hwRts ? _localization.GetString("LineSignals_RtsDisabledTooltip") : string.Empty;

        ApplyPins(session.CurrentPins);
        UpdateCdcHint();
    }

    private void ApplyPins(PinSignals pins)
    {
        _syncingFromPins = true;
        try
        {
            DtrEnabled = pins.Dtr;
            RtsEnabled = pins.Rts;
            CtsHolding = pins.Cts;
            DsrHolding = pins.Dsr;
            CdHolding = pins.Cd;
            RiHolding = pins.Ri;
        }
        finally
        {
            _syncingFromPins = false;
        }
    }

    private void UpdateCdcHint()
    {
        var session = _workspace.Session;
        ShowCdcDtrHint = session.State == SessionState.Connected
            && (session.CurrentPort?.IsUsb ?? false)
            && !DtrEnabled
            && session.Traffic.RxBytes == 0;
    }

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e) =>
        _dispatcher.Enqueue(RefreshFromSession);

    private void OnPinChanged(object? sender, PinSignals pins) =>
        _dispatcher.Enqueue(() =>
        {
            ApplyPins(pins);
            UpdateCdcHint();
        });

    private void OnLanguageChanged(object? sender, string e) =>
        _dispatcher.Enqueue(RefreshFromSession);

    public void Dispose()
    {
        _workspace.Session.StateChanged -= OnSessionStateChanged;
        _workspace.Session.PinChanged -= OnPinChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
    }
}
