using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace WinMotion;

/// <summary>
/// Invisible, click-through window that hosts DWM thumbnails. A HOT layer is
/// topmost (WS_EX_TOPMOST) and carries minimize/restore and claimed open flights so
/// copies stay above the taskbar and any new foreground window; a QUIET layer is a
/// normal-band window placed below the foreground for background/MovedOn opens.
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

    private readonly bool _topmost;

    /// <summary>True for a hot flight layer (topmost band); false for the quiet layer
    /// and the pre-park layer, which live in the normal band below the foreground.</summary>
    public bool IsHotLayer => _topmost;

    public OverlayHost(bool topmost = false)
    {
        _topmost = topmost;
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
            cp.ExStyle |= unchecked((int)(
                NativeMethods.WS_EX_LAYERED |
                NativeMethods.WS_EX_TRANSPARENT |
                NativeMethods.WS_EX_NOACTIVATE |
                NativeMethods.WS_EX_TOOLWINDOW));
            if (_topmost) cp.ExStyle |= unchecked((int)NativeMethods.WS_EX_TOPMOST);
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
        // HOT: always the topmost band. The taskbar (Shell_TrayWnd) is topmost and a new
        // foreground window is inserted at the top of the normal band; a normal-band host
        // was covered by both, which is how minimize/restore/open copies disappeared
        // mid-flight. QUIET: normal band directly below the foreground so a background or
        // MovedOn flight never paints over what the user is looking at.
        var insertAfter = _topmost ? NativeMethods.HWND_TOPMOST : QuietInsertAfter(target);
        var ok = NativeMethods.SetWindowPos(Handle, insertAfter,
            (int)bounds.X + EdgeInset, (int)bounds.Y + EdgeInset,
            (int)bounds.W - EdgeInset * 2, (int)bounds.H - EdgeInset * 2,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
        var err = Marshal.GetLastWin32Error();
        Log.Info($"host show 0x{Handle.ToInt64():X} ok={ok} err={err} hot={_topmost} "
                 + $"after=0x{insertAfter.ToInt64():X} vis={NativeMethods.IsWindowVisible(Handle)} top={IsTopmost(Handle)}");
    }

    /// <summary>Shows the layer for a flight and validates that the OS actually put it
    /// where we asked: visible and topmost. A retry re-asserts the top of the band and
    /// the show state; callers log the verdict and, when it still fails, choose another
    /// hot host instead of animating onto an unusable layer.</summary>
    public bool TryShowForFlight(IntPtr target, bool claimed, out string why)
    {
        ShowForFlight(target, claimed);
        if (IsTopmost(Handle))
        {
            why = "ok";
            return true;
        }
        var okTop = NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_TOP, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        var topErr = Marshal.GetLastWin32Error();
        if (!NativeMethods.IsWindowVisible(Handle))
            NativeMethods.ShowWindow(Handle, NativeMethods.SW_SHOWNOACTIVATE);
        ShowForFlight(target, claimed);
        var ok = NativeMethods.IsWindowVisible(Handle) && IsTopmost(Handle);
        why = ok
            ? "ok-retry"
            : $"FAIL vis={NativeMethods.IsWindowVisible(Handle)} top={IsTopmost(Handle)} "
              + $"err={Marshal.GetLastWin32Error()} retryTop={okTop} retryErr={topErr}";
        return ok;
    }

    private static IntPtr QuietInsertAfter(IntPtr target)
    {
        var fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero) return NativeMethods.HWND_TOP;
        // Target already foreground: pass the TARGET, which puts the quiet host directly
        // BELOW it. The old early return used HWND_TOP here, i.e. the top of the normal
        // band — above the foreground target, so a "quiet" background/MovedOn copy flew
        // over the very window it promised never to cover.
        if (fg == target) return target;
        // topmost foreground: HWND_TOP of the normal band stays below it without
        // inserting a normal window into the topmost band
        if (IsTopmost(fg) && (target == IntPtr.Zero || !IsTopmost(target))) return NativeMethods.HWND_TOP;
        return fg;
    }

    /// <summary>Re-asserts a HOT host above a window that just became foreground (a new
    /// foreground is inserted at the top of the topmost band and otherwise covers the
    /// flying copy until the next frame). No-op for a non-topmost host.</summary>
    public void RaiseHot()
    {
        if (!_topmost || !NativeMethods.IsWindow(Handle)) return;
        var ok = NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        var err = Marshal.GetLastWin32Error();
        if (!ok)
            Log.Info($"host raise 0x{Handle.ToInt64():X} failed ok={ok} err={err} vis={NativeMethods.IsWindowVisible(Handle)} top={IsTopmost(Handle)}");
        else if (Log.Verbose)
            Log.Debug($"host raise 0x{Handle.ToInt64():X} ok=True err={err} vis={NativeMethods.IsWindowVisible(Handle)} top={IsTopmost(Handle)}");
    }

    /// <summary>True MovedOn discovered mid-flight: drop the hot layer back into the normal
    /// band directly below <paramref name="fg"/> so the flying copy stops covering the
    /// window the user moved to.</summary>
    public void DemoteBelow(IntPtr fg)
    {
        if (!NativeMethods.IsWindow(Handle)) return;
        var ok1 = NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        var err1 = Marshal.GetLastWin32Error();
        var after = QuietInsertAfter(IntPtr.Zero);
        if (fg != IntPtr.Zero && fg != Handle)
            after = IsTopmost(fg) ? NativeMethods.HWND_TOP : fg;
        var ok2 = NativeMethods.SetWindowPos(Handle, after, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        var err2 = Marshal.GetLastWin32Error();
        if (!ok1 || !ok2)
            Log.Info($"host demote 0x{Handle.ToInt64():X} ok1={ok1} err1={err1} ok2={ok2} err2={err2} after=0x{after.ToInt64():X}");
    }

    internal static bool IsTopmost(IntPtr hwnd)
        => hwnd != IntPtr.Zero
           && (NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE) & NativeMethods.WS_EX_TOPMOST) != 0;

    /// <summary>True when <paramref name="host"/> sits above <paramref name="fg"/> in the
    /// live z-order. Walks top-down from the very top of the topmost band (first encounter
    /// wins), so both a topmost host over a normal foreground and a normal host below it
    /// answer truthfully.</summary>
    internal static bool HostAboveForeground(OverlayHost host, IntPtr fg)
    {
        try
        {
            // GetWindow(NULL, GW_HWNDFIRST) returns NULL on this platform; only
            // GetTopWindow(NULL) actually yields the topmost window of the z-order.
            var h = NativeMethods.GetTopWindow(IntPtr.Zero);
            for (var i = 0; i < 2048 && h != IntPtr.Zero; i++)
            {
                if (h == host.Handle) return true;
                if (h == fg) return false;
                h = NativeMethods.GetWindow(h, NativeMethods.GW_HWNDNEXT);
            }
        }
        catch { }
        return false;
    }

    private static readonly ConcurrentDictionary<IntPtr, byte> LiveHandles = new();

    internal static bool IsOverlayHandle(IntPtr hwnd)
        => hwnd != IntPtr.Zero && LiveHandles.ContainsKey(hwnd);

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
        var ok = NativeMethods.SetWindowPos(Handle, above, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        if (!ok)
            Log.Info($"host park-below 0x{Handle.ToInt64():X} failed err={Marshal.GetLastWin32Error()} after=0x{above.ToInt64():X}");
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
        // A hot layer is topmost: HWND_BOTTOM alone keeps it at the bottom of the topmost
        // band (still above every normal window). Drop topmost first so idle lands behind
        // everything; the next ShowForFlight(HWND_TOPMOST) re-promotes it.
        if (_topmost)
        {
            var ok1 = NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            var err1 = Marshal.GetLastWin32Error();
            if (!ok1) Log.Info($"host park-notopmost 0x{Handle.ToInt64():X} failed err={err1}");
        }
        var ok2 = NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_BOTTOM, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        var err2 = Marshal.GetLastWin32Error();
        if (!ok2) Log.Info($"host park-bottom 0x{Handle.ToInt64():X} failed err={err2}");
        else if (Log.Verbose) Log.Debug($"host park 0x{Handle.ToInt64():X} ok=True err={err2}");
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
    /// <summary>Full-screen pre-launch pictures for LaunchGhost. Kept separate from the
    /// target-rect landing freezes: a ghost covers the WHOLE desktop (so an existing app
    /// being activated and a create-visible window cannot flash around the copy), and it
    /// must never be AlignFreeze-scaled into the target rect at reveal.</summary>
    private sealed class GhostSlot
    {
        public IntPtr Hwnd;
        public Bitmap? Img;
        public long ExpiresAtMs;
    }
    private readonly List<GhostSlot> _ghosts = new();

    public bool InstallGhost(IntPtr hwnd, Bitmap fullScreen, long ttlMs = 5000)
    {
        if (fullScreen == null) return false;
        lock (_freezes)
        {
            for (var i = _ghosts.Count - 1; i >= 0; i--)
                if (_ghosts[i].Hwnd == hwnd)
                {
                    _ghosts[i].Img?.Dispose();
                    _ghosts.RemoveAt(i);
                }
            _ghosts.Add(new GhostSlot
            {
                Hwnd = hwnd,
                Img = fullScreen,
                ExpiresAtMs = Environment.TickCount64 + Math.Max(200, ttlMs),
            });
        }
        RepaintNow();
        return true;
    }

    public bool HasGhost(IntPtr hwnd)
    {
        lock (_freezes)
            foreach (var g in _ghosts)
                if (g.Hwnd == hwnd && g.Img != null) return true;
        return false;
    }

    /// <summary>A pre-press cover is installed before any window exists (keyed by a
    /// synthetic slot from the launch intent). When the window appears the same picture
    /// is re-keyed to the real hwnd — the cover was already up before the window ever
    /// became visible, so nothing is captured or installed after the fact.</summary>
    public bool RebindGhost(IntPtr fromKey, IntPtr toKey)
    {
        if (fromKey == IntPtr.Zero || toKey == IntPtr.Zero) return false;
        if (fromKey == toKey) return HasGhost(toKey);
        var moved = false;
        lock (_freezes)
        {
            for (var i = _ghosts.Count - 1; i >= 0; i--)
            {
                if (_ghosts[i].Hwnd != toKey) continue;
                _ghosts[i].Img?.Dispose();
                _ghosts.RemoveAt(i);
            }
            for (var i = 0; i < _ghosts.Count; i++)
            {
                if (_ghosts[i].Hwnd != fromKey) continue;
                _ghosts[i].Hwnd = toKey;
                // The slot is owned by a FLIGHT now: renew its life so another flight on
                // this host (ShowForFlight -> ClearExpiredFreezes) cannot clear the cover
                // mid-air because the install-time TTL ran out.
                _ghosts[i].ExpiresAtMs = Environment.TickCount64 + 2000;
                moved = _ghosts[i].Img != null;
                break;
            }
        }
        if (moved) RepaintNow();
        return moved;
    }

    /// <summary>Read-only lookup of the installed cover bitmap (no repaint, no transfer).
    /// Paired with <see cref="DetachGhost"/> so the cover layer keeps painting the
    /// picture until the flight layer has installed the identical one.</summary>
    public Bitmap? PeekGhost(IntPtr hwnd)
    {
        lock (_freezes)
            for (var i = 0; i < _ghosts.Count; i++)
                if (_ghosts[i].Hwnd == hwnd && _ghosts[i].Img != null) return _ghosts[i].Img;
        return null;
    }

    /// <summary>Removes the cover slot for <paramref name="hwnd"/> WITHOUT disposing the
    /// bitmap (ownership already moved to another host) and repaints.</summary>
    public Bitmap? DetachGhost(IntPtr hwnd)
    {
        Bitmap? img = null;
        lock (_freezes)
        {
            for (var i = _ghosts.Count - 1; i >= 0; i--)
            {
                if (_ghosts[i].Hwnd != hwnd) continue;
                img = _ghosts[i].Img;
                _ghosts[i].Img = null;
                _ghosts.RemoveAt(i);
                break;
            }
        }
        if (img != null) RepaintNow();
        return img;
    }

    /// <summary>Detaches the cover bitmap for <paramref name="hwnd"/> without disposing
    /// it. Used to hand an installed pre-cover from the dedicated cover layer to a flight
    /// layer (the ghost then owns the normal flight accounting).</summary>
    public Bitmap? TakeGhost(IntPtr hwnd)
    {
        Bitmap? img = null;
        lock (_freezes)
        {
            for (var i = _ghosts.Count - 1; i >= 0; i--)
            {
                if (_ghosts[i].Hwnd != hwnd) continue;
                img = _ghosts[i].Img;
                _ghosts[i].Img = null;
                _ghosts.RemoveAt(i);
                break;
            }
        }
        if (img != null) RepaintNow();
        return img;
    }

    public void ClearGhost(IntPtr hwnd)
    {
        var n = 0;
        lock (_freezes)
        {
            for (var i = _ghosts.Count - 1; i >= 0; i--)
                if (_ghosts[i].Hwnd == hwnd)
                {
                    _ghosts[i].Img?.Dispose();
                    _ghosts.RemoveAt(i);
                    n++;
                }
        }
        if (n > 0) RepaintNow();
    }

    /// <summary>
    /// Photographs what is currently on screen at <paramref name="screenRect"/> and paints
    /// it into THIS window, so the copy's last frame survives the instant the DWM
    /// thumbnail is unregistered.
    ///
    /// WHY THE HOST AND NOT A SEPARATE COVER WINDOW
    /// --------------------------------------------
    /// A window whose whole job is "sit on top of someone else's window" is a liability:
    /// it outlives its reason if any release path is missed, and a stale one is literally
    /// a picture of an app that no longer responds. The landing freezes on the SAME
    /// host that carries the copy (see WindowRecord.FlightHost), and that host is parked
    /// out of the way the moment its flight ends — so the worst possible failure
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

    /// <summary>
    /// Installs a caller-supplied picture (a pre-launch screen snapshot for LaunchGhost)
    /// on the same cover surface the landing freeze uses. The slot stays alive for
    /// <paramref name="ttlMs"/>; landing's AlignFreeze/ClearFreeze then take it over.
    /// </summary>
    public bool InstallCover(IntPtr hwnd, DRect screenRect, Bitmap cropped, long ttlMs = 5000)
        => cropped != null && screenRect.IsValid && InstallFreeze(hwnd, screenRect, cropped, ttlMs);

    private bool InstallFreeze(IntPtr hwnd, DRect screenRect, Bitmap bmp, long ttlMs = 1200)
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
                ExpiresAtMs = Environment.TickCount64 + Math.Max(200, ttlMs),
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
        var n = 0;
        lock (_freezes)
        {
            n += DropLocked(_ => true);
            for (var i = _ghosts.Count - 1; i >= 0; i--)
            {
                _ghosts[i].Img?.Dispose();
                _ghosts.RemoveAt(i);
                n++;
            }
        }
        if (n > 0) RepaintNow();
    }

    /// <summary>Drops the pictures whose hold has run out, keeps the ones still covering a
    /// window that has not been repainted yet. Used at flight start and when the host goes
    /// idle — the two moments a blanket clear used to run and tear a live cover away.</summary>
    public void ClearExpiredFreezes()
    {
        var now = Environment.TickCount64;
        var n = 0;
        lock (_freezes)
        {
            n += DropLocked(f => now >= f.ExpiresAtMs);
            for (var i = _ghosts.Count - 1; i >= 0; i--)
                if (now >= _ghosts[i].ExpiresAtMs)
                {
                    _ghosts[i].Img?.Dispose();
                    _ghosts.RemoveAt(i);
                    n++;
                }
        }
        if (n > 0) RepaintNow();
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

    /// <summary>Screen readback used for pre-press snapshots and landing freezes.
    /// Prefers the DXGI Desktop Duplication sampler (a few ms, does not stall DWM);
    /// falls back to the GDI BitBlt + CAPTUREBLT path only when duplication is
    /// unavailable or the rectangle is outside the duplicated output.</summary>
    internal static Bitmap? CaptureScreenLayered(int x, int y, int w, int h)
    {
        try
        {
            var dx = DesktopFrameSource.TryCapture(x, y, w, h);
            if (dx != null) return dx;
        }
        catch (Exception ex)
        {
            Log.Debug($"dxgi capture failed, falling back to BitBlt: {ex.Message}");
        }
        return CaptureScreenBitBlt(x, y, w, h);
    }

    /// <summary>
    /// Legacy screen readback that INCLUDES layered windows (BitBlt + CAPTUREBLT).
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
    private static Bitmap? CaptureScreenBitBlt(int x, int y, int w, int h)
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
                    // one direct native copy: the temporary 20MB byte[] per freeze was
                    // pure overhead on the landing critical path
                    MoveMemory(data.Scan0, bits, (UIntPtr)(long)(w * h * 4));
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
        LiveHandles[Handle] = 0;
        NativeMethods.SetLayeredWindowAttributes(Handle, ColorKey, 255, NativeMethods.LWA_COLORKEY);
        // bring it up ONCE, at startup: every later show would cost a surface allocation
        // (see ShowForFlight)
        Reposition();
        _ = NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_BOTTOM,
            0, 0, 0, 0, NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE
                       | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
        // ShowInTaskbar=false makes WinForms attach a hidden owner window; moving that
        // owner drags the host out of the topmost band with it. The host already carries
        // WS_EX_TOOLWINDOW, so it stays out of the taskbar and Alt+Tab without an owner.
        NativeMethods.SetWindowLongPtr(Handle, NativeMethods.GWLP_HWNDPARENT, IntPtr.Zero);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        LiveHandles.TryRemove(Handle, out _);
        base.OnHandleDestroyed(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        // background first: everything that is not a picture must stay the colour key,
        // i.e. fully transparent (drawing over an erased background keeps one WM_PAINT,
        // so the surface never shows an intermediate state)
        base.OnPaint(e);
        lock (_freezes)
        {
            foreach (var g in _ghosts)
            {
                if (g.Img == null) continue;
                // The host origin is (virtual origin + EdgeInset); drawing the virtual
                // screen image at -EdgeInset puts every captured pixel back where it was.
                // Explicit pixel units: the DPI-scaled overload would resize a 2880x1800
                // capture at 200% and push the cover out of alignment with the desktop.
                e.Graphics.DrawImage(g.Img,
                    new Rectangle(-EdgeInset, -EdgeInset, g.Img.Width, g.Img.Height),
                    0, 0, g.Img.Width, g.Img.Height, GraphicsUnit.Pixel);
            }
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
                foreach (var g in _ghosts) g.Img?.Dispose();
                _ghosts.Clear();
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
    [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory", SetLastError = false)]
    private static extern void MoveMemory(IntPtr dest, IntPtr src, UIntPtr count);
}
