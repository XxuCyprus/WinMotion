using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace WinMotion;

/// <summary>
/// The card host owns a dedicated STA thread. The card's per-frame GDI+ rendering used
/// to run on the WATCHER thread (the card was a Form created by a handler, ticking on
/// that thread's loop) — during every flight the very thread that must win
/// millisecond races against window first-compositions was busy composing bitmaps at
/// 100fps. The card is decoration; it must never cost the animation anything.
/// </summary>
internal static class SplashCardHost
{
    private static Control? _marshal;
    private static readonly object Gate = new();
    // set once the card thread's message loop exists — a plain field polled from
    // another thread could legally stay cached on ARM64; an event has happens-before
    private static readonly ManualResetEventSlim ThreadReady = new(false);
    // latched when the card thread provably cannot come up: without this, every future
    // launch would block the WATCHER thread for the full 2s handshake timeout and
    // spawn a fresh doomed thread — a recurring stall on the one thread that must
    // win millisecond races
    private static bool _failed;
    private static Thread? _hostThread;

    private static void EnsureThread()
    {
        lock (Gate)
        {
            if (_marshal != null || _failed) return;
            // a previous start still initializing (slow volume/AV scan): do NOT stack
            // another STA host thread — one skipped card is cheaper than an orphaned
            // parked thread per attempt
            if (_hostThread is { IsAlive: true }) return;
            var thread = new Thread(() =>
            {
                try
                {
                    var c = new Control();
                    _ = c.Handle; // force handle creation on this thread
                    _marshal = c;
                    ThreadReady.Set();
                    Application.Run();
                }
                catch (Exception ex)
                {
                    Log.Debug($"card host thread failed: {ex.Message}");
                }
            })
            { IsBackground = true, Name = "WinMotion-SplashHost" };
            _hostThread = thread;
            try
            {
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
            }
            catch (Exception ex)
            {
                Log.Debug($"card host thread could not start: {ex.Message}");
                _failed = true;
                return;
            }

            // A SHORT wait, not 2s: this runs while holding Gate, on whichever thread asked
            // for the first card — in practice the watcher, i.e. the thread that drives
            // every flight and every landing hand-over. 2 seconds of "the first card
            // appears reliably" is not worth 2 seconds of a frozen animation pipeline; if
            // the host is slower than this the card is skipped, which is exactly what the
            // `m == null` path in Run() already handles.
            if (!ThreadReady.Wait(120))
            {
                if (!thread.IsAlive)
                {
                    _failed = true;
                    Log.Debug("card host thread died at startup — cards disabled this session");
                }
                else
                {
                    Log.Debug("card host thread slow to start — first card may be skipped");
                }
            }
        }
    }

    /// <summary>Runs the action on the card thread; silently drops it if the host died.</summary>
    public static void Run(Action action)
    {
        Control? m;
        lock (Gate) { EnsureThread(); m = _marshal; }
        if (m == null) return;
        try
        {
            if (!m.IsDisposed) m.BeginInvoke(action);
        }
        catch (Exception ex)
        {
            Log.Debug($"card post failed: {ex.Message}");
        }
    }
}

/// <summary>
/// Thread-safe handle to a (possibly not yet created) card. The card itself lives on
/// the card host thread; the watcher thread only ever sees this.
/// </summary>
internal sealed class SplashHandle
{
    private SplashCard? _card;
    private volatile bool _dissolved;

    public void Attach(SplashCard? card)
    {
        _card = card;
        if (_dissolved) card?.Dissolve(); // dissolve already requested before creation
    }

    public void Dissolve()
    {
        _dissolved = true;
        SplashCardHost.Run(() => _card?.Dissolve());
    }
}

/// <summary>
/// The launch card: a small rounded card with the app's icon that materializes at the
/// click point the moment a window starts appearing — visible from the FIRST frame,
/// even while the real window has not painted anything yet. This is what makes the
/// open animation read as "从哪来" for cold-start launches instead of starting midway.
///
/// Rendering is per-pixel alpha via <c>UpdateLayeredWindow</c>. The previous version
/// used whole-window <c>LWA_ALPHA</c> over a form whose background painting had been
/// suppressed, which cannot express transparency at all: every pixel the card did not
/// cover stayed fully opaque, so the "rounded card" shipped as a square with black
/// corners. It also resized the window to the scaled size while drawing the card
/// scaled by a second factor inside that window, so the card slid to the bottom-right
/// and was clipped during the entrance.
///
/// Now every frame draws the whole card — rounded rect, border, icon — into a fresh
/// ARGB bitmap at the exact target size, and pushes it to the compositor with the
/// window anchored on the click point.
///
/// Lifecycle: entrance (scale 0.55→1 + fade in, ~120ms) → hold → Dissolve() fades out
/// (~280ms) and closes. Lives on the card host thread; never activates, never takes
/// clicks, never blocks the watcher thread.
/// </summary>
internal sealed class SplashCard : Form
{
    private const int EntranceMs = 90;

