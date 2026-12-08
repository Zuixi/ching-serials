using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Processing;
using CommunityToolkit.Mvvm.Input;

namespace ChingSerials.App.Blocks.ReceiveViewport;

public sealed partial class ReceiveViewportViewModel
{
    [RelayCommand]
    public void SetTextMode() => _workspace.UpdateDisplayOptions(d => d with { ViewMode = ReceiveViewMode.Text });

    [RelayCommand]
    public void SetHexMode() => _workspace.UpdateDisplayOptions(d => d with { ViewMode = ReceiveViewMode.Hex });

    [RelayCommand]
    public void SetHexAsciiMode() => _workspace.UpdateDisplayOptions(d => d with { ViewMode = ReceiveViewMode.HexAscii });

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

    partial void OnSelectedEncodingChanged(EncodingOptionItem value)
    {
        if (!_isInitializing && value is not null && _workspace.DisplayOptions.Encoding != value.Kind)
        {
            _workspace.UpdateDisplayOptions(d => d with { Encoding = value.Kind });
        }
    }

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

    partial void OnShowTimestampsChanged(bool value)
    {
        if (!_isInitializing && _workspace.DisplayOptions.ShowTimestamps != value)
        {
            _workspace.UpdateDisplayOptions(d => d with { ShowTimestamps = value });
        }
    }

    partial void OnShowTxFramesChanged(bool value)
    {
        if (!_isInitializing && _workspace.DisplayOptions.ShowTxFrames != value)
        {
            _workspace.UpdateDisplayOptions(d => d with { ShowTxFrames = value });
        }
    }

    partial void OnParseAnsiColorsChanged(bool value)
    {
        if (!_isInitializing && _workspace.DisplayOptions.ParseAnsiColors != value)
        {
            _workspace.UpdateDisplayOptions(d => d with { ParseAnsiColors = value });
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

    private void SyncFromDisplayOptions(DisplayOptions options)
    {
        ViewMode = options.ViewMode;
        OnPropertyChanged(nameof(IsTextMode));
        OnPropertyChanged(nameof(IsHexMode));
        OnPropertyChanged(nameof(IsHexAsciiMode));
        OnPropertyChanged(nameof(WrapsPayload));

        var enc = EncodingOptions.FirstOrDefault(o => o.Kind == options.Encoding);
        if (enc is not null)
        {
            SelectedEncoding = enc;
        }

        ShowTimestamps = options.ShowTimestamps;
        ShowTxFrames = options.ShowTxFrames;
        ParseAnsiColors = options.ParseAnsiColors;
        ViewportFontSize = options.FontSize;
        ViewportFontFamily = options.FontFamily;
        UpdateFontReadouts();
        _lastBusChannelFilter = options.BusChannelFilter;

        OnPropertyChanged(nameof(IsBusFilterAll));
        OnPropertyChanged(nameof(IsBusFilterA));
        OnPropertyChanged(nameof(IsBusFilterB));

        if (options.ViewMode != ReceiveViewMode.Text)
        {
            ShowGarbledHint = false;
            HideLineEndingHintProgrammatically();
        }
    }

    private void OnWorkspaceDisplayOptionsChanged(object? sender, DisplayOptions options) =>
        _dispatcher.Enqueue(() =>
        {
            if (_pendingZoomPersistSize is { } pendingSize
                && Math.Abs(options.FontSize - pendingSize) >= 0.05)
            {
                CancelPendingZoomPersistCts();
            }

            var textRepresentationChanged = ViewMode != options.ViewMode
                || SelectedEncoding.Kind != options.Encoding
                || ParseAnsiColors != options.ParseAnsiColors;

            var needsReproject = textRepresentationChanged
                || ShowTimestamps != options.ShowTimestamps
                || ShowTxFrames != options.ShowTxFrames
                || _lastBusChannelFilter != options.BusChannelFilter;

            SyncFromDisplayOptions(options);

            if (needsReproject)
            {
                StartBackgroundReproject(clearSelection: textRepresentationChanged, isWrapCatchUp: false);
            }
        });
}
