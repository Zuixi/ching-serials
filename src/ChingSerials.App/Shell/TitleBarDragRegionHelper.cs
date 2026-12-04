using Windows.Graphics;

namespace ChingSerials.App.Shell;

/// <summary>
/// Pure geometry helpers for computing and deduplicating custom title-bar non-client drag
/// rectangles in physical pixels.
/// </summary>
public static class TitleBarDragRegionHelper
{
    public static RectInt32[] ComputeDragRectangles(
        RectInt32? headerRect,
        RectInt32? footerRect,
        int clientWidth,
        int rightInset)
    {
        var rects = new List<RectInt32>(2);

        if (headerRect is { Width: > 0, Height: > 0 } header)
        {
            rects.Add(header);
        }

        if (footerRect is { Width: > 0, Height: > 0 } footer)
        {
            var maxRight = Math.Max(footer.X, clientWidth - Math.Max(0, rightInset));
            var clampedWidth = Math.Min(footer.Width, maxRight - footer.X);
            if (clampedWidth > 0)
            {
                rects.Add(new RectInt32(footer.X, footer.Y, clampedWidth, footer.Height));
            }
        }

        return [.. rects];
    }

    public static bool AreEqual(RectInt32[]? left, RectInt32[]? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null || left.Length != right.Length)
        {
            return false;
        }

        for (var i = 0; i < left.Length; i++)
        {
            if (left[i].X != right[i].X
                || left[i].Y != right[i].Y
                || left[i].Width != right[i].Width
                || left[i].Height != right[i].Height)
            {
                return false;
            }
        }

        return true;
    }
}
