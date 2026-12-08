using ChingSerials.App.Blocks.ReceiveViewport.Engine;
using Microsoft.UI.Xaml;

namespace ChingSerials.App.Blocks.ReceiveViewport.Rendering;

public sealed partial class LogCanvasControl
{
    public void UpdateDisplayConfiguration(
        double fontSize,
        string fontFamily,
        bool showTimestamps,
        bool isBusMonitor,
        bool wrapsPayload,
        string? channelAAlias,
        string? channelBAlias)
    {
        var previousLineHeight = _renderer.LineHeight;
        var previousCharAdvance = _renderer.CharAdvance;
        var wasWrapping = _wrapsPayload;
        var onlyTypographyChanged = _showTimestamps == showTimestamps
            && _isBusMonitor == isBusMonitor
            && _wrapsPayload == wrapsPayload
            && string.Equals(_channelAAlias, channelAAlias, StringComparison.Ordinal)
            && string.Equals(_channelBAlias, channelBAlias, StringComparison.Ordinal);

        var typographyChanged = _renderer.UpdateTypography(fontSize, fontFamily);
        var layoutChanged = typographyChanged || !onlyTypographyChanged;

        _fontSize = fontSize;
        _fontFamily = fontFamily;
        _showTimestamps = showTimestamps;
        _isBusMonitor = isBusMonitor;
        _wrapsPayload = wrapsPayload;
        _channelAAlias = channelAAlias;
        _channelBAlias = channelBAlias;
        _scroll.StickyThreshold = Math.Max(24.0, fontSize * StickyThresholdLineFactor);

        HorizontalScrollBar.Visibility = wrapsPayload ? Visibility.Collapsed : Visibility.Visible;
        if (wrapsPayload)
        {
            _maxWidthWindow.Clear();
            _scroll.SetMaxContentWidth(0.0);
        }

        if (!layoutChanged)
        {
            return;
        }

        RecomputeColumnMetrics();

        var action = _rebuildPolicy.PlanDisplayConfigurationChange(
            wasWrapping: wasWrapping,
            wrapsPayload: wrapsPayload,
            typographyChanged: typographyChanged,
            heightsSynced: _heights.Count == _buffer.Count,
            bufferCount: _buffer.Count,
            deferredThreshold: DeferredWrapRebuildThreshold,
            currentWrapWidth: _metrics.PayloadWrapWidth,
            isLoaded: _isLoaded);

        ApplyDisplayConfigurationAction(action, typographyChanged, previousLineHeight, previousCharAdvance);
    }

    private void ApplyDisplayConfigurationAction(
        LogLayoutUpdateAction action,
        bool typographyChanged,
        double previousLineHeight,
        double previousCharAdvance)
    {
        switch (action)
        {
            case LogLayoutUpdateAction.NonWrappingAffineZoom:
                ApplyInstantAffineZoomScale(previousLineHeight, previousCharAdvance);
                RequestRender();
                break;

            case LogLayoutUpdateAction.NonWrappingGutterOnly:
                _scroll.SetMaxContentWidth(ComputeMaxContentWidth());
                SyncScrollBars();
                UpdateHoverCopyOverlay();
                RequestRender();
                break;

            case LogLayoutUpdateAction.ModeTransitionPendingReproject:
                SyncScrollBars();
                UpdateHoverCopyOverlay();
                RequestRender();
                break;

            case LogLayoutUpdateAction.WrappingNoHeightChange:
                UpdateHoverCopyOverlay();
                RequestRender();
                break;

            case LogLayoutUpdateAction.WrappingDeferredAsync:
                if (typographyChanged)
                {
                    ApplyInstantAffineZoomScale(previousLineHeight, previousCharAdvance);
                }
                else
                {
                    SyncScrollBars();
                    UpdateHoverCopyOverlay();
                }

                ScheduleDeferredHeightRebuild();
                RequestRender();
                break;

            case LogLayoutUpdateAction.WrappingDeferUntilLoad:
                if (typographyChanged)
                {
                    ApplyInstantAffineZoomScale(previousLineHeight, previousCharAdvance);
                }
                else
                {
                    SyncScrollBars();
                    UpdateHoverCopyOverlay();
                }

                _rebuildPolicy.MarkNeedsRebuildOnLoad(hasRows: !_buffer.IsEmpty);
                break;

            case LogLayoutUpdateAction.RebuildSyncKeepLayouts:
                RebuildAllRowHeights(preserveAnchor: true, invalidateLayouts: false);
                RequestRender();
                break;

            default:
                RebuildAllRowHeights(preserveAnchor: true, invalidateLayouts: true);
                RequestRender();
                break;
        }
    }
}
