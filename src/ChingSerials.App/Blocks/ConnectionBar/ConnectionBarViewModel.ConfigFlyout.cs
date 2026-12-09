using System.Collections.ObjectModel;
using System.Globalization;
using ChingSerials.Core;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChingSerials.App.Blocks.ConnectionBar;

public sealed partial class ConnectionBarViewModel
{
    public static readonly int[] DataBitsOptions = [5, 6, 7, 8];

    public static readonly SerialParity[] ParityOptions =
    [
        SerialParity.None,
        SerialParity.Odd,
        SerialParity.Even,
        SerialParity.Mark,
        SerialParity.Space,
    ];

    public static readonly SerialStopBits[] StopBitsOptions =
    [
        SerialStopBits.One,
        SerialStopBits.OnePointFive,
        SerialStopBits.Two,
    ];

    public static readonly SerialFlowControl[] FlowControlOptions =
    [
        SerialFlowControl.None,
        SerialFlowControl.RtsCts,
        SerialFlowControl.XonXoff,
        SerialFlowControl.RtsCtsXonXoff,
    ];

    [ObservableProperty]
    public partial string BaudRateText { get; set; }

    [ObservableProperty]
    public partial string BaudRatePlaceholder { get; set; }

    [ObservableProperty]
    public partial string BaudValidationError { get; set; }

    [ObservableProperty]
    public partial int DataBits { get; set; }

    [ObservableProperty]
    public partial SerialParity Parity { get; set; }

    [ObservableProperty]
    public partial SerialStopBits StopBits { get; set; }

    [ObservableProperty]
    public partial SerialFlowControl FlowControl { get; set; }

    [ObservableProperty]
    public partial bool InitialDtr { get; set; }

    [ObservableProperty]
    public partial bool InitialRts { get; set; }

    [ObservableProperty]
    public partial bool AutoReconnect { get; set; }

    [ObservableProperty]
    public partial string ConfigSummary { get; set; }

    [ObservableProperty]
    public partial string ConfigPresetBadge { get; set; }

    [ObservableProperty]
    public partial bool HasValidBaud { get; set; }

    public ObservableCollection<string> BaudRateOptions { get; }

    [RelayCommand]
    public void SetBaudRatePreset(string? baudRate)
    {
        if (!string.IsNullOrWhiteSpace(baudRate) && IsConfigEditable)
        {
            BaudRateText = baudRate;
        }
    }

    partial void OnBaudRateTextChanged(string value)
    {
        if (BaudRateRules.TryParse(value, out _))
        {
            HasValidBaud = true;
            BaudValidationError = string.Empty;
            ApplyConfigToWorkspace();
        }
        else
        {
            HasValidBaud = false;
            BaudValidationError = _localization.Format(
                "ConnectionBar_InvalidBaudError",
                BaudRateRules.MinBaudRate,
                BaudRateRules.MaxBaudRate);
        }

        OnPropertyChanged(nameof(CanToggleConnection));
    }

    partial void OnDataBitsChanged(int value) => ApplyConfigToWorkspace();

    partial void OnParityChanged(SerialParity value) => ApplyConfigToWorkspace();

    partial void OnStopBitsChanged(SerialStopBits value) => ApplyConfigToWorkspace();

    partial void OnFlowControlChanged(SerialFlowControl value) => ApplyConfigToWorkspace();

    partial void OnInitialDtrChanged(bool value) => ApplyConfigToWorkspace();

    partial void OnInitialRtsChanged(bool value) => ApplyConfigToWorkspace();

    partial void OnAutoReconnectChanged(bool value)
    {
        _workspace.Session.AutoReconnectEnabled = value;
        if (!_isUpdatingFromProfile)
        {
            PersistAutoReconnectSettingAsync(value).Forget();
        }
    }

