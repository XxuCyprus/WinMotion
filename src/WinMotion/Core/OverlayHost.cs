using System.Runtime.InteropServices;

namespace WinMotion;

/// <summary>
/// Invisible, click-through, always-on-top window that hosts DWM thumbnails.
/// Thumbnails are composited by DWM on top of this window's own surface, so a
/// color-keyed (fully transparent) surface works: only the thumbnails are seen.
/// Lives on the watcher thread (the thread that owns all DWM thumbnail handles).
///
/// The window is shown ONLY while a flight is on (thumbnails do not render onto a
/// hidden destination). It used to stay visible permanently: a permanently-visible
/// full-virtual-screen window is the one thing Windows turns into a full-screen
/// "(not responding)" ghost the moment its owner thread stalls — the black-screen
/// outage. Hidden while idle, a wedged watcher has nothing on screen to ghost.
/// </summary>
internal sealed class OverlayHost : Form
{
    /// <summary>Custom message used to run queued DWM work on the host thread.</summary>
    public const uint WmPump = NativeMethods.WM_APP + 0x77;

    private const uint ColorKey = 0x00FF00FF; // COLORREF is 0x00BBGGRR -> magenta

    /// <summary>Raised on the host thread when monitors change (resolution/dock/unplug).</summary>
    public event Action? DisplayChanged;

    public event Action? Pump;

