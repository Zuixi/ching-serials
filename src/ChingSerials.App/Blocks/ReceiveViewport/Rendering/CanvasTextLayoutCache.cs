using ChingSerials.App.Blocks.ReceiveViewport.Engine;
using ChingSerials.Core.Processing;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Windows.UI.Text;

namespace ChingSerials.App.Blocks.ReceiveViewport.Rendering;

/// <summary>
/// Dynamically bounded LRU cache of DirectWrite <see cref="CanvasTextLayout"/> instances keyed by
/// <see cref="RenderedFrameItem.SequenceId"/> (256–512 entries scaled to viewport row count so
/// 4K/high-density screens never experience LRU thrashing). Applies ANSI SGR formatting once on
/// cache insertion and deterministically disposes evicted layouts so GPU memory stays flat.
/// Callers must call <see cref="Invalidate"/> when typography or theme palette changes; text,
/// ANSI run, and wrap-width changes are validated per entry on lookup.
/// </summary>
internal sealed class CanvasTextLayoutCache : IDisposable
{
    private const int MinCapacity = 256;
    private const int MaxCapacity = 512;
    private const float MaxUnwrappedLayoutWidth = 1_000_000f;
    private const float MaxLayoutHeight = 1_000_000f;
    private static readonly FontWeight _semiBoldWeight = new() { Weight = 600 };

    private readonly Dictionary<long, LayoutCacheEntry> _entries = new(MinCapacity);
    private readonly LinkedList<long> _lruOrder = new();
    private int _capacity = MinCapacity;
    private int _generation;

    public void UpdateCapacityForViewport(double viewportHeightDip, double lineHeightDip)
    {
        var visibleRows = (int)Math.Ceiling(Math.Max(1.0, viewportHeightDip) / Math.Max(8.0, lineHeightDip));
        var target = Math.Clamp(visibleRows * 3, MinCapacity, MaxCapacity);
        if (target == _capacity)
        {
            return;
        }

        _capacity = target;
        EvictOverflow();
    }

    public CanvasTextLayout GetOrCreate(
        CanvasDevice device,
        CanvasTypography typography,
        RenderedFrameItem item,
        LogColumnLayoutMetrics metrics,
        LogCanvasThemePalette palette)
    {
        var maxWidth = item.WrapsPayload
            ? Math.Max(40f, (float)(metrics.PayloadWrapWidth - (item.ShowMcpBadge ? metrics.McpBadgeWidth : 0.0)))
            : MaxUnwrappedLayoutWidth;

        if (_entries.TryGetValue(item.SequenceId, out var existing))
        {
            // Keep per-entry wrap-width tolerance tight (0.05 DIP) to stay well below
            // MeasuredHeightEpsilon (0.25 DIP); full height-index rebuilds intentionally use a
            // wider 1.0 DIP threshold (LogHeightRebuildPolicy.WrapWidthChangeThresholdDip).
            if (existing.Generation == _generation
                && existing.Wraps == item.WrapsPayload
                && (!item.WrapsPayload || Math.Abs(existing.MaxWidth - maxWidth) < 0.05f)
                && ReferenceEquals(existing.PlainText, item.PlainText)
                && ReferenceEquals(existing.AnsiRuns, item.AnsiRuns))
            {
                _lruOrder.Remove(existing.LruNode);
                _lruOrder.AddFirst(existing.LruNode);
                return existing.Layout;
            }

            _lruOrder.Remove(existing.LruNode);
            existing.Layout.Dispose();
            _entries.Remove(item.SequenceId);
        }

        var format = item.WrapsPayload ? typography.PayloadWrapFormat! : typography.PayloadNoWrapFormat!;

        CanvasTextLayout? layout = new CanvasTextLayout(device, item.PlainText, format, maxWidth, MaxLayoutHeight);
        try
        {
            ApplyAnsiRuns(layout, item, palette);

            var node = _lruOrder.AddFirst(item.SequenceId);
            var entry = new LayoutCacheEntry(layout, _generation, item.WrapsPayload, maxWidth, item.PlainText, item.AnsiRuns, node);
            _entries[item.SequenceId] = entry;
            layout = null;
        }
        finally
        {
            layout?.Dispose();
        }

        EvictOverflow();
        return _entries[item.SequenceId].Layout;
    }

    public void Invalidate()
    {
        _generation++;
        foreach (var entry in _entries.Values)
        {
            entry.Layout.Dispose();
        }

        _entries.Clear();
        _lruOrder.Clear();
    }

    public void Dispose() => Invalidate();

    private static void ApplyAnsiRuns(
        CanvasTextLayout layout,
        RenderedFrameItem item,
        LogCanvasThemePalette palette)
    {
        if (item.AnsiRuns is not { Count: > 0 } runs)
        {
            return;
        }

        var cursor = 0;
        var textLength = item.PlainText.Length;
        for (var i = 0; i < runs.Count; i++)
        {
            var run = runs[i];
            var len = run.Text.Length;
            if (len <= 0)
            {
                continue;
            }

            if (cursor + len > textLength)
            {
                len = Math.Max(0, textLength - cursor);
            }

            if (len == 0)
            {
                break;
            }

            if (run.Foreground != Core.Processing.AnsiStandardColor.Default)
            {
                layout.SetColor(cursor, len, palette.GetAnsiColor(run.Foreground));
            }

            if (run.IsBold)
            {
                layout.SetFontWeight(cursor, len, _semiBoldWeight);
            }

            if (run.IsUnderline)
            {
                layout.SetUnderline(cursor, len, true);
            }

            cursor += len;
        }
    }

    private void EvictOverflow()
    {
        while (_entries.Count > _capacity && _lruOrder.Last is { } oldest)
        {
            var oldSeq = oldest.Value;
            _lruOrder.RemoveLast();
            if (_entries.Remove(oldSeq, out var evicted))
            {
                evicted.Layout.Dispose();
            }
        }
    }

    private readonly record struct LayoutCacheEntry(
        CanvasTextLayout Layout,
        int Generation,
        bool Wraps,
        float MaxWidth,
        string PlainText,
        IReadOnlyList<AnsiTextRun>? AnsiRuns,
        LinkedListNode<long> LruNode);
}
