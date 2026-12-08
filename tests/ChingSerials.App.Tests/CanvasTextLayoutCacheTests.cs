using ChingSerials.App.Blocks.ReceiveViewport;
using ChingSerials.App.Blocks.ReceiveViewport.Engine;
using ChingSerials.App.Blocks.ReceiveViewport.Rendering;
using ChingSerials.Core;
using ChingSerials.Core.Processing;
using Microsoft.Graphics.Canvas;
using Windows.UI;
using Xunit;

namespace ChingSerials.App.Tests;

public sealed class CanvasTextLayoutCacheTests
{
    [Fact]
    public void GetOrCreate_NonWrappingMode_HitsCacheAcrossTimestampToggleAndViewportResize()
    {
        using var device = new CanvasDevice(forceSoftwareRenderer: true);
        using var typography = new CanvasTypography();
        using var cache = new CanvasTextLayoutCache();
        typography.Update(13.0, string.Empty, device);
        typography.EnsureFormats(device);

        var palette = CreateTestPalette();
        var hexItem = new RenderedFrameItem
        {
            SequenceId = 1,
            Direction = FrameDirection.Rx,
            TimestampText = "12:00:00.000",
            DirectionBadge = "RX",
            PlainText = "0000: 48 65 6C 6C 6F 20 57 6F 72 6C 64 | Hello World",
            WrapsPayload = false,
        };

        var metricsWithTs = LogColumnLayoutMetrics.Compute(
            viewportWidth: 900.0,
            showTimestamps: true,
            isBusMonitor: false,
            charAdvance: typography.CharAdvance,
            lineHeight: typography.LineHeight);
        var metricsWithoutTs = LogColumnLayoutMetrics.Compute(
            viewportWidth: 640.0,
            showTimestamps: false,
            isBusMonitor: false,
            charAdvance: typography.CharAdvance,
            lineHeight: typography.LineHeight);

        var first = cache.GetOrCreate(device, typography, hexItem, metricsWithTs, palette);
        var second = cache.GetOrCreate(device, typography, hexItem, metricsWithoutTs, palette);

        Assert.Same(first, second);
    }

    [Fact]
    public void GetOrCreate_WrappingMode_HitsWithinSubPixelToleranceAndRebuildsWhenWrapWidthChanges()
    {
        using var device = new CanvasDevice(forceSoftwareRenderer: true);
        using var typography = new CanvasTypography();
        using var cache = new CanvasTextLayoutCache();
        typography.Update(13.0, string.Empty, device);
        typography.EnsureFormats(device);

        var palette = CreateTestPalette();
        var textItem = new RenderedFrameItem
        {
            SequenceId = 2,
            Direction = FrameDirection.Rx,
            TimestampText = "12:00:00.001",
            DirectionBadge = "RX",
            PlainText = "This is a wrapping serial log payload line that reflows when timestamps toggle.",
            WrapsPayload = true,
        };

        var metricsWithTs = LogColumnLayoutMetrics.Compute(
            viewportWidth: 420.0,
            showTimestamps: true,
            isBusMonitor: false,
            charAdvance: typography.CharAdvance,
            lineHeight: typography.LineHeight);
        var metricsTinyDelta = metricsWithTs with { PayloadWrapWidth = metricsWithTs.PayloadWrapWidth + 0.02 };
        var metricsWithoutTs = LogColumnLayoutMetrics.Compute(
            viewportWidth: 420.0,
            showTimestamps: false,
            isBusMonitor: false,
            charAdvance: typography.CharAdvance,
            lineHeight: typography.LineHeight);

        var initial = cache.GetOrCreate(device, typography, textItem, metricsWithTs, palette);
        var withinTolerance = cache.GetOrCreate(device, typography, textItem, metricsTinyDelta, palette);
        Assert.Same(initial, withinTolerance);

        var afterTimestampToggle = cache.GetOrCreate(device, typography, textItem, metricsWithoutTs, palette);
        Assert.NotSame(initial, afterTimestampToggle);
    }

    [Fact]
    public void GetOrCreate_AnsiRunsChangeWithSamePlainTextReference_RebuildsWithoutExplicitInvalidate()
    {
        using var device = new CanvasDevice(forceSoftwareRenderer: true);
        using var typography = new CanvasTypography();
        using var cache = new CanvasTextLayoutCache();
        typography.Update(13.0, string.Empty, device);
        typography.EnsureFormats(device);

        var palette = CreateTestPalette();
        const string sharedPlainText = "OK";
        var metrics = LogColumnLayoutMetrics.Compute(
            viewportWidth: 600.0,
            showTimestamps: true,
            isBusMonitor: false,
            charAdvance: typography.CharAdvance,
            lineHeight: typography.LineHeight);

        var withAnsi = new RenderedFrameItem
        {
            SequenceId = 3,
            Direction = FrameDirection.Rx,
            TimestampText = "12:00:00.002",
            DirectionBadge = "RX",
            PlainText = sharedPlainText,
            AnsiRuns = new AnsiTextRun[]
            {
                new(sharedPlainText, AnsiStandardColor.Green, AnsiStandardColor.Default, false, false, false),
            },
            WrapsPayload = true,
        };
        var withoutAnsi = new RenderedFrameItem
        {
            SequenceId = 3,
            Direction = FrameDirection.Rx,
            TimestampText = "12:00:00.002",
            DirectionBadge = "RX",
            PlainText = sharedPlainText,
            AnsiRuns = null,
            WrapsPayload = true,
        };

        var coloredLayout = cache.GetOrCreate(device, typography, withAnsi, metrics, palette);
        var plainLayout = cache.GetOrCreate(device, typography, withoutAnsi, metrics, palette);
        Assert.NotSame(coloredLayout, plainLayout);

        // Explicit Invalidate (theme palette / typography change) also forces rebuild.
        cache.Invalidate();
        var afterInvalidate = cache.GetOrCreate(device, typography, withoutAnsi, metrics, palette);
        Assert.NotSame(plainLayout, afterInvalidate);
    }

    // WinRT static helpers such as Microsoft.UI.Colors require an activation-factory registration
    // that is absent on headless CI runners; the projected Windows.UI.Color struct is activation-free.
    private static LogCanvasThemePalette CreateTestPalette() =>
        new()
        {
            Surface = Color.FromArgb(255, 0, 0, 0),
            PrimaryText = Color.FromArgb(255, 255, 255, 255),
            TimestampText = Color.FromArgb(255, 128, 128, 128),
            RxBadge = Color.FromArgb(255, 173, 216, 230),
            TxBadge = Color.FromArgb(255, 144, 238, 144),
            MarkerBadge = Color.FromArgb(255, 255, 255, 0),
            ChannelABadge = Color.FromArgb(255, 0, 255, 255),
            ChannelBBadge = Color.FromArgb(255, 255, 0, 255),
            HoverRow = Color.FromArgb(255, 105, 105, 105),
            SelectedRow = Color.FromArgb(255, 72, 61, 139),
            SelectionFill = Color.FromArgb(255, 65, 105, 225),
            SearchRowHighlight = Color.FromArgb(255, 184, 134, 11),
            SearchInlineHighlight = Color.FromArgb(255, 255, 215, 0),
            IsHighContrast = false,
            AnsiColors = new Dictionary<AnsiStandardColor, Windows.UI.Color>
            {
                [AnsiStandardColor.Green] = Color.FromArgb(255, 50, 205, 50),
            },
        };
}