    private void ApplyDeviceProfile(DeviceProfile profile)
    {
        _isUpdatingFromProfile = true;
        try
        {
            BaudRateText = profile.SerialConfig.BaudRate.ToString(CultureInfo.InvariantCulture);
            DataBits = profile.SerialConfig.DataBits;
            Parity = profile.SerialConfig.Parity;
            StopBits = profile.SerialConfig.StopBits;
            FlowControl = profile.SerialConfig.FlowControl;
            InitialDtr = profile.SerialConfig.InitialDtr;
            InitialRts = profile.SerialConfig.InitialRts;

            _workspace.PendingConfig = profile.SerialConfig;
            _workspace.ApplyProfileSendLineEnding(profile.SendLineEnding);
            _workspace.UpdateDisplayOptions(d => d with
            {
                ViewMode = profile.ViewMode,
                Encoding = profile.Encoding,
            });

            if (profile.Framing is not null)
            {
                _workspace.Session.UpdateFraming(profile.Framing, profile.ViewMode);
            }

            RebuildConfigSummary();
        }
        finally
        {
            _isUpdatingFromProfile = false;
        }
    }

    private void ApplyConfigToWorkspace()
    {
        if (!BaudRateRules.TryParse(BaudRateText, out var baud))
        {
            return;
        }

        var config = new SerialConfig(
            BaudRate: baud,
            DataBits: DataBits,
            Parity: Parity,
            StopBits: StopBits,
            FlowControl: FlowControl,
            InitialDtr: InitialDtr,
            InitialRts: InitialRts);

        _workspace.PendingConfig = config;
        RebuildConfigSummary();

        if (!_isUpdatingFromProfile && SelectedPortItem is not null)
        {
            SchedulePersistActiveProfile();
        }
    }

    private void SchedulePersistActiveProfile()
    {
        var previous = _profileSaveDebounceCts;
        var next = new CancellationTokenSource();
        _profileSaveDebounceCts = next;

        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }

            previous.Dispose();
        }

        PersistActiveProfileDebouncedAsync(next.Token).Forget();
    }

    private async Task PersistActiveProfileDebouncedAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(ProfileSaveDebounceMs, ct);
            await _workspace.PersistActiveProfileAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer config edit or ViewModel disposal.
        }
        catch (StorageException ex)
        {
            SurfaceStorageError(ex);
        }
    }

    private void RebuildConfigSummary()
    {
        var parityChar = Parity switch
        {
            SerialParity.None => "N",
            SerialParity.Odd => "O",
            SerialParity.Even => "E",
            SerialParity.Mark => "M",
            SerialParity.Space => "S",
            _ => "N",
        };

        var stopText = StopBits switch
        {
            SerialStopBits.One => "1",
            SerialStopBits.OnePointFive => "1.5",
            SerialStopBits.Two => "2",
            _ => "1",
        };

        var baudLabel = string.IsNullOrWhiteSpace(BaudRateText) ? "115200" : BaudRateText.Trim();
        ConfigSummary = $"{baudLabel} · {DataBits}{parityChar}{stopText}";

        var isCommon = BaudRateRules.TryParse(baudLabel, out var baud)
            && baud == 115200
            && DataBits == 8
            && Parity == SerialParity.None
            && StopBits == SerialStopBits.One;
        ConfigPresetBadge = _localization.GetString(
            isCommon ? "ConnectionBar_CommonConfigBadge" : "ConnectionBar_CustomConfigBadge");
    }

    private void RebuildBaudRateOptions()
    {
        BaudRateOptions.Clear();
        foreach (var rate in BaudRateRules.BuildOptions(_recentBaudRates))
        {
            BaudRateOptions.Add(rate.ToString(CultureInfo.InvariantCulture));
        }
    }

    private async Task PersistAutoReconnectSettingAsync(bool enabled)
    {
        try
        {
            await _settingsStore.SaveAsync(_settingsStore.Current with { AutoReconnect = enabled });
        }
        catch (StorageException)
        {
            // Ignore non-fatal settings write failure.
        }
    }
}
