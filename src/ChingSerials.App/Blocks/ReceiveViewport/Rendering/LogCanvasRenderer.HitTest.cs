using System.Diagnostics;
using ChingSerials.App.Blocks.ReceiveViewport.Engine;
using Microsoft.Graphics.Canvas.Text;

namespace ChingSerials.App.Blocks.ReceiveViewport.Rendering;

internal sealed partial class LogCanvasRenderer
{
    public double MeasureBadgeWidth(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0.0;
        }

        if (_device is null || !_typography.HasFormats)
        {
            return Math.Ceiling((text.Length * _typography.CharAdvance) + 4.0);
        }

        try
        {
            using var layout = new CanvasTextLayout(_device, text, _typography.BadgeFormat!, 200f, 40f);
            return Math.Ceiling(layout.LayoutBounds.Width + 4.0);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] Badge measurement failed; using advance estimate: {ex.Message}");
            return Math.Ceiling((text.Length * _typography.CharAdvance) + 4.0);
        }
    }

    public int HitTestPayloadCharOffset(
        RenderedFrameItem item,
        LogColumnLayoutMetrics metrics,
        LogCanvasThemePalette palette,
        double payloadLocalX,
        double rowLocalY)
    {
        if (string.IsNullOrEmpty(item.PlainText))
        {
            return 0;
        }

        if (!_attached || _device is null)
        {
            return EstimateCharOffsetFallback(item.PlainText, payloadLocalX);
        }

        try
        {
            _typography.EnsureFormats(_device);
            var layout = _layoutCache.GetOrCreate(_device, _typography, item, metrics, palette);
            var textY = Math.Max(0f, (float)(rowLocalY - (metrics.RowVerticalPadding * 0.5)));
            var textX = (float)payloadLocalX;

            if (textX < 0f && textY < _typography.LineHeight)
            {
                return 0;
            }

            layout.HitTest(textX, textY, out var region, out var isTrailingHit);
            var index = region.CharacterIndex + (isTrailingHit ? Math.Max(1, region.CharacterCount) : 0);
            return Math.Clamp(index, 0, item.PlainText.Length);
        }
        catch (Exception ex) when (_device is not null && _device.IsDeviceLost(ex.HResult))
        {
            HandleDeviceLost();
            return EstimateCharOffsetFallback(item.PlainText, payloadLocalX);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] DirectWrite hit-test failed for seq {item.SequenceId}: {ex.Message}");
            return EstimateCharOffsetFallback(item.PlainText, payloadLocalX);
        }
    }

    public string ExtractColumnSlice(
        RenderedFrameItem item,
        LogColumnLayoutMetrics metrics,
        LogCanvasThemePalette palette,
        double minX,
        double maxX)
    {
        var text = item.PlainText;
        if (string.IsNullOrEmpty(text) || maxX <= minX)
        {
            return string.Empty;
        }

        if (!_attached || _device is null)
        {
            return ExtractColumnSliceFallback(text, minX, maxX);
        }

        try
        {
            _typography.EnsureFormats(_device);
            var layout = _layoutCache.GetOrCreate(_device, _typography, item, metrics, palette);
            var lineMetrics = layout.LineMetrics;
            if (lineMetrics.Length <= 1)
            {
                var midY = (float)(_typography.LineHeight * 0.5);
                var start = HitTestOffsetOnLayout(layout, text.Length, (float)minX, midY);
                var end = HitTestOffsetOnLayout(layout, text.Length, (float)maxX, midY);
                return end > start ? text[start..end].TrimEnd() : string.Empty;
            }

            var pieces = new List<string>(lineMetrics.Length);
            var lineY = 0f;
            for (var i = 0; i < lineMetrics.Length; i++)
            {
                var h = Math.Max(1f, lineMetrics[i].Height);
                var sampleY = lineY + (h * 0.5f);
                var start = HitTestOffsetOnLayout(layout, text.Length, (float)minX, sampleY);
                var end = HitTestOffsetOnLayout(layout, text.Length, (float)maxX, sampleY);
                if (end > start)
                {
                    var slice = text[start..end]
                        .Replace("\r", string.Empty, StringComparison.Ordinal)
                        .Replace("\n", string.Empty, StringComparison.Ordinal)
                        .TrimEnd();
                    pieces.Add(slice);
                }
                else
                {
                    pieces.Add(string.Empty);
                }

                lineY += h;
            }

            return string.Join(Environment.NewLine, pieces);
        }
        catch (Exception ex) when (_device is not null && _device.IsDeviceLost(ex.HResult))
        {
            HandleDeviceLost();
            return ExtractColumnSliceFallback(text, minX, maxX);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] Column slice extraction failed for seq {item.SequenceId}: {ex.Message}");
            return ExtractColumnSliceFallback(text, minX, maxX);
        }
    }

    private int EstimateCharOffsetFallback(string text, double payloadLocalX) =>
        Math.Clamp((int)Math.Round(payloadLocalX / Math.Max(1.0, _typography.CharAdvance)), 0, text.Length);

    private string ExtractColumnSliceFallback(string text, double minX, double maxX)
    {
        var advance = Math.Max(1.0, _typography.CharAdvance);
        var startCol = Math.Clamp((int)Math.Floor(minX / advance), 0, text.Length);
        var endCol = Math.Clamp((int)Math.Ceiling(maxX / advance), startCol, text.Length);
        return text[startCol..endCol].TrimEnd();
    }

    private static int HitTestOffsetOnLayout(CanvasTextLayout layout, int textLength, float x, float y)
    {
        if (x <= 0f)
        {
            return 0;
        }

        layout.HitTest(x, y, out var region, out var isTrailing);
        var idx = region.CharacterIndex + (isTrailing ? Math.Max(1, region.CharacterCount) : 0);
        return Math.Clamp(idx, 0, textLength);
    }
}
