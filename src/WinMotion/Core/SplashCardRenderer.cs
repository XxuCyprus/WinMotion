using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace WinMotion;

/// <summary>
/// Draws the launch card into a plain ARGB bitmap. No window, no desktop, no thread
/// affinity — which is the point: the card's visual contract (rounded corners, fully
/// transparent outside, opaque body, icon centred) is asserted in <see cref="SelfTest"/>
/// instead of being eyeballed on screen.
///
/// Everything is expressed relative to <paramref name="scale"/>, where scale = target
/// pixels / design pixels, so a 120px card and a 240px (200% DPI) card differ only in
/// size, never in proportions.
/// </summary>
internal static class SplashCardRenderer
{
    public const int DesignSize = 120;
    private const float CornerRadius = 26f;
    private const float Inset = 6f;
    private const float IconFraction = 0.5f;

    public static Bitmap Render(int size, double scale, Bitmap? icon)
    {
        if (size < 8) size = 8;
        if (scale <= 0) scale = 1;

        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent); // must stay premultiplied-transparent for ULW alpha

        var inset = Inset * (float)scale;
        var rect = new RectangleF(inset, inset, size - inset * 2, size - inset * 2);
        var radius = Math.Max(1.5f, (float)(CornerRadius * scale));

        using (var path = RoundedRect(rect, radius))
        {
            using var fill = new LinearGradientBrush(rect, Color.White, Color.FromArgb(238, 242, 248), 90f);
            g.FillPath(fill, path);
            using var pen = new Pen(Color.FromArgb(28, 60, 90, 130), Math.Max(0.8f, 1.6f * (float)scale));
            g.DrawPath(pen, path);
        }

        var iconSize = (int)Math.Round(size * IconFraction);
        var iconRect = new Rectangle((size - iconSize) / 2, (size - iconSize) / 2, iconSize, iconSize);
        if (icon != null)
        {
            g.DrawImage(icon, iconRect);
        }
        else
        {
            using var dot = new SolidBrush(Color.FromArgb(120, 0, 120, 212));
            var pad = Math.Max(1, iconSize / 5);
            g.FillEllipse(dot, iconRect.X + pad, iconRect.Y + pad, iconSize - pad * 2, iconSize - pad * 2);
        }

        return bmp;
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
