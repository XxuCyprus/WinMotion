using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace WinMotionDemo;

/// <summary>
/// The window behind WinMotion's "体验动画" button.
///
/// It must be a separate PROCESS: a window has an open animation exactly once, and
/// single-instance apps (Notepad, browsers) would just merge into a tab. But a fresh
/// process per click also means twenty clicks leave twenty windows on screen — the
/// pile-up the settings page is responsible for. So the settings page closes the
/// previous demo before launching this one (see SettingsForm.TestAnimation), and this
/// program additionally refuses to run twice on its own (see the mutex below).
///
/// The window prints the settings that produced it. That is the point of a demo: the
/// user drags a slider, clicks 体验动画, and the window itself says which curve and
/// duration are on screen — instead of "it looks the same?".
/// </summary>
internal static class Program
{
    private const string InstanceMutexName = @"Local\WinMotion.Demo.SingleInstance";

    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        var showDelayMs = 250;
        var resizeAfterMs = 0;
        var minimizeAfterMs = 0;
        var coldStartMs = 0;
        var solid = Color.Empty;

        foreach (var a in args)
        {
            // --show-delay=<ms>: keep the window created but invisible for that long, the
            // way a real app behaves while it loads (Steam, WPS, Photoshop). Used to verify
            // that WinMotion keeps its dim on a never-shown window instead of releasing it
            // at the 1.5s leak threshold — the "big apps get no animation" bug.
            if (a.StartsWith("--show-delay=", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(a["--show-delay=".Length..], out var ms))
                showDelayMs = Math.Clamp(ms, 0, 60_000);
            // --resize-after=<ms>: apps finalise their bounds shortly after showing
            // (browsers restore their geometry, editors finish layout). Reproduces the
            // "window moved while the copy was landing" jump.
            if (a.StartsWith("--resize-after=", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(a["--resize-after=".Length..], out var rms))
                resizeAfterMs = Math.Clamp(rms, 0, 60_000);
            // --minimize-after=<ms>: minimize DURING the open flight — the interruption
            // case (double-click a taskbar icon and the copy must reverse, not restart).
            if (a.StartsWith("--minimize-after=", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(a["--minimize-after=".Length..], out var mms))
                minimizeAfterMs = Math.Clamp(mms, 0, 60_000);
            // --solid=RRGGBB: paint the whole client area one flat colour. Diagnostic
            // only: a capture probe can then tell "window", "copy" and "hole" apart by
            // colour alone (see scripts/fastprobe.ps1).
            if (a.StartsWith("--solid=", StringComparison.OrdinalIgnoreCase)
                && a.Length >= "--solid=".Length + 6
                && int.TryParse(a["--solid=".Length..], System.Globalization.NumberStyles.HexNumber,
                    null, out var rgb))
                solid = Color.FromArgb(255, (rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
            // --coldstart-borderless=<ms>: reproduce the shape a real app shows on a cold
            // start, and the only shape that ever proved fatal to a take-over. Measured on
            // PhotoCraft: at the SHOW the window was borderless,
            // covered the monitor and was NOT zoomed (raw -12,-12 2904x1824, bottom 1812 >
            // 1800), and ~150ms later it settled into its real maximized geometry — four
            // True/False flips in 158ms. A verdict read from that instant says "fullscreen"
            // and cancels a take-over that already succeeded: the user gets a blank desktop
            // and then a window, with no animation.
            //
            // The shape has to be applied AFTER CreateWindowEx and BEFORE ShowWindow, or
            // the window is rejected as a candidate before it is ever dimmed and the test
            // proves nothing. Style is written directly (not via FormBorderStyle) so the
            // handle is not recreated: a new hwnd would carry a fresh CREATE event and
            // reset exactly the record this exists to exercise.
            if (a.StartsWith("--coldstart-borderless=", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(a["--coldstart-borderless=".Length..], out var cms))
                coldStartMs = Math.Clamp(cms, 0, 60_000);
        }

        // Second launch: tell the first one to close and take its place. The settings page
        // already does this, but the demo is also a normal exe someone can double-click —
        // and twenty stacked copies is exactly what this window must never produce.
        using var mutex = new Mutex(true, InstanceMutexName, out var isFirst);
        if (!isFirst)
        {
            if (EventWaitHandle.TryOpenExisting(CloseEventName, out var ev))
            {
                using (ev) ev.Set();
            }
            // give the old instance a moment to get out of the way, then show anyway:
            // refusing to open would look like a broken button
            Thread.Sleep(450);
        }
        // Real applications spend 100-500ms between CreateWindowEx and ShowWindow
        // (loading config, fonts, session state). WinForms' Application.Run(form)
        // instead creates the window ALREADY VISIBLE inside CreateWindowEx — a shape
        // no external animator can win against, and not what this demo stands in
        // for. Create the handle first, then show it a beat later, mirroring a real
        // app's lifecycle so the demo exercises the same take-over path Explorer or
        // a browser window does.
        var form = new DemoWindow(solid);
        _ = form.Handle; // create now, still invisible
        form.FormClosed += (_, _) => Application.ExitThread();
        WatchForCloseRequest(form);

        var show = new System.Windows.Forms.Timer { Interval = showDelayMs };
        show.Tick += (_, _) =>
        {
            show.Stop();
            show.Dispose();
            if (form.IsDisposed) return; // externally closed before we ever showed it
            // The cold-start shape goes on BEFORE Show(): that is what a real app looks
            // like at the exact moment its SHOW event reaches a watcher, and therefore
            // the state any verdict has to survive.
            if (coldStartMs > 0) form.EnterColdStartShape();
            form.Show();

            if (coldStartMs > 0)
            {
                var settle = new System.Windows.Forms.Timer { Interval = coldStartMs };
                settle.Tick += (_, _) =>
                {
                    settle.Stop();
                    settle.Dispose();
                    if (!form.IsDisposed) form.SettleFromColdStartShape();
                };
                settle.Start();
            }

            if (resizeAfterMs > 0)
            {
                var resize = new System.Windows.Forms.Timer { Interval = resizeAfterMs };
                resize.Tick += (_, _) =>
                {
                    resize.Stop();
                    resize.Dispose();
                    if (!form.IsDisposed) form.Size = new Size(form.Width + 60, form.Height + 40);
                };
                resize.Start();
            }

            if (minimizeAfterMs > 0)
            {
                var min = new System.Windows.Forms.Timer { Interval = minimizeAfterMs };
                min.Tick += (_, _) =>
                {
                    min.Stop();
                    min.Dispose();
                    if (!form.IsDisposed) form.WindowState = FormWindowState.Minimized;
                };
                min.Start();
            }
        };
        show.Start();

        Application.Run();
    }

    private const string CloseEventName = @"Local\WinMotion.Demo.CloseRequest";

    /// <summary>A later launch asks us to step aside so it can play the animation.</summary>
    private static void WatchForCloseRequest(Form form)
    {
        // BeginInvoke onto the window's own thread, NOT ExitThread: ExitThread posts
        // WM_QUIT to the CALLING thread, and this watcher has no message loop — the
        // first copy simply stayed open (measured: two demo processes after two
        // launches, which is the pile-up the single-instance rule exists to prevent).
        var t = new Thread(() =>
        {
            try
            {
                using var ev = new EventWaitHandle(false, EventResetMode.AutoReset, CloseEventName);
                while (ev.WaitOne())
                {
                    try
                    {
                        if (form.IsDisposed) return;
                        form.BeginInvoke(new Action(() =>
                        {
                            if (!form.IsDisposed) form.Close();
                        }));
                    }
                    catch (ObjectDisposedException) { return; }
                    catch (InvalidOperationException) { return; }
                }
            }
            catch { /* the only failure mode is "we are already gone" */ }
        })
        { IsBackground = true, Name = "WinMotionDemo-CloseWatcher" };
        t.Start();
    }
}

internal sealed class DemoWindow : Form
{
    private readonly Color _solid;
    private readonly string _summary;

    // One scale for geometry AND type. A window sized in raw pixels with fonts scaled
    // by DPI (or the reverse) is how the first version ended up with 2× text in a 1×
    // box: every line clipped with an ellipsis and the summary card over the body.
    private float S => DeviceDpi / 96f;
    private int Si(float v) => (int)Math.Round(v * S);

    private const int HeaderH = 104;

    public DemoWindow(Color solid)
    {
        _solid = solid;
        _summary = ReadSettingsSummary();

        Text = "WinMotion 体验窗口";
        _ = Handle; // DeviceDpi is 96 until the handle exists
        ClientSize = new Size(Si(660), Si(430));
        MinimumSize = new Size(Si(520), Si(360));
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.White;
        DoubleBuffered = true;
        Font = new Font("Microsoft YaHei UI", 9f);

        // place the window near the launch origin so the flight is short and obvious
        var vsX = GetSystemMetrics(76); // SM_XVIRTUALSCREEN (monitors left of/above primary have negative origins)
        var vsY = GetSystemMetrics(77);
        var vsW = GetSystemMetrics(78);
        var vsH = GetSystemMetrics(79);
        Location = new Point(
            vsX + Math.Clamp(vsW / 2 - Si(330), Si(60), Math.Max(Si(60), vsW - Si(720))),
            vsY + Math.Clamp(vsH / 2 - Si(215), Si(60), Math.Max(Si(60), vsH - Si(540))));
    }

    /// <summary>
    /// What the engine will actually do on the next open — read from the same config
    /// WinMotion loaded. Printing it turns the demo from "a window appeared" into
    /// "the curve you picked is the curve on screen".
    /// </summary>
    private static string ReadSettingsSummary()
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WinMotion", "config.json");
            if (!File.Exists(path)) return "尚未保存任何设置";
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var r = doc.RootElement;

            string Str(string k, string d) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? d : d;
            double Num(string k, double d) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number
                ? v.GetDouble() : d;

            var curve = Str("OpenCurve", "OutQuint") switch
            {
                "OutQuint" => "平滑减速",
                "OutCubic" => "柔和减速",
                "OutExpo" => "急速减速",
                "InOutCubic" => "两端减速",
                "InOutQuart" => "缓冲停止",
                "Spring" => "弹簧回弹",
                "OutBack" => "轻微过冲",
                "Linear" => "匀速",
                var other => other,
            };
            var ms = Num("OpenDurationMs", 340);
            var over = Num("Overshoot", 0) * 100;
            var op = Num("StartOpacity", 1) * 100;
            var elastic = curve is "弹簧回弹" or "轻微过冲";
            // "起始 N%" used to be printed here from a setting the animation no longer
            // reads: the seed is the real source rectangle, not a percentage. Showing a
            // dead number is worse than showing none.
            return $"{curve} · {ms / 1000.0:0.00} 秒 · 不透明度 {op:0}%"
                   + (elastic ? $" · 回弹 {over:0}%" : "");
        }
        catch
        {
            return "无法读取设置（不影响动画本身）";
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        if (!_solid.IsEmpty)
        {
            using var flat = new SolidBrush(_solid);
            g.FillRectangle(flat, ClientRectangle);
            return;
        }

        var w = ClientSize.Width;
        var h = ClientSize.Height;
        var headerH = Si(HeaderH);

        using (var header = new LinearGradientBrush(new Rectangle(0, 0, w, headerH),
                   Color.FromArgb(243, 237, 254), Color.FromArgb(226, 214, 250), 0f))
            g.FillRectangle(header, 0, 0, w, headerH);

        // the same quiet arcs the settings page uses, so the two windows read as one app
        using (var arc = new Pen(Color.FromArgb(90, 255, 255, 255), Si(2)))
        {
            g.DrawArc(arc, w - Si(150), -Si(80), Si(240), Si(250), 90, 90);
            g.DrawArc(arc, w - Si(108), -Si(58), Si(240), Si(250), 90, 90);
        }

        using (var dot = new SolidBrush(Color.FromArgb(124, 92, 224)))
            g.FillEllipse(dot, Si(30), Si(30), Si(10), Si(10));
        TextRenderer.DrawText(g, "WinMotion", Fp(20, FontStyle.Bold),
            new Rectangle(Si(48), Si(18), Si(400), Si(34)), Color.FromArgb(59, 42, 99),
            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, "这就是从你点击的地方长出来的那个窗口", Fp(12.5),
            new Rectangle(Si(48), Si(54), w - Si(90), Si(24)), Color.FromArgb(110, 97, 147),
            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);

        // the readout card is pinned to the bottom; the body lines are laid out around it
        var cardH = Si(74);
        var cardY = h - cardH - Si(24);

        // centre the three lines in the space above the card: pinned to the header they
        // left a dead band in the middle of the window
        var y = headerH + Math.Max(Si(18), (cardY - headerH - Si(30) * 3) / 2);
        var lh = Si(30);
        var body = Fp(12.6);
        var ink = Color.FromArgb(58, 52, 74);
        void Line(string s)
        {
            TextRenderer.DrawText(g, s, body, new Rectangle(Si(30), y, w - Si(60), lh), ink,
                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            y += lh;
        }

        Line("· 每次「体验动画」都会关掉上一个窗口，再打开一个新的。");
        Line("· 试着最小化它：应该收回它自己的任务栏图标，而不是别处。");
        Line("· 改完时长或曲线再点一次，对比同一个窗口的两种出场。");

        // the settings readout — the honest answer to "did my change do anything?"
        using (var card = RoundedPath(new RectangleF(Si(26), cardY, w - Si(52), cardH), Si(12)))
        {
            using (var fill = new SolidBrush(Color.FromArgb(247, 244, 252))) g.FillPath(fill, card);
            using var pen = new Pen(Color.FromArgb(234, 227, 247));
            g.DrawPath(pen, card);
        }
        TextRenderer.DrawText(g, "本次动画实际用的参数", Fp(10.6),
            new Rectangle(Si(42), cardY + Si(11), w - Si(84), Si(18)), Color.FromArgb(148, 140, 170),
            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, _summary, Fp(12.4, FontStyle.Bold),
            new Rectangle(Si(42), cardY + Si(32), w - Si(84), Si(24)), Color.FromArgb(106, 70, 208),
            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);

        using (var line = new Pen(Color.FromArgb(236, 230, 247)))
            g.DrawLine(line, 0, headerH, w, headerH);
    }

    /// <summary>Pixel-unit font, so type and geometry scale together.</summary>
    private Font Fp(double designPx, FontStyle st = FontStyle.Regular)
        => new("Microsoft YaHei UI", (float)(designPx * S), st, GraphicsUnit.Pixel);

    private static GraphicsPath RoundedPath(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        var d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    // ---- cold-start shape (diagnostic only, see --coldstart-borderless) ------------
    // Two direct style/size writes, deliberately not FormBorderStyle: that property
    // recreates the handle, and a new hwnd means a new CREATE event, a new record and
    // a fresh dim — the opposite of the state under test.
    private const int GWL_STYLE = -16;
    private const long WS_CAPTION = 0x00C00000;
    private const long WS_THICKFRAME = 0x00040000;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;

    /// <summary>
    /// Borderless, covering the monitor, and NOT zoomed: the transient shape an app
    /// passes through while it settles its bounds. Applied while the window is still
    /// invisible, so this cannot flash anything — it only makes the SHOW event arrive
    /// looking like a full-screen app.
    /// </summary>
    internal void EnterColdStartShape()
    {
        var vs = SystemInformation.VirtualScreen;
        var style = GetWindowLongPtr(Handle, GWL_STYLE).ToInt64();
        style &= ~(WS_CAPTION | WS_THICKFRAME);
        SetWindowLongPtr(Handle, GWL_STYLE, new IntPtr(style));
        SetWindowPos(Handle, IntPtr.Zero, vs.X - 12, vs.Y - 12, vs.Width + 24, vs.Height + 24,
            SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    }

    /// <summary>The geometry the app actually wanted: framed, and maximized.</summary>
    internal void SettleFromColdStartShape()
    {
        var style = GetWindowLongPtr(Handle, GWL_STYLE).ToInt64();
        style |= WS_CAPTION | WS_THICKFRAME;
        SetWindowLongPtr(Handle, GWL_STYLE, new IntPtr(style));
        WindowState = FormWindowState.Maximized;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
}
