using System.Globalization;
using ChingSerials.Core.Waveform;

namespace ChingSerials.App.Blocks.Waveform;

public sealed partial class WaveformViewportViewModel
{
    private IReadOnlyList<WaveformChannelInfo> _channelInfos = [];

    private void RefreshSignalsFromChannels(bool force)
    {
        var infos = _engine.GetChannels();
        var structureChanged = force
            || infos.Count != _channelInfos.Count
            || !KeysMatch(infos);
        _channelInfos = infos;

        if (structureChanged)
        {
            RebuildChannelItems(infos);
        }
        else
        {
            for (var i = 0; i < infos.Count && i < Channels.Count; i++)
            {
                if (!string.Equals(Channels[i].DisplayName, infos[i].DisplayName, StringComparison.Ordinal))
                {
                    Channels[i].DisplayName = infos[i].DisplayName;
                }

                Channels[i].LatestValueText = FormatValue(infos[i].LatestValue);
            }
        }

        HasChannels = infos.Count > 0;
        if (!HasChannels)
        {
            RemoveAllSignals();
        }

        if (_plot is not null)
        {
            if (structureChanged)
            {
                RebuildAxes();
            }
            else
            {
                UpdateAxisAppearance();
            }

            _plotControl?.Refresh();
        }
    }

    private bool KeysMatch(IReadOnlyList<WaveformChannelInfo> infos)
    {
        for (var i = 0; i < infos.Count; i++)
        {
            if (!string.Equals(Channels[i].Key, infos[i].Key, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private void RebuildChannelItems(IReadOnlyList<WaveformChannelInfo> infos)
    {
        var previous = Channels.ToDictionary(static c => c.Key, StringComparer.Ordinal);
        Channels.Clear();

        for (var i = 0; i < infos.Count && i < MaxChannels; i++)
        {
            var info = infos[i];
            var item = new WaveformChannelItem(
                i,
                info.Key,
                info.DisplayName,
                _channelPalette[i % _channelPalette.Length]);
            item.LatestValueText = FormatValue(info.LatestValue);
            item.IsFocused = i == _focusedChannelIndex;

            if (previous.TryGetValue(info.Key, out var oldItem))
            {
                item.IsVisible = oldItem.IsVisible;
            }

            Channels.Add(item);
        }

        RemoveStaleSignals(infos.Count);
        EnsureSignals(infos.Count);
    }

    private void EnsureSignals(int count)
    {
        if (_plot is null)
        {
            return;
        }

        var capacity = _engine.CapacityPerChannel;
        for (var i = 0; i < count && i < MaxChannels; i++)
        {
            if (_xs[i] is null || _xs[i]!.Length != capacity)
            {
                _xs[i] = new double[capacity];
                _ys[i] = new double[capacity];
                if (_signals[i] is { } existing)
                {
                    existing.Data = new ScottPlot.DataSources.SignalXYSourceDoubleArray(_xs[i]!, _ys[i]!);
                }
            }

            if (_signals[i] is null)
            {
                var sig = _plot.Add.SignalXY(_xs[i]!, _ys[i]!, Channels[i].PlotColor);
                sig.LineWidth = 1.4f;
                sig.MarkerSize = 0;
                sig.LegendText = Channels[i].DisplayName;
                sig.IsVisible = false;
                sig.MinRenderIndex = 0;
                sig.MaxRenderIndex = 0;
                _signals[i] = sig;
                _renderedCounts[i] = 0;
                _lastRenderedSeq[i] = -1;
            }
        }
    }

    private void RemoveStaleSignals(int keepCount)
    {
        if (_plot is null)
        {
            return;
        }

        for (var i = keepCount; i < MaxChannels; i++)
        {
            if (_signals[i] is { } sig)
            {
                _plot.Remove(sig);
                _signals[i] = null;
                _xs[i] = null;
                _ys[i] = null;
            }

            _renderedCounts[i] = 0;
            _lastRenderedSeq[i] = -1;
        }
    }

    private void RemoveAllSignals()
    {
        if (_plot is not null)
        {
            for (var i = 0; i < MaxChannels; i++)
            {
                if (_signals[i] is { } sig)
                {
                    _plot.Remove(sig);
                    _signals[i] = null;
                }
            }
        }
        else
        {
            Array.Clear(_signals);
        }

        Array.Clear(_xs);
        Array.Clear(_ys);
        Array.Clear(_renderedCounts);
        ResetRenderState();
    }

    public void ToggleChannelVisibility(WaveformChannelItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Index < 0 || item.Index >= _channelInfos.Count)
        {
            return;
        }

        item.IsVisible = !item.IsVisible;
        if (_signals[item.Index] is { } sig)
        {
            sig.IsVisible = item.IsVisible && _renderedCounts[item.Index] > 0;
        }

        UpdateYScale();
        _plotControl?.Refresh();
    }

    public void CommitChannelRename(WaveformChannelItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Index < 0 || item.Index >= _channelInfos.Count)
        {
            return;
        }

        var name = item.DisplayName?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            item.DisplayName = _channelInfos[item.Index].DisplayName;
            return;
        }

        _engine.RenameChannel(item.Index, name);
        UpdateAxisAppearance();
        _plotControl?.Refresh();
    }

    private static string FormatValue(double value) =>
        value.ToString("0.####", CultureInfo.InvariantCulture);
}
