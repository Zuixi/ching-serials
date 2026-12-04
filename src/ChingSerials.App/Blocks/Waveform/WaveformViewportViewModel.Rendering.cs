using ChingSerials.Core.Waveform;

namespace ChingSerials.App.Blocks.Waveform;

public sealed partial class WaveformViewportViewModel
{
    private WaveformXAxisMode _xAxisMode = WaveformXAxisMode.TimeSeconds;
    private WaveformYScaleMode _yScaleMode = WaveformYScaleMode.IndependentPerChannel;
    private bool _isSharedAxisLayout;
    private int _focusedChannelIndex;

    public void ApplyTheme(bool isDark)
    {
        _isDarkTheme = isDark;
        EnqueueSurfaceCommand((surface, plot) => surface.ApplyTheme(plot, isDark));
    }

    public void FocusChannel(int index)
    {
        if (index < 0 || index >= Math.Min(_channelInfos.Count, MaxChannels))
        {
            return;
        }

        _focusedChannelIndex = index;
        UpdateFocusIndicators();
        EnqueueSurfaceCommand((surface, plot) => surface.SetFocusedChannel(plot, index));
    }

    public void NotifyManualYInteraction()
    {
        if (_yScaleMode == WaveformYScaleMode.LockedManual)
        {
            return;
        }

        YScaleIndex = (int)WaveformYScaleMode.LockedManual;
    }

    internal void NotifyFramePresented(PlotFrameSnapshot snapshot)
    {
        if (_isDisposed || !_isAttached || Channels.Count == 0)
        {
            return;
        }

        var count = Math.Min(Channels.Count, Math.Min(snapshot.LatestValues.Length, snapshot.HasLatestValue.Length));
        for (var i = 0; i < count; i++)
        {
            if (!snapshot.HasLatestValue[i])
            {
                continue;
            }

            var formatted = FormatValue(snapshot.LatestValues[i]);
            if (!string.Equals(Channels[i].LatestValueText, formatted, StringComparison.Ordinal))
            {
                Channels[i].LatestValueText = formatted;
            }
        }
    }

    internal void NotifyCrosshairReadout(CrosshairReadoutSnapshot readout)
    {
        if (_isDisposed || !_isAttached || !double.IsFinite(readout.DataX))
        {
            return;
        }

        var formattedHeader = _localization.Format("Waveform_CrosshairFormat", readout.DataX);
        if (!string.Equals(CrosshairText, formattedHeader, StringComparison.Ordinal))
        {
            CrosshairText = formattedHeader;
        }

        if (!IsCrosshairActive)
        {
            IsCrosshairActive = true;
        }

        var uiCount = Math.Min(Channels.Count, Math.Min(readout.Values.Length, readout.HasValues.Length));
        for (var i = 0; i < uiCount; i++)
        {
            var next = readout.HasValues[i]
                ? FormatValue(readout.Values[i])
                : "—";
            if (!string.Equals(Channels[i].CrosshairValueText, next, StringComparison.Ordinal))
            {
                Channels[i].CrosshairValueText = next;
            }
        }
    }

    public void NotifyCrosshairExited()
    {
        if (!IsCrosshairActive && string.IsNullOrEmpty(CrosshairText))
        {
            return;
        }

        IsCrosshairActive = false;
        CrosshairText = string.Empty;
        foreach (var item in Channels)
        {
            if (!string.Equals(item.CrosshairValueText, "—", StringComparison.Ordinal))
            {
                item.CrosshairValueText = "—";
            }
        }
    }

    private void OnTick(object? sender, object e)
    {
        if (_isDisposed || !_isAttached || _plotControl is null || _channelInfos.Count == 0 || IsPaused)
        {
            return;
        }

        _plotControl.RequestDataTick();
    }

    private void UpdateFocusIndicators()
    {
        if (_focusedChannelIndex >= Channels.Count)
        {
            _focusedChannelIndex = 0;
        }

        for (var i = 0; i < Channels.Count; i++)
        {
            var focused = !_isSharedAxisLayout && i == _focusedChannelIndex;
            if (Channels[i].IsFocused != focused)
            {
                Channels[i].IsFocused = focused;
            }
        }
    }
}
