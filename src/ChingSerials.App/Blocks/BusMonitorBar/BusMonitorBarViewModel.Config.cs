using System.Globalization;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChingSerials.App.Blocks.BusMonitorBar;

public sealed partial class BusMonitorBarViewModel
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

    [ObservableProperty]
    public partial string BaudRateText { get; set; }

    [ObservableProperty]
    public partial int DataBits { get; set; }

    [ObservableProperty]
    public partial SerialParity Parity { get; set; }

    [ObservableProperty]
    public partial SerialStopBits StopBits { get; set; }

    [ObservableProperty]
    public partial bool HasValidBaudA { get; set; }

    [ObservableProperty]
    public partial string BaudValidationErrorA { get; set; }

    [ObservableProperty]
    public partial string BaudRateTextB { get; set; }

    [ObservableProperty]
    public partial int DataBitsB { get; set; }

    [ObservableProperty]
    public partial SerialParity ParityB { get; set; }

    [ObservableProperty]
    public partial SerialStopBits StopBitsB { get; set; }

    [ObservableProperty]
    public partial bool HasValidBaudB { get; set; }

    [ObservableProperty]
    public partial string BaudValidationErrorB { get; set; }

    [ObservableProperty]
    public partial bool UseIndependentChannelBConfig { get; set; }

    [ObservableProperty]
    public partial string ConfigSummary { get; set; }

    [ObservableProperty]
    public partial string ChannelPinsAText { get; set; }

    [ObservableProperty]
    public partial string ChannelPinsBText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLogLayout))]
    [NotifyPropertyChangedFor(nameof(IsSplitLayout))]
    [NotifyPropertyChangedFor(nameof(IsPlotLayout))]
    [NotifyPropertyChangedFor(nameof(LayoutTooltip))]
    public partial CenterLayoutMode CenterLayout { get; set; }

    public bool HasValidConfig =>
        HasValidBaudA && (!UseIndependentChannelBConfig || HasValidBaudB);

    public bool IsLogLayout => CenterLayout == CenterLayoutMode.LogOnly;

    public bool IsSplitLayout => CenterLayout == CenterLayoutMode.Split;

    public bool IsPlotLayout => CenterLayout == CenterLayoutMode.PlotOnly;

    public string LayoutTooltip =>
        _localization.Format("ConnectionBar_LayoutPillTooltip", LocalizedLayoutName(CenterLayout));

    [RelayCommand]
    public void SetLogLayout() => ApplyLayout(CenterLayoutMode.LogOnly);

    [RelayCommand]
    public void SetSplitLayout() => ApplyLayout(CenterLayoutMode.Split);

    [RelayCommand]
    public void SetPlotLayout() => ApplyLayout(CenterLayoutMode.PlotOnly);

    partial void OnBaudRateTextChanged(string value) => ValidateBaud(isChannelA: true, value);

    partial void OnBaudRateTextBChanged(string value) => ValidateBaud(isChannelA: false, value);

    partial void OnDataBitsChanged(int value) => OnConfigFieldChanged();

    partial void OnParityChanged(SerialParity value) => OnConfigFieldChanged();

    partial void OnStopBitsChanged(SerialStopBits value) => OnConfigFieldChanged();

    partial void OnDataBitsBChanged(int value) => OnConfigFieldChanged();

    partial void OnParityBChanged(SerialParity value) => OnConfigFieldChanged();

    partial void OnStopBitsBChanged(SerialStopBits value) => OnConfigFieldChanged();

    partial void OnUseIndependentChannelBConfigChanged(bool value) => OnConfigFieldChanged();

    private void InitializeConfiguration()
    {
        var config = _workspace.SharedOrChannelAConfig;
        BaudRateText = config.BaudRate.ToString(CultureInfo.InvariantCulture);
        DataBits = config.DataBits;
        Parity = config.Parity;
        StopBits = config.StopBits;

        BaudRateTextB = BaudRateText;
        DataBitsB = config.DataBits;
        ParityB = config.Parity;
        StopBitsB = config.StopBits;

        HasValidBaudA = true;
        HasValidBaudB = true;
        BaudValidationErrorA = string.Empty;
        BaudValidationErrorB = string.Empty;
        UseIndependentChannelBConfig = false;
        ConfigSummary = string.Empty;
        ChannelPinsAText = string.Empty;
        ChannelPinsBText = string.Empty;
        CenterLayout = _workspace.CenterLayout;
        RefreshConfigSummary();
    }

    private void ApplyConfigurationToWorkspace()
    {
        _workspace.SelectedPortA = SelectedPortAItem?.Descriptor;
        _workspace.SelectedPortB = SelectedPortBItem?.Descriptor;
        _workspace.AliasA = AliasAText;
        _workspace.AliasB = AliasBText;

        _workspace.SharedOrChannelAConfig = BuildConfig(BaudRateText, DataBits, Parity, StopBits);
        _workspace.UseIndependentChannelBConfig = UseIndependentChannelBConfig;
        _workspace.IndependentChannelBConfig = UseIndependentChannelBConfig
            ? BuildConfig(BaudRateTextB, DataBitsB, ParityB, StopBitsB)
            : null;
    }

    private static SerialConfig BuildConfig(
        string baudText,
        int dataBits,
        SerialParity parity,
        SerialStopBits stopBits)
    {
        var baud = BaudRateRules.TryParse(baudText, out var parsed) ? parsed : 115200;
        return new SerialConfig(
            BaudRate: baud,
            DataBits: dataBits,
            Parity: parity,
            StopBits: stopBits,
            FlowControl: SerialFlowControl.None,
            InitialDtr: false,
            InitialRts: false);
    }

    private void ValidateBaud(bool isChannelA, string? value)
    {
        var valid = BaudRateRules.TryParse(value, out _);
        if (isChannelA)
        {
            HasValidBaudA = valid;
            BaudValidationErrorA = valid
                ? string.Empty
                : _localization.Format(
                    "BusMonitorBar_InvalidBaudError",
                    BaudRateRules.MinBaudRate,
                    BaudRateRules.MaxBaudRate);
        }
        else
        {
            HasValidBaudB = valid;
            BaudValidationErrorB = valid
                ? string.Empty
                : _localization.Format(
                    "BusMonitorBar_InvalidBaudError",
                    BaudRateRules.MinBaudRate,
                    BaudRateRules.MaxBaudRate);
        }

        OnConfigFieldChanged();
    }

    private void OnConfigFieldChanged()
    {
        OnPropertyChanged(nameof(HasValidConfig));
        OnPropertyChanged(nameof(CanStartMonitoring));
        OnPropertyChanged(nameof(CanToggleMonitoring));
        RefreshConfigSummary();
    }

    private void RefreshConfigSummary()
    {
        var baudLabel = string.IsNullOrWhiteSpace(BaudRateText) ? "115200" : BaudRateText.Trim();
        var framing = $"{DataBits}{ParityChar(Parity)}{StopText(StopBits)}";
        ConfigSummary = _localization.Format(
            "BusMonitorBar_ConfigSummaryFormat",
            baudLabel,
            framing,
            _localization.GetString("BusMonitorBar_PassiveBadge"));
    }

    private void RefreshPins()
    {
        var aliasA = string.IsNullOrWhiteSpace(AliasAText) ? "A" : AliasAText;
        var aliasB = string.IsNullOrWhiteSpace(AliasBText) ? "B" : AliasBText;
        ChannelPinsAText = FormatPins(aliasA, _workspace.MonitorSession.CurrentPinsA);
        ChannelPinsBText = FormatPins(aliasB, _workspace.MonitorSession.CurrentPinsB);
    }

    private static string FormatPins(string label, PinSignals pins) =>
        $"{label}: CTS {Mark(pins.Cts)} · DSR {Mark(pins.Dsr)} · CD {Mark(pins.Cd)} · RI {Mark(pins.Ri)}";

    private static string Mark(bool value) => value ? "●" : "○";

    private void ApplyLayout(CenterLayoutMode mode)
    {
        _workspace.SetCenterLayout(mode);
        CenterLayout = mode;
    }

    private void OnWorkspaceCenterLayoutChanged(object? sender, CenterLayoutMode mode) =>
        _dispatcher.Enqueue(() => CenterLayout = mode);

    private string LocalizedLayoutName(CenterLayoutMode mode) =>
        _localization.GetString(mode switch
        {
            CenterLayoutMode.Split => "ConnectionBar_LayoutSplit",
            CenterLayoutMode.PlotOnly => "ConnectionBar_LayoutPlot",
            _ => "ConnectionBar_LayoutLog",
        });

    private static string ParityChar(SerialParity parity) =>
        parity switch
        {
            SerialParity.Odd => "O",
            SerialParity.Even => "E",
            SerialParity.Mark => "M",
            SerialParity.Space => "S",
            _ => "N",
        };

    private static string StopText(SerialStopBits stopBits) =>
        stopBits switch
        {
            SerialStopBits.OnePointFive => "1.5",
            SerialStopBits.Two => "2",
            _ => "1",
        };
}