    public OverlayHost()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Bounds = new Rectangle(-30000, -30000, 10, 10);
        BackColor = Color.Magenta;
        Text = "WinMotionOverlay";
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.Style = unchecked((int)NativeMethods.WS_POPUP);
            // NOT WS_EX_TOPMOST: the layer is placed relative to its target/foreground.
            // A global topmost layer painted copies (and their frozen frames) over the
            // user's current window even for background/MovedOn landings.
            cp.ExStyle |= unchecked((int)(
                NativeMethods.WS_EX_LAYERED |
                NativeMethods.WS_EX_TRANSPARENT |
                NativeMethods.WS_EX_NOACTIVATE |
                NativeMethods.WS_EX_TOOLWINDOW));
            return cp;
        }
    }

    public bool FlightShown => NativeMethods.IsWindowVisible(Handle);

    /// <summary>
    /// The host is inset from the virtual-screen union by this much on every edge.
    /// A window that EXACTLY covers a monitor (or their union) is what the shell's
    /// "fullscreen" detectors key on — among them the DND/勿扰 auto-rule ("使用全屏
    /// 模式下的应用时"), which the user observed toggling on and off with every
    /// flight, shifting the tray each time the moon-bell appeared/disappeared. Two
    /// pixels make the host fail every such equality check and are invisible.
    /// <see cref="AnimationEngine.ToHostRect"/> compensates by the same constant.
    /// </summary>
    public const int EdgeInset = 2;

    /// <summary>
    /// Watcher thread, at flight start: anchor over the whole desktop, raise to topmost.
    ///
    /// SHOWWINDOW stays in the flags (it is a no-op when the host is already up), but the
    /// host is no longer hidden between flights: showing a full-desktop layered window
    /// costs DWM a surface allocation, measured at 16ms — and that 16ms used to sit
    /// directly on the minimize path, right where the user sees "it pauses, then flies".
    /// Idle time is now spent parked at the BOTTOM of the z-order instead (invisible by
    /// definition, still composited, so the surface stays warm); raising is a z-order
    /// change and costs well under a millisecond.
    /// </summary>
    public void ShowForFlight(IntPtr target, bool claimed)
    {
        ClearExpiredFreezes();
        var bounds = NativeMethods.GetVirtualScreenBounds();
        var insertAfter = ChooseInsertAfter(target, claimed);
        NativeMethods.SetWindowPos(Handle, insertAfter,
            (int)bounds.X + EdgeInset, (int)bounds.Y + EdgeInset,
            (int)bounds.W - EdgeInset * 2, (int)bounds.H - EdgeInset * 2,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
    }

    /// <summary>Place the layer in the band of its target: claimed flights above the
    /// foreground/taskbar (topmost only when the target is topmost), background/MovedOn
    /// flights directly below the foreground so they never cover it.</summary>
    public static IntPtr ChooseInsertAfter(IntPtr target, bool claimed)
    {
        var fg = NativeMethods.GetForegroundWindow();
        var targetTopmost = target != IntPtr.Zero && IsTopmost(target);
        if (claimed)
        {
            var reference = fg != IntPtr.Zero ? fg : NativeMethods.FindWindowW("Shell_TrayWnd", null);
            if (reference == IntPtr.Zero) return IntPtr.Zero;
            if (IsTopmost(reference) || targetTopmost) return NativeMethods.HWND_TOPMOST;
            var above = NativeMethods.GetWindow(reference, NativeMethods.GW_HWNDPREV);
            return above != IntPtr.Zero ? above : NativeMethods.HWND_TOP;
        }
        if (fg == IntPtr.Zero || fg == target) return NativeMethods.HWND_TOP;
        // A topmost foreground (media player, game overlay): normal-band HWND_TOP stays
        // BELOW it without inserting a normal window into the topmost band.
        if (IsTopmost(fg) && !targetTopmost) return NativeMethods.HWND_TOP;
        return fg;
    }

    private static bool IsTopmost(IntPtr hwnd)
        => hwnd != IntPtr.Zero
           && (NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE) & NativeMethods.WS_EX_TOPMOST) != 0;

    /// <summary>
    /// Slot the host directly BELOW <paramref name="above"/> in the z-order.
    ///
    /// A copy parked there is invisible (the window covers it), cannot cover the window's
    /// own popups (they are above the window), and is revealed the instant the window
    /// stops being composited — which is exactly the frame a minimize happens on. This is
    /// what removes the last frame of background between "window gone" and "copy flying".
    /// </summary>
    public void ParkBelow(IntPtr above)
    {
        if (above == IntPtr.Zero) return;
        NativeMethods.SetWindowPos(Handle, above, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    /// <summary>
    /// Idle state: keep the window and its DWM surface alive, but out of the way —
    /// bottom of the z-order. A colour-keyed surface draws nothing, so this is invisible
    /// even where no other window covers it.
    /// </summary>
    public void ParkIdle()
    {
        // Idle means no flight OWNS this surface — but a landing can still be inside its
        // hold (a flight ends, then the landing freezes its picture). Clearing everything
        // here pulled the cover off that window too, so only expired pictures go. A live
        // one is removed by its own landing, and while the host is parked at the bottom it
        // cannot be seen or reached anyway.
        ClearExpiredFreezes();
        if (!NativeMethods.IsWindowVisible(Handle)) return;
        NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_BOTTOM, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    // ----------------------------------------------------------------- frozen frame

    /// <summary>One window's frozen picture.
    ///
    /// Keyed by HWND because two windows can land within a few milliseconds of each other
    /// (restore A, then restore B). A single slot made them fight over one picture: B's
    /// landing either reported success while the surface still held A's image — leaving
    /// B's rectangle bare for the whole hold — or pulled A's cover when A's timer fired.
    /// Per-window slots make that interleaving impossible by construction.</summary>
    private sealed class FreezeSlot
    {
        public IntPtr Hwnd;
        public Bitmap? Img;
        public Point At;
        public int W, H;
        public long ExpiresAtMs;
    }

    private readonly List<FreezeSlot> _freezes = new();

    /// <summary>
    /// Photographs what is currently on screen at <paramref name="screenRect"/> and paints
    /// it into THIS window, so the copy's last frame survives the instant the DWM
    /// thumbnail is unregistered.
    ///
    /// WHY THE HOST AND NOT A SEPARATE COVER WINDOW
    /// --------------------------------------------
    /// A window whose whole job is "sit on top of someone else's window" is a liability:
    /// it outlives its reason if any release path is missed, and a stale one is literally
    /// a picture of an app that no longer responds. This host is already the topmost,
    /// click-through, colour-keyed surface the copy lives on, and it is parked at the
    /// BOTTOM of the z-order the moment the flight ends — so the worst possible failure
    /// (a picture that is never cleared) is invisible instead of fatal.
    ///
    /// Returns false when there is nothing trustworthy to freeze; the caller then reveals
    /// the window directly (never worse than not freezing at all).
    /// </summary>
    public bool FreezeAt(IntPtr hwnd, DRect screenRect)
    {
        if (!screenRect.IsValid || screenRect.W < 16 || screenRect.H < 16) return false;
        var bmp = CaptureScreenLayered((int)Math.Round(screenRect.X),
            (int)Math.Round(screenRect.Y), (int)Math.Round(screenRect.W), (int)Math.Round(screenRect.H));
        if (bmp == null) return false;
        return InstallFreeze(hwnd, screenRect, bmp);
    }

    /// <summary>Capture on a worker thread, then install + paint on the host thread.
    /// The whole-window BitBlt + readback used to run synchronously on the watcher
    /// thread, directly on the landing critical path.</summary>
    public void FreezeAtAsync(IntPtr hwnd, DRect screenRect, Action<bool> done)
    {
        if (!screenRect.IsValid || screenRect.W < 16 || screenRect.H < 16) { done(false); return; }
        var x = (int)Math.Round(screenRect.X);
        var y = (int)Math.Round(screenRect.Y);
        var w = (int)Math.Round(screenRect.W);
        var h = (int)Math.Round(screenRect.H);
        _ = Task.Run(() =>
        {
            var bmp = CaptureScreenLayered(x, y, w, h);
            if (bmp == null) { done(false); return; }
            var posted = BeginOnHost(() =>
            {
                var ok = InstallFreeze(hwnd, screenRect, bmp);
                if (!ok) bmp.Dispose();
                done(ok);
            });
            if (!posted) { bmp.Dispose(); done(false); }
        });
    }

    private bool InstallFreeze(IntPtr hwnd, DRect screenRect, Bitmap bmp)
    {
        var origin = NativeMethods.GetVirtualScreenBounds();
        var w = bmp.Width;
        var h = bmp.Height;
        var at = new Point((int)Math.Round(screenRect.X) - (int)origin.X - EdgeInset,
                           (int)Math.Round(screenRect.Y) - (int)origin.Y - EdgeInset);
        var inside = at.X >= 0 && at.Y >= 0
                     && at.X + w <= ClientSize.Width && at.Y + h <= ClientSize.Height;
        if (!inside && IsFlat(bmp))
        {
            Log.Debug($"freeze refused 0x{hwnd:X}: {w}x{h} outside the host came back uniform");
            return false;
        }
        lock (_freezes)
        {
            DropLocked(f => f.Hwnd == hwnd);
            _freezes.Add(new FreezeSlot
            {
                Hwnd = hwnd,
                Img = bmp,
                At = at,
                W = w,
                H = h,
                ExpiresAtMs = Environment.TickCount64 + 1200,
            });
        }
        RepaintNow();
        return true;
    }

    /// <summary>Moves/resizes a frozen picture to the window's LIVE rectangle so the
    /// cover stays exactly over the window it stands in for until the reveal.</summary>
    public bool AlignFreeze(IntPtr hwnd, DRect screenRect)
    {
        if (!screenRect.IsValid) return false;
        var origin = NativeMethods.GetVirtualScreenBounds();
        var w = (int)Math.Round(screenRect.W);
        var h = (int)Math.Round(screenRect.H);
        if (w < 16 || h < 16) return false;
        var at = new Point((int)Math.Round(screenRect.X) - (int)origin.X - EdgeInset,
                           (int)Math.Round(screenRect.Y) - (int)origin.Y - EdgeInset);
        var changed = false;
        lock (_freezes)
        {
            foreach (var f in _freezes)
            {
                if (f.Hwnd != hwnd || f.Img == null) continue;
                if (f.At == at && f.W == w && f.H == h) return true;
                f.At = at;
                f.W = w;
                f.H = h;
                f.ExpiresAtMs = Environment.TickCount64 + 1200;
                changed = true;
                break;
            }
        }
        if (!changed) return false;
        RepaintNow();
        return true;
    }

    public bool HasFreeze(IntPtr hwnd)
    {
        lock (_freezes)
        {
            foreach (var f in _freezes)
                if (f.Hwnd == hwnd && f.Img != null) return true;
        }
        return false;
    }

    /// <summary>Drops one window's picture. Host thread; no-op when nothing is frozen.</summary>
    public void ClearFreeze(IntPtr hwnd)
    {
        lock (_freezes)
        {
            if (DropLocked(f => f.Hwnd == hwnd) == 0) return;
        }
        RepaintNow();
    }

    /// <summary>Drops every picture. Only for moments where NO picture can be legitimate —
    /// app exit, session teardown. Flight start and idle use <see cref="ClearExpiredFreezes"/>:
    /// a picture can still be live while another window flies, and clearing it exposed that
    /// window's unpainted surface.</summary>
    public void ClearAllFreezes()
    {
        lock (_freezes)
        {
            if (DropLocked(_ => true) == 0) return;
        }
        RepaintNow();
    }

    /// <summary>Drops the pictures whose hold has run out, keeps the ones still covering a
    /// window that has not been repainted yet. Used at flight start and when the host goes
    /// idle — the two moments a blanket clear used to run and tear a live cover away.</summary>
    public void ClearExpiredFreezes()
    {
        var now = Environment.TickCount64;
        lock (_freezes)
        {
            if (DropLocked(f => now >= f.ExpiresAtMs) == 0) return;
        }
        RepaintNow();
    }

    private int DropLocked(Predicate<FreezeSlot> match)
    {
        var n = 0;
        for (var i = _freezes.Count - 1; i >= 0; i--)
        {
            if (!match(_freezes[i])) continue;
            _freezes[i].Img?.Dispose();
            _freezes.RemoveAt(i);
            n++;
        }
        return n;
    }

    private void RepaintNow()
    {
        if (!IsHandleCreated) return;
        Invalidate();
        Update();          // synchronous WM_PAINT: the picture is in the surface NOW
    }

    /// <summary>
    /// Screen readback that INCLUDES layered windows.
    ///
    /// `Graphics.CopyFromScreen` cannot express this: it validates the raster op against
    /// the CopyPixelOperation enum and rejects SRCCOPY|CAPTUREBLT (0x40CC0020), so the one
    /// flag that matters is unreachable through it. A plain BitBlt without CAPTUREBLT
    /// excludes every layered window — and the copy is drawn by DWM onto exactly such a
    /// window — so it returns the wallpaper behind the copy. That is what the old cover
    /// froze: a rectangle of desktop sitting where the app should be.
    ///
    /// Format32bppRgb, not Argb: the alpha byte of a GDI screen readback is 0 on most
    /// drivers, and GDI+ would composite the whole picture away (A=0) — invisible on this
    /// machine, broken on the next one, with nothing in the log to show for it.
    /// </summary>
    private static Bitmap? CaptureScreenLayered(int x, int y, int w, int h)
    {
        var screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return null;
        var mem = CreateCompatibleDC(screen);
        var bmi = new BitmapInfo
        {
            Header = new BitmapInfoHeader
            {
                Size = Marshal.SizeOf<BitmapInfoHeader>(),
                Width = w,
                Height = -h,          // top-down: row 0 is the top of the screen
                Planes = 1,
                BitCount = 32,
            },
        };
        var dib = CreateDIBSection(mem, ref bmi, 0, out var bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero)
        {
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
            return null;
        }
        var old = SelectObject(mem, dib);
        var ok = BitBlt(mem, 0, 0, w, h, screen, x, y, 0x40CC0020 /* SRCCOPY | CAPTUREBLT */);
        Bitmap? bmp = null;
        if (ok)
        {
            bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            var data = bmp.LockBits(new Rectangle(0, 0, w, h),
                System.Drawing.Imaging.ImageLockMode.WriteOnly,
                System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            try
            {
                // The DIB is top-down (negative height) and the lock is 32bpp with a
                // contiguous stride in the overwhelming majority of cases: copy once.
                if (data.Stride == w * 4)
                {
                    var buf = new byte[w * h * 4];
                    Marshal.Copy(bits, buf, 0, buf.Length);
                    Marshal.Copy(buf, 0, data.Scan0, buf.Length);
                }
                else
                {
                    var row = new byte[w * 4];
                    for (var i = 0; i < h; i++)
                    {
                        Marshal.Copy(IntPtr.Add(bits, i * w * 4), row, 0, row.Length);
                        Marshal.Copy(row, 0, IntPtr.Add(data.Scan0, i * data.Stride), row.Length);
                    }
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
        }
        SelectObject(mem, old);
        DeleteObject(dib);
        DeleteDC(mem);
        ReleaseDC(IntPtr.Zero, screen);
        return bmp;
    }

    private static bool IsFlat(Bitmap bmp)
    {
        var first = bmp.GetPixel(0, 0).ToArgb();
        for (var y = 0; y < bmp.Height; y += Math.Max(1, bmp.Height / 12))
        {
            for (var x = 0; x < bmp.Width; x += Math.Max(1, bmp.Width / 12))
            {
                if (bmp.GetPixel(x, y).ToArgb() != first) return false;
            }
        }
        return true;
    }

    /// <summary>Re-anchor to the current desktop without changing visibility.</summary>
    public void Reposition()
    {
        var bounds = NativeMethods.GetVirtualScreenBounds();
        NativeMethods.SetWindowPos(Handle, IntPtr.Zero,
            (int)bounds.X + EdgeInset, (int)bounds.Y + EdgeInset,
            (int)bounds.W - EdgeInset * 2, (int)bounds.H - EdgeInset * 2,
            NativeMethods.SWP_NOACTIVATE | 0x0004 /* SWP_NOZORDER */);
    }

    /// <summary>Any thread, including the guardian next to a wedged owner: ShowWindowAsync
    /// posts instead of sending, so it cannot block on the frozen pump. This is the
    /// emergency path only (a stalled watcher); normal idling uses <see cref="ParkIdle"/>.</summary>
    public void HideOverlay() => _ = NativeMethods.ShowWindowAsync(Handle, 0 /* SW_HIDE */);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        NativeMethods.SetLayeredWindowAttributes(Handle, ColorKey, 255, NativeMethods.LWA_COLORKEY);
        // bring it up ONCE, at startup: every later show would cost a surface allocation
        // (see ShowForFlight)
        Reposition();
        _ = NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_BOTTOM,
            0, 0, 0, 0, NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE
                       | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        // background first: everything that is not a picture must stay the colour key,
        // i.e. fully transparent (drawing over an erased background keeps one WM_PAINT,
        // so the surface never shows an intermediate state)
        base.OnPaint(e);
        lock (_freezes)
        {
            foreach (var f in _freezes)
            {
                if (f.Img == null) continue;
                // Explicit pixel-unit rectangle. DrawImageUnscaled is documented as 1:1 but
                // still consults the bitmap's own resolution metadata; a frame captured at
                // 96 DPI and drawn while the host sits on a 144/192 DPI monitor comes out
                // 1.5-2.0x too large, so the frozen picture extends past the window it is
                // standing in for and the hand-over lands on the wrong rectangle.
                e.Graphics.DrawImage(f.Img,
                    new Rectangle(f.At.X, f.At.Y, f.W, f.H),
                    0, 0, f.Img.Width, f.Img.Height, GraphicsUnit.Pixel);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_freezes)
            {
                foreach (var f in _freezes) f.Img?.Dispose();
                _freezes.Clear();
            }
        }
        base.Dispose(disposing);
    }

    protected override void WndProc(ref Message m)
    {
        Guardian.Touch();
        if (m.Msg == unchecked((int)WmPump))
        {
            Pump?.Invoke();
            m.Result = IntPtr.Zero;
            return;
        }
        if (m.Msg == 0x007E) // WM_DISPLAYCHANGE
        {
            // no Reposition here: the DisplayChanged handler re-anchors origin first
            // and the host second — doing both here inverted that order for one frame
            DisplayChanged?.Invoke();
        }
        base.WndProc(ref m);
    }

    /// <summary>Safe to call from any thread.</summary>
    public void PostPump() => NativeMethods.PostMessageW(Handle, WmPump, IntPtr.Zero, IntPtr.Zero);

    /// <summary>Marshals an action onto the host (watcher) thread.</summary>
    /// <summary>Returns false when the host is gone and the action was NOT queued. Callers
    /// that swallowed a click must then honour it themselves instead of letting it vanish.</summary>
    public bool BeginOnHost(Action action)
    {
        try
        {
            if (IsDisposed || !IsHandleCreated) return false;
            _ = BeginInvoke(action);
            return true;
        }
        catch (ObjectDisposedException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(
        IntPtr dc, ref BitmapInfo bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(
        IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
}
