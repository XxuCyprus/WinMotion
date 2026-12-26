using System.Drawing;
using System.Drawing.Imaging;

namespace WinMotion;

/// <summary>
/// A picture of the desktop taken BEFORE a launch showed its window.
///
/// LaunchGhost needs it because modern apps create their window already visible: there
/// is no pre-show moment to dim, so the only way to keep the launch from popping is to
/// paint the pre-launch screen back over the window for the flight, fly the copy from
/// the icon, and reveal the real window at the landing. It is also what makes a desktop
/// shortcut aimed at an ALREADY RUNNING app animate: the app activates/restores its
/// existing window, we cover it with the pre-press screen and fly from the icon.
///</summary>
internal sealed class ScreenSnapshot : IDisposable
{
    public Bitmap Image { get; }
    public Rectangle Bounds { get; }
    public long StartedAtMs { get; }
    private int _disposed;

    private ScreenSnapshot(Bitmap image, Rectangle bounds, long startedAtMs)
    {
        Image = image;
        Bounds = bounds;
        StartedAtMs = startedAtMs;
    }

    /// <summary>Full virtual-screen capture on the calling (background) thread.</summary>
    public static ScreenSnapshot? Capture(long startedAtMs)
    {
        try
        {
            var b = NativeMethods.GetVirtualScreenBounds();
            if (!b.IsValid || b.W < 16 || b.H < 16) return null;
            var img = OverlayHost.CaptureScreenLayered(
                (int)Math.Round(b.X), (int)Math.Round(b.Y),
                (int)Math.Round(b.W), (int)Math.Round(b.H));
            if (img == null) return null;
            return new ScreenSnapshot(img,
                new Rectangle((int)Math.Round(b.X), (int)Math.Round(b.Y),
                              (int)Math.Round(b.W), (int)Math.Round(b.H)),
                startedAtMs);
        }
        catch { return null; }
    }

    /// <summary>Cropped copy of the snapshot for a screen rectangle, or null when the
    /// rectangle is not fully inside the captured desktop (multi-monitor changes, moved
    /// window while the shot was taken). Caller owns the returned bitmap.</summary>
    public Bitmap? CropCover(DRect screenRect)
    {
        if (Volatile.Read(ref _disposed) != 0) return null;
        if (!screenRect.IsValid || screenRect.W < 16 || screenRect.H < 16) return null;
        var x = (int)Math.Round(screenRect.X);
        var y = (int)Math.Round(screenRect.Y);
        var w = (int)Math.Round(screenRect.W);
        var h = (int)Math.Round(screenRect.H);
        if (x < Bounds.X || y < Bounds.Y || x + w > Bounds.Right || y + h > Bounds.Bottom)
            return null;
        try
        {
            var src = new Rectangle(x - Bounds.X, y - Bounds.Y, w, h);
            return Image.Clone(src, PixelFormat.Format32bppRgb);
        }
        catch { return null; }
    }

    /// <summary>Crop of a rect (used for the desktop/taskbar icon lead); clamps to the
    /// snapshot. Caller owns the returned bitmap.</summary>
    public Bitmap? CropClamped(DRect screenRect)
    {
        if (Volatile.Read(ref _disposed) != 0) return null;
        if (!screenRect.IsValid) return null;
        var x = (int)Math.Round(screenRect.X);
        var y = (int)Math.Round(screenRect.Y);
        var w = (int)Math.Round(screenRect.W);
        var h = (int)Math.Round(screenRect.H);
        var ix = Math.Max(x, Bounds.X);
        var iy = Math.Max(y, Bounds.Y);
        var ir = Math.Min(x + w, Bounds.Right);
        var ib = Math.Min(y + h, Bounds.Bottom);
        if (ir - ix < 8 || ib - iy < 8) return null;
        try
        {
            var src = new Rectangle(ix - Bounds.X, iy - Bounds.Y, ir - ix, ib - iy);
            return Image.Clone(src, PixelFormat.Format32bppRgb);
        }
        catch { return null; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try { Image.Dispose(); } catch { }
        }
    }

    /// <summary>Transfers ownership of the full image to the overlay ghost slot. The
    /// snapshot object no longer disposes it.</summary>
    public Bitmap? TakeImage()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) return Image;
        return null;
    }
}

/// <summary>Geometry helpers for the thing the user actually clicked.</summary>
internal static class LaunchGeometry
{
    /// <summary>
    /// The icon square inside a desktop item rect (UIA returns icon + label) or the
    /// taskbar button rect. For a bare click point (the UIA probe has not answered)
    /// estimates a medium desktop icon from the monitor DPI so the first frame still
    /// sits on the thing clicked instead of a 76x46 sliver at an arbitrary offset.
    /// </summary>
    public static DRect IconSeed(DRect itemRect, DPoint click, bool rectKnown, int dpi,
        double iconSidePx = 0)
    {
        if (rectKnown && itemRect.IsValid)
        {
            // A desktop item cell is icon + label (134px tall at 200%); the icon itself
            // is the icon metric (about 72px there). Starting from the whole cell made
            // the first frame jump from 134px to the real icon; when the metric is known
            // use it as the square, centred horizontally and flush with the cell top.
            var metric = iconSidePx >= 8;
            var side = metric
                ? Math.Min(iconSidePx, Math.Min(itemRect.W, itemRect.H))
                : Math.Min(itemRect.W, itemRect.H);
            var top = metric || itemRect.H > itemRect.W * 1.1 ? itemRect.Y : itemRect.CenterY - side / 2;
            return new DRect(itemRect.CenterX - side / 2, top, side, side);
        }
        var s = Math.Clamp(48.0 * Math.Max(96, dpi) / 96.0, 40.0, 144.0);
        return new DRect(click.X - s / 2, click.Y - s / 2, s, s);
    }

    /// <summary>Seed side for a desktop item: the shell icon metric at this DPI, never
    /// below the 48 logical-px floor, raised to the real fetched/guide icon side.</summary>
    public static double DesktopSeedSide(int dpi, double leadIconSide = 0)
        => Math.Max(Math.Max(IconMetricPx(dpi), 48.0 * Math.Max(96, dpi) / 96.0), leadIconSide);

    /// <summary>Physical size of a desktop icon at <paramref name="dpi"/>: the shell's
    /// icon metric scaled by the monitor DPI (SM_CXICON is 32 logical pixels; 150% → 48,
    /// 225% → 72). Falls back to the DPI estimate when the API is unavailable.</summary>
    public static double IconMetricPx(int dpi)
    {
        try
        {
            var m = NativeMethods.GetSystemMetricsForDpi(NativeMethods.SM_CXICON, (uint)Math.Max(96, dpi));
            if (m >= 16 && m <= 512) return m;
        }
        catch { }
        return Math.Clamp(32.0 * Math.Max(96, dpi) / 96.0, 16.0, 512.0);
    }

    /// <summary>DPIs for the desktop icon estimate: the desktop list-view DPI is the
    /// monitor the icon is on, unlike GetDpiForSystem (primary only).</summary>
    public static int DesktopDpi(IntPtr desktopListView)
    {
        try
        {
            if (desktopListView != IntPtr.Zero && NativeMethods.IsWindow(desktopListView))
            {
                var d = NativeMethods.GetDpiForWindow(desktopListView);
                if (d >= 96) return (int)d;
            }
        }
        catch { }
        return 96;
    }
}
