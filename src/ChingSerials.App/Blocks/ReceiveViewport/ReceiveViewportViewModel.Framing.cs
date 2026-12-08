using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Processing;
using CommunityToolkit.Mvvm.Input;

namespace ChingSerials.App.Blocks.ReceiveViewport;

public sealed partial class ReceiveViewportViewModel
{
    public event EventHandler? DisplayConfigurationChanged;

    public ReceiveViewMode ViewMode => _appliedDisplayOptions.ViewMode;

    public EncodingOptionItem SelectedEncoding
    {
        get => _selectedEncoding;
        set
        {
            if (value is not null && _workspace.DisplayOptions.Encoding != value.Kind)
            {
                _workspace.UpdateDisplayOptions(d => d with { Encoding = value.Kind });
            }
        }
    }

    public bool ShowTimestamps
    {
        get => _appliedDisplayOptions.ShowTimestamps;
        set
        {
            if (_workspace.DisplayOptions.ShowTimestamps != value)
            {
                _workspace.UpdateDisplayOptions(d => d with { ShowTimestamps = value });
            }
        }
    }

    public bool ShowTxFrames
    {
        get => _appliedDisplayOptions.ShowTxFrames;
        set
        {
            if (_workspace.DisplayOptions.ShowTxFrames != value)
            {
                _workspace.UpdateDisplayOptions(d => d with { ShowTxFrames = value });
            }
        }
    }

    public bool ParseAnsiColors
    {
        get => _appliedDisplayOptions.ParseAnsiColors;
        set
        {
            if (_workspace.DisplayOptions.ParseAnsiColors != value)
            {
                _workspace.UpdateDisplayOptions(d => d with { ParseAnsiColors = value });
            }
        }
    }

    public double ViewportFontSize => _appliedDisplayOptions.FontSize;

    public string ViewportFontFamily => _appliedDisplayOptions.FontFamily;

    [RelayCommand]
    public void SetTextMode() => _workspace.UpdateDisplayOptions(d => d with { ViewMode = ReceiveViewMode.Text });

    [RelayCommand]
    public void SetHexMode() => _workspace.UpdateDisplayOptions(d => d with { ViewMode = ReceiveViewMode.Hex });

    [RelayCommand]
    public void SetHexAsciiMode() => _workspace.UpdateDisplayOptions(d => d with { ViewMode = ReceiveViewMode.HexAscii });

    [RelayCommand]
    public void SelectEncoding(EncodingOptionItem? option)
    {
        if (option is not null && _workspace.DisplayOptions.Encoding != option.Kind)
        {
            _workspace.UpdateDisplayOptions(d => d with { Encoding = option.Kind });
        }
    }

    [RelayCommand]
    public void ToggleShowTimestamps() => _workspace.UpdateDisplayOptions(d => d with { ShowTimestamps = !d.ShowTimestamps });

    [RelayCommand]
    public void ToggleShowTxFrames() => _workspace.UpdateDisplayOptions(d => d with { ShowTxFrames = !d.ShowTxFrames });

    [RelayCommand]
    public void ToggleParseAnsiColors() => _workspace.UpdateDisplayOptions(d => d with { ParseAnsiColors = !d.ParseAnsiColors });

    [RelayCommand]
    public void SetDelimiterPreset(string? preset)
    {
        if (!string.IsNullOrEmpty(preset))
        {
            FramingDelimiterText = preset;
        }
    }

    public void Receive(SyncFramingOptionsMessage message) =>
        _dispatcher.Enqueue(SyncFromSessionFraming);

    partial void OnSelectedFramingModeChanged(FramingModeOptionItem value)
    {
        OnPropertyChanged(nameof(IsDelimiterMode));
        OnPropertyChanged(nameof(IsFramingTimeoutVisible));

        if (!_isInitializing && value is not null)
        {
            var current = _workspace.GetFramingOptions();
            var prevInit = _isInitializing;
            _isInitializing = true;
            try
            {
                FramingTimeoutMs = value.Mode == FramingMode.Delimiter
                    ? current.TextFallbackTimeoutMs
                    : current.IdleTimeoutMs;
            }
            finally
            {
                _isInitializing = prevInit;
            }

            ApplyFramingOptions();
        }
    }

    partial void OnFramingTimeoutMsChanged(double value)
    {
        if (!_isInitializing)
        {
            ApplyFramingOptions();
        }
    }

    partial void OnFramingDelimiterTextChanged(string value)
    {
        if (_isInitializing)
        {
            return;
        }

        if (DelimiterParser.TryParseDelimiterByte(value, out _))
        {
            FramingDelimiterError = string.Empty;
            OnPropertyChanged(nameof(HasFramingDelimiterError));
            ApplyFramingOptions();
        }
        else
        {
            FramingDelimiterError = _localization.GetString("ReceiveViewport_InvalidDelimiterError");
            OnPropertyChanged(nameof(HasFramingDelimiterError));
        }
    }

    private void ApplyFramingOptions()
    {
        if (SelectedFramingMode is null)
        {
            return;
        }

        var current = _workspace.GetFramingOptions();
        var rawMs = double.IsNaN(FramingTimeoutMs) ? 20.0 : FramingTimeoutMs;
        var clampedTimeout = Math.Clamp((int)Math.Round(rawMs), 5, 5000);
        var updated = SelectedFramingMode.Mode == FramingMode.Delimiter
            ? current with
            {
                Mode = FramingMode.Delimiter,
                TextFallbackTimeoutMs = clampedTimeout,
                DelimiterByte = DelimiterParser.TryParseDelimiterByte(FramingDelimiterText, out var parsedByte)
                    ? parsedByte
                    : current.DelimiterByte,
            }
            : current with
            {
                Mode = SelectedFramingMode.Mode,
                IdleTimeoutMs = clampedTimeout,
            };

        _workspace.UpdateFraming(updated, _workspace.DisplayOptions.ViewMode);
    }

