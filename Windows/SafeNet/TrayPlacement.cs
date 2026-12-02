using System.Drawing;

namespace SafeNet;

internal static class TrayPlacement
{
    internal static Point Place(Rectangle work, Point anchor, Size window, int gap)
    {
        int left = work.Left + gap;
        int top = work.Top + gap;
        int right = Math.Max(left, work.Right - window.Width - gap);
        int bottom = Math.Max(top, work.Bottom - window.Height - gap);
        int above = anchor.Y - window.Height - gap;
        int below = anchor.Y + gap;
        int x = Math.Clamp(anchor.X - window.Width / 2, left, right);
        int y = Math.Clamp(above >= top ? above : below, top, bottom);
        return new Point(x, y);
    }
}
