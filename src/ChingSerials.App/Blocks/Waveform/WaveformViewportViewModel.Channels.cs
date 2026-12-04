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

                var formatted = FormatValue(infos[i].LatestValue);
                if (!string.Equals(Channels[i].LatestValueText, formatted, StringComparison.Ordinal))
                {
                    Channels[i].LatestValueText = formatted;
                }
            }
        }

        HasChannels = infos.Count > 0;
        UpdateFocusIndicators();

        if (_plotControl is not null)
        {
            var descriptors = BuildChannelDescriptors();
            var structChanged = structureChanged;
            EnqueueSurfaceCommand((surface, plot) => surface.SyncChannels(plot, descriptors, structChanged));
        }
    }

    private bool KeysMatch(IReadOnlyList<WaveformChannelInfo> infos)
    {
        if (Channels.Count < infos.Count)
        {
            return false;
        }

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
            item.IsFocused = !_isSharedAxisLayout && i == _focusedChannelIndex;

            if (previous.TryGetValue(info.Key, out var oldItem))
            {
                item.IsVisible = oldItem.IsVisible;
            }

            Channels.Add(item);
        }
    }

    private ChannelRenderDescriptor[] BuildChannelDescriptors()
    {
        var count = Math.Min(Channels.Count, MaxChannels);
        if (count == 0)
        {
            return [];
        }

        var descriptors = new ChannelRenderDescriptor[count];
        for (var i = 0; i < count; i++)
        {
            var item = Channels[i];
            descriptors[i] = new ChannelRenderDescriptor(
                item.Key,
                item.DisplayName,
                item.PlotColor,
                item.IsVisible);
        }

        return descriptors;
    }

    public void ToggleChannelVisibility(WaveformChannelItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Index < 0 || item.Index >= _channelInfos.Count)
        {
            return;
        }

        var nextVisible = !item.IsVisible;
        item.IsVisible = nextVisible;
        var index = item.Index;
        EnqueueSurfaceCommand((surface, plot) => surface.SetChannelVisibility(plot, index, nextVisible));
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
        var index = item.Index;
        EnqueueSurfaceCommand((surface, plot) => surface.SetChannelDisplayName(plot, index, name));
    }

    private static string FormatValue(double value) =>
        value.ToString("0.####", CultureInfo.InvariantCulture);
}