    private readonly Bitmap? _icon;
    private readonly DPoint _anchor;
    private readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 10 };
    private double _dpiScale = 1.0;
    private int _px;
    private long _autoDissolveAtMs;
    private int _dissolveMs = 180;
    private bool _dissolving;
    private long _dissolveStartMs;
    private bool _closed;

    private SplashCard(Bitmap? icon, DPoint anchor)
    {
        _icon = icon;
        _anchor = anchor;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = true;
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
                NativeMethods.WS_EX_NOACTIVATE |
                NativeMethods.WS_EX_TOPMOST |
                NativeMethods.WS_EX_TOOLWINDOW));
            return cp;
        }
    }

    // The layered surface is painted through UpdateLayeredWindow; WinForms must not
    // paint over it.
    protected override void OnPaintBackground(PaintEventArgs e) { }
    protected override void OnPaint(PaintEventArgs e) { }

    private double CurrentScale()
    {
        var t = Math.Clamp(_sw.Elapsed.TotalMilliseconds / EntranceMs, 0.0, 1.0);
        var e = 1 - Math.Pow(1 - t, 3);
        var scale = 0.55 + 0.45 * e;

        if (_dissolving)
        {
            // Shrink while fading: the card is a placeholder for the window's first
            // unpainted frame, and by the time it goes away the flying copy is already
            // several times its size. Fading in place leaves a square ghost sitting at
            // the click point while the copy sails off; collapsing into it reads as the
            // card being absorbed.
            var d = Math.Clamp((_sw.Elapsed.TotalMilliseconds - _dissolveStartMs) / _dissolveMs, 0.0, 1.0);
            scale *= 1.0 - 0.45 * d;
        }

        return scale;
    }

    private byte CurrentAlpha()
    {
        var elapsed = _sw.Elapsed.TotalMilliseconds;

        if (_dissolving)
        {
            var t = Math.Clamp((elapsed - _dissolveStartMs) / _dissolveMs, 0.0, 1.0);
            return (byte)(255 * (1 - t));
        }

        // A fully opaque card appearing in a single frame is a flash, not an entrance.
        // Fade it in over the entrance so the first thing the eye registers is a soft
        // materialisation at the click point.
        var inT = Math.Clamp(elapsed / EntranceMs, 0.0, 1.0);
        return (byte)(255 * (1 - Math.Pow(1 - inT, 3)));
    }

    private void ShowCard(double flightMs)
    {
        // force handle creation first: the layered surface stays invisible until the
        // first UpdateLayeredWindow call, so nothing can flash
        _ = Handle;
        // park the (still invisible) window on the anchor's monitor BEFORE reading DPI —
        // GetDpiForWindow answers for wherever the window currently sits, which at
        // default position is the primary monitor, wrong on mixed-DPI setups
        NativeMethods.SetWindowPos(Handle, IntPtr.Zero,
            (int)_anchor.X, (int)_anchor.Y, 0, 0,
            0x0001 /*SWP_NOSIZE*/ | 0x0004 /*SWP_NOZORDER*/ | NativeMethods.SWP_NOACTIVATE);
        var dpi = NativeMethods.GetDpiForWindow(Handle);
        _dpiScale = dpi > 0 ? dpi / 96.0 : 1.0;
        _px = Math.Max(16, (int)Math.Round(SplashCardRenderer.DesignSize * _dpiScale));

        // The card exists only to cover the window's unpainted first frames. The flying
        // copy starts centred on this very point, so once it is big enough to be the thing
        // you are looking at, the card is debris. Hand over early and quickly.
        _autoDissolveAtMs = (long)Math.Max(EntranceMs, flightMs * 0.15);
        _dissolveMs = (int)Math.Clamp(flightMs * 0.35, 90, 130);

        Show();

        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        Tick();
    }

    private void Tick()
    {
        if (_closed) return;
        try
        {
            if (!_dissolving && _sw.Elapsed.TotalMilliseconds >= _autoDissolveAtMs) Dissolve();

            var scale = CurrentScale();
            RenderFrame(scale, CurrentAlpha());

            if (_dissolving && _sw.Elapsed.TotalMilliseconds - _dissolveStartMs >= _dissolveMs)
            {
                CloseCard();
            }
        }
        catch (Exception ex)
        {
            // a card must never take the watcher thread down
            Log.Debug($"splash card frame failed: {ex.Message}");
            CloseCard();
        }
    }

    private void CloseCard()
    {
        if (_closed) return;
        _closed = true;
        try
        {
            _timer.Stop();
            _timer.Dispose();
        }
        catch { /* already gone */ }
        Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        // the icon bitmap is shared through the cache and must outlive this card
        base.Dispose(disposing);
    }

    /// <summary>Paints one frame at the given scale and pushes it to the compositor.</summary>
    private void RenderFrame(double scale, byte alpha)
    {
        var size = Math.Max(8, (int)Math.Round(_px * scale));
        using var bmp = SplashCardRenderer.Render(size, (double)size / _px, _icon);

        var left = (int)Math.Round(_anchor.X) - size / 2;
        var top = (int)Math.Round(_anchor.Y) - size / 2;
        PushLayered(bmp, left, top, alpha);
    }

    private void PushLayered(Bitmap bmp, int left, int top, byte alpha)
    {
        var screenDc = NativeMethods.GetDC(IntPtr.Zero);
        var memDc = NativeMethods.CreateCompatibleDC(screenDc);
        var hBitmap = bmp.GetHbitmap(Color.FromArgb(0)); // 32bpp premultiplied ARGB
        var old = NativeMethods.SelectObject(memDc, hBitmap);
        try
        {
            var size = new NativeMethods.SIZE { cx = bmp.Width, cy = bmp.Height };
            var src = new NativeMethods.POINT { X = 0, Y = 0 };
            var dst = new NativeMethods.POINT { X = left, Y = top };
            var blend = new NativeMethods.BLENDFUNCTION
            {
                BlendOp = NativeMethods.AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = alpha,
                AlphaFormat = NativeMethods.AC_SRC_ALPHA,
            };

            if (!NativeMethods.UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0,
                    ref blend, NativeMethods.ULW_ALPHA))
            {
                throw new InvalidOperationException(
                    $"UpdateLayeredWindow failed (err={System.Runtime.InteropServices.Marshal.GetLastWin32Error()})");
            }
        }
        finally
        {
            NativeMethods.SelectObject(memDc, old);
            NativeMethods.DeleteObject(hBitmap);
            NativeMethods.DeleteDC(memDc);
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>Fade out and close (idempotent).</summary>
    public void Dissolve()
    {
        if (_closed || _dissolving) return;
        _dissolving = true;
        _dissolveStartMs = (long)_sw.Elapsed.TotalMilliseconds;
    }

    /// <summary>
    /// <c>Icon.ExtractAssociatedIcon</c> opens and parses the target's PE resources — real
    /// disk I/O. It used to run inline on the watcher thread while a window was waiting to
    /// fly, which is the single worst place in this program for a blocking read: on a cold
    /// or slow volume the launch animation simply starts late, and "sometimes it just
    /// doesn't animate" was the visible symptom.
    ///
    /// The executable path is cheap to obtain, so it is resolved inline, the icon is taken
    /// from this cache when warm, and parsed in the background when it is not. A frame
    /// without the app icon is a far better outcome than a frame without the animation.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Bitmap?> IconCache = new();

    private static string? TryGetExecutablePath(IntPtr hwnd)
    {
        try
        {
            NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0) return null;
            var process = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (process == IntPtr.Zero) return null;
            try
            {
                var sb = new System.Text.StringBuilder(1024);
                var size = (uint)sb.Capacity;
                if (!NativeMethods.QueryFullProcessImageNameW(process, 0, sb, ref size)) return null;
                var path = sb.ToString();
                return path.Length > 0 && System.IO.File.Exists(path) ? path : null;
            }
            finally
            {
                NativeMethods.CloseHandle(process);
            }
        }
        catch
        {
            return null;
        }
    }

    private static void LoadIconIntoCache(string exePath)
    {
        try
        {
            if (IconCache.Count > 512) IconCache.Clear();
            Icon? icon = Icon.ExtractAssociatedIcon(exePath);
            if (icon == null)
            {
                IconCache[exePath] = null;
                return;
            }
            using (icon)
            {
                using var raw = icon.ToBitmap();
                var bmp = new Bitmap(128, 128, PixelFormat.Format32bppArgb);
                using var g = Graphics.FromImage(bmp);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                g.DrawImage(raw, new Rectangle(0, 0, 128, 128));
                IconCache[exePath] = bmp;
            }
        }
        catch
        {
            IconCache[exePath] = null;
        }
    }

    /// <summary>Never blocks: returns whatever the cache has, kicks off a load otherwise.</summary>
    private static Bitmap? ResolveIcon(IntPtr hwnd)
    {
        var exePath = TryGetExecutablePath(hwnd);
        if (exePath == null) return null;
        if (IconCache.TryGetValue(exePath, out var cached)) return cached;

        IconCache[exePath] = null; // claim the slot so we only parse once
        _ = Task.Run(() => LoadIconIntoCache(exePath));
        return null;
    }

    /// <summary>
    /// Builds and shows a card for a launching window on the card host thread. The card
    /// dissolves itself early in the flight (15%, min one entrance) so the copy's
    /// landing takes over; <see cref="SplashHandle.Dissolve"/> ends it early. Returns
    /// immediately — the caller (the watcher thread) must never wait for a form.
    /// </summary>
    public static SplashHandle? TryCreate(DPoint anchor, IntPtr hwnd, double flightMs)
    {
        var handle = new SplashHandle();
        SplashCardHost.Run(() =>
        {
            try
            {
                var card = new SplashCard(ResolveIcon(hwnd), anchor);
                card.ShowCard(flightMs);
                handle.Attach(card);
            }
            catch (Exception ex)
            {
                Log.Debug($"splash card failed: {ex.Message}");
                handle.Attach(null);
            }
        });
        return handle;
    }
}
