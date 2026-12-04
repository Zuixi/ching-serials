using ChingSerials.App.Shell;
using Windows.Graphics;
using Xunit;

namespace ChingSerials.App.Tests;

public sealed class DragAndChromeTests
{
    [Fact]
    public void ComputeDragRectangles_ClampsFooterToClientMinusRightInset()
    {
        var header = new RectInt32(0, 0, 40, 40);
        var footer = new RectInt32(420, 0, 820, 40);

        var rects = TitleBarDragRegionHelper.ComputeDragRectangles(
            header,
            footer,
            clientWidth: 1240,
            rightInset: 138);

        Assert.Equal(2, rects.Length);
        Assert.Equal(header, rects[0]);
        Assert.Equal(new RectInt32(420, 0, 682, 40), rects[1]);
    }

    [Fact]
    public void ComputeDragRectangles_DropsFooterWhenEntirelyInsideCaptionInset()
    {
        var header = new RectInt32(0, 0, 40, 40);
        var footer = new RectInt32(1150, 0, 90, 40);

        var rects = TitleBarDragRegionHelper.ComputeDragRectangles(
            header,
            footer,
            clientWidth: 1240,
            rightInset: 138);

        var single = Assert.Single(rects);
        Assert.Equal(header, single);
    }

    [Fact]
    public void ComputeDragRectangles_IgnoresZeroDimensionRects()
    {
        var rects = TitleBarDragRegionHelper.ComputeDragRectangles(
            new RectInt32(0, 0, 0, 40),
            new RectInt32(300, 0, 400, 0),
            clientWidth: 1240,
            rightInset: 138);

        Assert.Empty(rects);
    }

    [Fact]
    public void AreEqual_DetectsIdenticalAndChangedDragRectangles()
    {
        var first = new[]
        {
            new RectInt32(0, 0, 40, 40),
            new RectInt32(420, 0, 682, 40),
        };
        var same = new[]
        {
            new RectInt32(0, 0, 40, 40),
            new RectInt32(420, 0, 682, 40),
        };
        var shifted = new[]
        {
            new RectInt32(0, 0, 40, 40),
            new RectInt32(584, 0, 518, 40),
        };

        Assert.True(TitleBarDragRegionHelper.AreEqual(first, same));
        Assert.False(TitleBarDragRegionHelper.AreEqual(first, shifted));
        Assert.False(TitleBarDragRegionHelper.AreEqual(first, null));
        Assert.False(TitleBarDragRegionHelper.AreEqual(first, [first[0]]));
    }

    [Fact]
    public void ComputeDragRectangles_ReturnsEmptyWhenBothRegionsNull()
    {
        var rects = TitleBarDragRegionHelper.ComputeDragRectangles(
            headerRect: null,
            footerRect: null,
            clientWidth: 1240,
            rightInset: 138);

        Assert.Empty(rects);
    }

    [Fact]
    public void ComputeDragRectangles_DropsFooterWhenRightInsetExceedsClientWidth()
    {
        var header = new RectInt32(0, 0, 24, 40);
        var footer = new RectInt32(40, 0, 60, 40);

        var rects = TitleBarDragRegionHelper.ComputeDragRectangles(
            header,
            footer,
            clientWidth: 100,
            rightInset: 138);

        var single = Assert.Single(rects);
        Assert.Equal(header, single);
    }
}
