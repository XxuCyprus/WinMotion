using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace WinMotion;

/// <summary>
/// The icon-lead layer: the real desktop icon bitmap grows from the measured icon square
/// toward the window's final rectangle while fading out, so the first visible frames read
/// as "the icon enlarged into the window" rather than "a tiny squished window appeared".
///
/// Driven frame-by-frame by the animation engine with the COPY's own eased progress:
/// same clock, same curve, same InterpolateGrow geometry, drawn centred on the copy's
/// current rectangle. There is no independent timer, so the two layers cannot drift
/// apart during the cross-fade.
///
/// It is a separate topmost PER-PIXEL-ALPHA layered window (UpdateLayeredWindow with
/// AC_SRC_ALPHA) above the DWM thumbnail host because DWM composites thumbnails ON TOP
/// of the host's own paint; drawing the icon into the host would hide it behind the copy.
/// The old colour-keyed (magenta) window could not carry per-pixel alpha: blending the
/// fading icon onto magenta turned its edges purple/pink. A 32bpp premultiplied canvas
/// updated with UpdateLayeredWindow gives a clean alpha fade.
///
/// The card is purely visual (no activate, click-through) and is disposed by its flight.
/// </summary>
internal sealed class IconLeadCard : Form
{
    private readonly Bitmap _icon;
    private DRect _from;
    private readonly DRect _to;
    private readonly object _gate = new();
    private int _disposed;
    private bool _hidden;

    public IconLeadCard(Bitmap icon, DRect from, DRect to)
    {
        _icon = icon;
        _from = from;
        _to = to;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        Text = "WinMotionIconLead";
        Bounds = new Rectangle((int)Math.Round(from.X), (int)Math.Round(from.Y),
            Math.Max(8, (int)Math.Round(from.W)), Math.Max(8, (int)Math.Round(from.H)));
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.Style = unchecked((int)NativeMethods.WS_POPUP);
            cp.ExStyle |= unchecked((int)(
                NativeMethods.WS_EX_LAYERED |
                NativeMethods.WS_EX_TRANSPARENT |
                NativeMethods.WS_EX_NOACTIVATE |
                NativeMethods.WS_EX_TOOLWINDOW |
                NativeMethods.WS_EX_TOPMOST));
            return cp;
        }
    }

    /// <summary>Watcher thread: create the layered window and paint frame zero before
    /// showing it. Subsequent frames arrive from the engine's frame loop.</summary>
    public void Begin()
    {
        _ = Handle;      // create the layered window before the first update
        StepAt(0.0, 1.0);
        Show();          // becomes visible with the bitmap already set
    }

    /// <summary>Late probe alignment: frames 0-1 may learn the measured icon square after
    /// the flight started; keep the lead on the same seed as the copy.</summary>
    public void SetSeed(DRect from)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) == 0 && from.IsValid) _from = from;
        }
    }

    /// <summary>Animator thread: one frame of the lead layer, using the exact eased
    /// progress and opacity computed for the DWM copy of this flight.</summary>
    public void StepAt(double e, double opacity)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (opacity <= 0.004 || e <= -0.25)
            {
                if (!_hidden)
                {
                    _hidden = true;
                    _ = NativeMethods.ShowWindowAsync(Handle, 0 /* SW_HIDE */);
                }
                return;
            }
            if (_hidden)
            {
                _hidden = false;
                _ = NativeMethods.ShowWindowAsync(Handle, NativeMethods.SW_SHOWNOACTIVATE);
            }
            // Same geometry as the DWM copy: InterpolateGrow(seed, to, e), centred on the
            // copy's current rectangle.
            var rect = AnimationEngine.InterpolateGrow(_from, _to, e);
            if (!rect.IsValid) return;
            var w = Math.Max(2, (int)Math.Round(rect.W));
            var h = Math.Max(2, (int)Math.Round(rect.H));
            // Cap the per-frame canvas at 4× the icon: beyond that it is only a fading
            // image, and a window-sized canvas every frame would stall the frame loop.
            var maxW = Math.Max(64.0, _icon.Width * 4.0);
            var maxH = Math.Max(64.0, _icon.Height * 4.0);
            if (w > maxW || h > maxH)
            {
                var scale = Math.Min(maxW / w, maxH / h);
                w = Math.Max(2, (int)Math.Round(w * scale));
                h = Math.Max(2, (int)Math.Round(h * scale));
            }
            // Centre the (possibly capped) icon canvas on the copy's current rectangle.
            var x = (int)Math.Round(rect.CenterX) - w / 2;
            var y = (int)Math.Round(rect.CenterY) - h / 2;
            Render(x, y, w, h, Math.Clamp(opacity, 0.0, 1.0));
        }
    }

    /// <summary>Paints the scaled icon into a premultiplied 32bpp bitmap and pushes it to
    /// the layered window with per-pixel alpha (no colour key, no magenta fringe).</summary>
    private void Render(int x, int y, int w, int h, double alpha)
    {
        if (w < 2 || h < 2) return;
        using var canvas = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(canvas))
        {
            g.Clear(Color.Transparent);
            // Bilinear is visually indistinguishable on an alpha-fading icon and a
            // fraction of the cost of bicubic at these sizes.
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.PixelOffsetMode = PixelOffsetMode.Default;
            g.SmoothingMode = SmoothingMode.None;
            if (alpha >= 0.999)
            {
                g.DrawImage(_icon, new Rectangle(0, 0, w, h),
                    0, 0, _icon.Width, _icon.Height, GraphicsUnit.Pixel);
            }
            else if (alpha > 0.004)
            {
                using var attrs = new ImageAttributes();
                attrs.SetColorMatrix(new ColorMatrix { Matrix33 = (float)alpha });
                g.DrawImage(_icon, new Rectangle(0, 0, w, h),
                    0, 0, _icon.Width, _icon.Height, GraphicsUnit.Pixel, attrs);
            }
        }
        var screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return;
        var mem = CreateCompatibleDC(screen);
        var hbmp = IntPtr.Zero;
        try
        {
            // GetHbitmap with a transparent background keeps the alpha channel of a
            // 32bpp ARGB/PArgb bitmap; UpdateLayeredWindow with AC_SRC_ALPHA consumes it.
            hbmp = canvas.GetHbitmap(Color.FromArgb(0));
            var old = SelectObject(mem, hbmp);
            var dst = new POINT { X = x, Y = y };
            var size = new SIZE { cx = w, cy = h };
            var src = new POINT { X = 0, Y = 0 };
            var blend = new BLENDFUNCTION
            {
                BlendOp = 0,            // AC_SRC_OVER
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = 1,        // AC_SRC_ALPHA
            };
            UpdateLayeredWindow(Handle, screen, ref dst, ref size, mem, ref src, 0, ref blend, 2 /* ULW_ALPHA */);
            SelectObject(mem, old);
        }
        catch { /* purely visual: a failed frame is skipped */ }
        finally
        {
            if (hbmp != IntPtr.Zero) DeleteObject(hbmp);
            if (mem != IntPtr.Zero) DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && disposing)
        {
            lock (_gate)
            {
                try { _icon.Dispose(); } catch { }
            }
        }
        base.Dispose(disposing);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx, cy; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst,
        ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc,
        uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
}