    private void SyncFromSessionFraming()
    {
        var current = _workspace.GetFramingOptions();
        var prevInit = _isInitializing;
        _isInitializing = true;
        try
        {
            SelectedFramingMode = FramingModeOptions.FirstOrDefault(o => o.Mode == current.Mode) ?? FramingModeOptions[0];
            FramingTimeoutMs = current.Mode == FramingMode.Delimiter
                ? current.TextFallbackTimeoutMs
                : current.IdleTimeoutMs;
            FramingDelimiterText = DelimiterParser.FormatDelimiterByte(current.DelimiterByte);
            FramingDelimiterError = string.Empty;
        }
        finally
        {
            _isInitializing = prevInit;
        }

        OnPropertyChanged(nameof(IsDelimiterMode));
        OnPropertyChanged(nameof(IsFramingTimeoutVisible));
        OnPropertyChanged(nameof(HasFramingDelimiterError));
    }

    private EncodingOptionItem ResolveEncodingOption(TextEncodingKind kind)
    {
        for (var i = 0; i < EncodingOptions.Length; i++)
        {
            if (EncodingOptions[i].Kind == kind)
            {
                return EncodingOptions[i];
            }
        }

        return EncodingOptions[0];
    }

    private void OnWorkspaceDisplayOptionsChanged(object? sender, DisplayOptions options) =>
        _dispatcher.Enqueue(() => ApplyLatestDisplayOptions(triggerReproject: true));

    private void ApplyLatestDisplayOptions(bool triggerReproject)
    {
        if (_disposed)
        {
            return;
        }

        var prev = _appliedDisplayOptions;
        var next = _workspace.DisplayOptions;
        if (next == prev)
        {
            return;
        }

        if (_pendingZoomPersistSize is { } pendingSize
            && Math.Abs(next.FontSize - pendingSize) >= 0.05)
        {
            CancelPendingZoomPersistCts();
        }

        _appliedDisplayOptions = next;

        var viewModeChanged = prev.ViewMode != next.ViewMode;
        var encodingChanged = prev.Encoding != next.Encoding;
        var timestampsChanged = prev.ShowTimestamps != next.ShowTimestamps;
        var showTxChanged = prev.ShowTxFrames != next.ShowTxFrames;
        var ansiChanged = prev.ParseAnsiColors != next.ParseAnsiColors;
        var fontSizeChanged = Math.Abs(prev.FontSize - next.FontSize) >= 1e-6;
        var fontFamilyChanged = !string.Equals(prev.FontFamily, next.FontFamily, StringComparison.Ordinal);
        var busFilterChanged = prev.BusChannelFilter != next.BusChannelFilter;
        var wrappingChanged = (prev.ViewMode == ReceiveViewMode.Text) != (next.ViewMode == ReceiveViewMode.Text);

        if (viewModeChanged)
        {
            OnPropertyChanged(nameof(ViewMode));
            OnPropertyChanged(nameof(IsTextMode));
            OnPropertyChanged(nameof(IsHexMode));
            OnPropertyChanged(nameof(IsHexAsciiMode));
            OnPropertyChanged(nameof(WrapsPayload));
            if (next.ViewMode != ReceiveViewMode.Text)
            {
                ShowGarbledHint = false;
                HideLineEndingHintProgrammatically();
            }
        }

        if (encodingChanged)
        {
            _selectedEncoding = ResolveEncodingOption(next.Encoding);
            OnPropertyChanged(nameof(SelectedEncoding));
        }

        if (timestampsChanged)
        {
            OnPropertyChanged(nameof(ShowTimestamps));
        }

        if (showTxChanged)
        {
            OnPropertyChanged(nameof(ShowTxFrames));
        }

        if (ansiChanged)
        {
            OnPropertyChanged(nameof(ParseAnsiColors));
        }

        if (fontSizeChanged)
        {
            OnPropertyChanged(nameof(ViewportFontSize));
        }

        if (fontFamilyChanged)
        {
            OnPropertyChanged(nameof(ViewportFontFamily));
        }

        if (fontSizeChanged || fontFamilyChanged)
        {
            UpdateFontReadouts();
        }

        if (busFilterChanged)
        {
            OnPropertyChanged(nameof(IsBusFilterAll));
            OnPropertyChanged(nameof(IsBusFilterA));
            OnPropertyChanged(nameof(IsBusFilterB));
        }

        // Tier 0 (pure presentation): notify the canvas once; zero frame reprojection.
        if (timestampsChanged || fontSizeChanged || fontFamilyChanged || wrappingChanged)
        {
            DisplayConfigurationChanged?.Invoke(this, EventArgs.Empty);
        }

        if (!triggerReproject)
        {
            return;
        }

        // Tier 2 (text representation) clears selection; Tier 1 (row filtering) preserves selection.
        var textRepresentationChanged = viewModeChanged || encodingChanged || ansiChanged;
        var rowFilterChanged = showTxChanged || busFilterChanged;
        if (textRepresentationChanged || rowFilterChanged)
        {
            StartBackgroundReproject(clearSelection: textRepresentationChanged, isWrapCatchUp: false);
        }
    }
}
