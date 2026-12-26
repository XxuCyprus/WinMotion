using System.Drawing.Drawing2D;

namespace WinMotion;

/// <summary>
/// Settings, single-canvas edition: one custom-painted surface, one coordinate system
/// (design units × one DPI factor), one hit-test pass. No WinForms layout engine, no
/// nested AutoSize — the classic pixel-perfect Win32 page.
///
/// Structure: a sidebar for navigation, a content pane per tab, a live preview that is
/// always on screen next to the controls it visualises, and a "currently in effect"
/// readout that prints the numbers the engine will actually use. That readout exists
/// because the previous page let a user drag five sliders and still have no way to tell
/// whether anything reached the animation.
///
/// Geometry rule: every interactive rectangle is assigned exactly once, in
/// <see cref="Relayout"/>, and painting only reads those rectangles. The old version
/// recomputed chip rows in three places (draw, hit-test, height) and disagreed with
/// itself when a label changed width; that class of bug is now structurally impossible.
/// </summary>
internal sealed class SettingsForm : Form
{
    private readonly AppSettings _settings;
    private readonly MotionOrchestrator _orchestrator;
    private readonly Point _origin;
    private long _demoOpenedAt;

    // ---------------------------------------------------------------- scale / fonts
    private float S => DeviceDpi / 96f;
    private int Si(float v) => (int)Math.Round(v * S);

    private readonly Dictionary<(double, FontStyle, int), Font> _fonts = new();
    /// <summary>Pixel-unit font: exactly designPx*S tall at every DPI. Point-unit fonts
    /// render taller than the row geometry on 200% screens and stacked text on controls.</summary>
    private Font Fp(double designPx, FontStyle st = FontStyle.Regular)
    {
        var k = (designPx, st, DeviceDpi);
        lock (_fonts)
        {
            if (!_fonts.TryGetValue(k, out var f))
            {
                f = new Font(Ui.FontName, (float)(designPx * S), st, GraphicsUnit.Pixel);
                _fonts[k] = f;
            }
            return f;
        }
    }

    private const TextFormatFlags TF = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
    private const TextFormatFlags TL = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TF;
    private const TextFormatFlags TR = TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TF;
    private const TextFormatFlags TC = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TF;
    private const TextFormatFlags TLE = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TF | TextFormatFlags.EndEllipsis;

    private void Txt(Graphics g, string s, double px, Color c, Rectangle r, TextFormatFlags f = TL)
        => TextRenderer.DrawText(g, s, Fp(px), r, c, f);

    private void TxtB(Graphics g, string s, double px, Color c, Rectangle r, TextFormatFlags f = TL)
        => TextRenderer.DrawText(g, s, Fp(px, FontStyle.Bold), r, c, f);

    // ---------------------------------------------------------------- design metrics
    // Vertical budget is NOT free: on the target machine (2880×1800 @200%) the window
    // is clamped to the work area, which leaves ~606 design px of viewport for an open
    // card that already needs 590. Growing CardPad / SliderRowH / HeaderH by a few
    // units is enough to produce a scrollbar on a page that fits today, so the airiness
    // in this page comes from width (sidebar, padding) and type, not from row heights.
    private const int HeaderH = 92;
    private const int FooterH = 80;
    private const int SidebarW = 234;
    private const int ContentPad = 26;
    private const int CardPad = 22;
    private const int CardGap = 20;

    private int SliderRowH => Si(52);

    // ---------------------------------------------------------------- state
    private readonly System.Windows.Forms.Timer _save = new() { Interval = 400 };
    private readonly System.Windows.Forms.Timer _play = new() { Interval = 8 };
    private bool _loading;
    private bool _autoRun;
    private bool _card;

    private int _tab;                    // 0 open, 1 minimize, 2 general
    private int _durOpen = 480, _durMin = 320, _overshoot, _opacity = 100;
    private int _curve;
    private int _minMode, _fallback;

    private Point _mouse = new(-9999, -9999);
    private int _dragSlider = -1;
    private int _scroll;
    private long _playT0;
    private double _playT;
    private PointF[]? _graphPts;
    private GraphicsPath? _graphArea;
    private string _graphKey = "";

    // ---------------------------------------------------------------- geometry (all physical px)
    private Rectangle _header, _footer, _sidebar, _viewport;
    private readonly Rectangle[] _navItems = new Rectangle[3];

    private Rectangle _cardOpen, _cardPreview, _cardSummary, _cardMin, _cardGen;
    private Rectangle _cardMinInfo, _cardAbout, _btnLogs;
    private Rectangle _quickMac, _quickIos;
    private Rectangle[] _chips = Array.Empty<Rectangle>();
    private Rectangle _openDesc;
    private int _openQuickLabelY, _openCurveLabelY, _openDividerY, _openFeelLabelY;
    private Rectangle _graph, _strip, _replayBtn;
    private Rectangle _segMin, _segFallback;
    private Rectangle _rowEnabled, _btnEnabled, _rowAuto, _rowCard, _btnAuto, _btnCard;
    private Rectangle _resetBtn, _resetRow;
    private int _genFallbackLabelY, _genDividerY;
    private Rectangle _btnPlay, _btnClose;
    private int _contentH;

    private sealed class SliderDef
    {
        public required string Label;
        public required string Hint;
        public required int Min, Max;
        public required Func<int> Get;
        public required Action<int> Set;
        public required Func<string> Fmt;
        public Func<bool>? Disabled;
        public Rectangle Row, Track;
    }

    private readonly List<SliderDef> _sliders;

    public SettingsForm(AppSettings settings, MotionOrchestrator orchestrator, Point origin, int initialTab = -1)
    {
        _settings = settings;
        _orchestrator = orchestrator;
        _origin = origin;

        Text = "WinMotion 设置";
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.None; // we own every pixel
        DoubleBuffered = true;
        KeyPreview = true;
        _ = Handle; // DeviceDpi is 96 until the handle exists
        SizeWindowToFitScreen();
        BackColor = Ui.Canvas;
        Font = Fp(14.0);
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        // The page opens with the app's own animation, and that means it must be
        // ALREADY invisible when ShowWindow runs: dimming it after it appeared is the
        // "白一下再飞" flash this project refuses to ship. Hiding it here (before the
        // first composition) is the same trick the create-time dim uses for other
        // apps — but in-process and synchronous, so there is no lane latency at all.
        // The ledger entry made by HideCore is what the landing hand-over restores.
        if (_settings.Enabled)
        {
            try { WindowDimmer.HideCore(Handle, allowVisible: true); }
            catch (Exception ex) { Log.Debug($"settings pre-hide failed: {ex.Message}"); }
        }

        _sliders = new List<SliderDef>
        {
            new()
            {
                Label = "动画时长", Hint = "越短越干脆、越长越稳；默认 0.48 秒，与 macOS 预设一致。范围 0.15–0.90 秒。",
                Min = 150, Max = 900,
                Get = () => _durOpen,
                Set = v => { _durOpen = v; Touched(); _settings.OpenDurationMs = v; },
                Fmt = () => Sec(_durOpen),
            },
            new()
            {
                Label = "回弹强度", Hint = "只有「弹簧」和「轻微过冲」使用它；弹簧在 0% 时为临界阻尼，大于 0% 才出现回弹。",
                Min = 0, Max = 35,
                Get = () => _overshoot,
                Set = v => { _overshoot = v; Touched(); _settings.Overshoot = v / 100.0; },
                Fmt = () => _overshoot + " %",
                Disabled = () => !AppSettings.IsElastic(_settings.OpenCurveKind),
            },
            new()
            {
                Label = "飞行不透明度", Hint = "副本离开图标时的不透明度，飞行中变为 100%。",
                Min = 30, Max = 100,
                Get = () => _opacity,
                Set = v => { _opacity = v; Touched(); _settings.StartOpacity = v / 100.0; },
                Fmt = () => _opacity + " %",
            },
            new()
            {
                Label = "最小化 / 还原时长", Hint = "只在 WinMotion 模式下生效；官方模式下由系统决定。最小化与还原共用这一时长，范围 0.15–0.90 秒。",
                Min = 150, Max = 900,
                Get = () => _durMin,
                Set = v =>
                {
                    _durMin = v; Touched();
                    _settings.MinimizeDurationMs = v;
                },
                Fmt = () => Sec(_durMin),
                Disabled = () => _minMode == 0,
            },
        };


        _save.Tick += (_, _) => { _save.Stop(); _settings.Save(); };
        _play.Tick += (_, _) =>
        {
            _playT = Math.Clamp((Environment.TickCount64 - _playT0) / (double)Math.Max(80, _durOpen), 0, 1.25);
            if (_playT >= 1.25) _play.Stop();
            // ONLY the preview card. Invalidate() repainted the header, the sidebar, both
            // other cards and every label on them 60 times a second — on a 120Hz panel
            // that is both a wasted half of the frame budget and the reason the preview
            // stuttered: the paint could not fit in a frame, so the animation advanced
            // two frames at a time.
            if (!_cardPreview.IsEmpty) Invalidate(Rectangle.Round(_cardPreview));
            else Invalidate();
        };

        LoadFromSettings();

        // Deep link tab: `--settings --settings-tab=1` is resolved by Program/TrayHost
        // (including for an ALREADY-RUNNING instance) and passed in here — the running
        // process's own command line says nothing about a later request.
        if (initialTab is >= 0 and <= 2) _tab = initialTab;

        Relayout();
    }

    /// <summary>Switches the visible page (0 open / 1 minimize / 2 general) and resets
    /// the scroll position. Safe to call on an already-open, already-visible form.</summary>
    public void SelectTab(int tab)
    {
        if (tab is < 0 or > 2) return;
        SetTab(tab);
    }

    /// <summary>
    /// Design size 1200×880, but a fixed size is wrong on a small high-DPI screen: the
    /// window must fit the work area and stay centred on the size it actually got.
    ///
    /// The budget is the WORK AREA minus the NON-CLIENT area, not minus a guessed margin:
    /// clamping ClientSize alone left the window ~120px taller than the desktop (title bar
    /// + resize border are outside ClientSize), so the bottom card row hung off-screen and
    /// the page looked clipped no matter how tall the content was.
    /// </summary>
    private void SizeWindowToFitScreen()
    {
        var wa = Screen.FromHandle(Handle).WorkingArea;
        var limitW = wa.Width - Si(8);
        var limitH = wa.Height - Si(8);

        ClientSize = new Size(Math.Min(Si(1200), limitW), Math.Min(Si(880), limitH));

        // Measure the REAL overflow instead of predicting the non-client area:
        // SizeFromClientSize and (Height - ClientSize.Height) both report 0 before the
        // window's frame exists, which is how the "fit to screen" version still ended up
        // 160px taller than the desktop. Setting ClientSize updates Height synchronously,
        // so two or three passes converge on a window that genuinely fits.
        for (var i = 0; i < 4; i++)
        {
            var overW = Width - limitW;
            var overH = Height - limitH;
            if (overW <= 0 && overH <= 0) break;
            ClientSize = new Size(
                Math.Max(Si(560), ClientSize.Width - Math.Max(0, overW)),
                Math.Max(Si(400), ClientSize.Height - Math.Max(0, overH)));
        }

        MinimumSize = new Size(Math.Min(Si(900), Width), Math.Min(Si(560), Height));
        Location = new Point(
            wa.X + Math.Max(0, (wa.Width - Width) / 2),
            wa.Y + Math.Max(0, (wa.Height - Height) / 2));
        Log.Debug($"settings window: work={wa.Width}x{wa.Height} limit={limitW}x{limitH} "
                 + $"client={ClientSize.Width}x{ClientSize.Height} window={Width}x{Height} at {Location.X},{Location.Y} "
                 + $"dpi={DeviceDpi}");
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        SizeWindowToFitScreen();
        Relayout();
        Replay();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Log.Debug($"settings onshown: state={WindowState} iconic={NativeMethods.IsIconic(Handle)} vis={NativeMethods.IsWindowVisible(Handle)}");
        // fly in from the tray icon. Failure (a thumbnail DWM refuses, animations
        // disabled mid-show) must never leave the page invisible — it was pre-hidden
        // in the constructor, so the fallback is to hand it back right now.
        if (_settings.Enabled && !_orchestrator.AnimateOwnWindow(Handle, new DPoint(_origin.X, _origin.Y)))
            WindowDimmer.RestoreAsync(Handle);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _save.Stop();
        _settings.Save();
        base.OnFormClosing(e);
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        // Autostart is external OS state: the tray menu or Task Manager may have changed
        // it while the page sat open, and the animation toggle can have been flipped from
        // the tray too. Always repaint on activation — Invalidate() is cheap and removes
        // any chance of the page showing a stale toggle.
        _autoRun = Autostart.IsEnabled();
        Invalidate();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape) { Close(); return true; }
        if (keyData == (Keys.Control | Keys.D1)) { SetTab(0); return true; }
        if (keyData == (Keys.Control | Keys.D2)) { SetTab(1); return true; }
        if (keyData == (Keys.Control | Keys.D3)) { SetTab(2); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void SetTab(int i)
    {
        if (_tab == i) return;
        _tab = i;
        _scroll = 0;
        Relayout();
        Invalidate();
    }

    // ================================================================ layout
    private List<Point> ChipOffsets(int bodyW)
    {
        var n = AppSettings.CurveOptions.Length;
        var gap = Si(10);
        var widths = new int[n];
        for (var i = 0; i < n; i++) widths[i] = ChipW(AppSettings.CurveOptions[i].Label);

        // One row if it fits.
        var total = gap * (n - 1);
        for (var i = 0; i < n; i++) total += widths[i];
        if (total <= bodyW)
        {
            var one = new List<Point>(n);
            var x1 = 0;
            for (var i = 0; i < n; i++) { one.Add(new Point(x1, 0)); x1 += widths[i] + gap; }
            return one;
        }

        // Otherwise split into two BALANCED rows. Greedy fill leaves the last row with a
        // single stray chip (6 + 1 at 1920 logical width), which reads as a layout bug.
        var split = -1;
        var best = int.MaxValue;
        for (var k = 1; k < n; k++)
        {
            var w1 = gap * (k - 1);
            for (var i = 0; i < k; i++) w1 += widths[i];
            var w2 = gap * (n - k - 1);
            for (var i = k; i < n; i++) w2 += widths[i];
            if (w1 > bodyW || w2 > bodyW) continue;
            var diff = Math.Abs(w1 - w2);
            if (diff < best) { best = diff; split = k; }
        }

        var list = new List<Point>(n);
        if (split < 0)
        {
            // Too narrow even for balanced rows: fall back to greedy.
            var gx = 0; var row = 0;
            for (var i = 0; i < n; i++)
            {
                if (gx > 0 && gx + widths[i] > bodyW) { row++; gx = 0; }
                list.Add(new Point(gx, row));
                gx += widths[i] + gap;
            }
            return list;
        }

        var cx = 0;
        for (var i = 0; i < n; i++)
        {
            if (i == split) cx = 0;
            list.Add(new Point(cx, i < split ? 0 : 1));
            cx += widths[i] + gap;
        }
        return list;
    }

    private int ChipBlockH(List<Point> offs) => Si(34) + offs.Max(p => p.Y) * Si(40);

    private int ChipW(string label)
        => TextRenderer.MeasureText(label, Fp(13.2), Size.Empty, TF).Width + Si(38);

    private void Relayout()
    {
        if (_sliders is null) return; // ctor resize fires before the controls exist
        var W = ClientSize.Width;
        var H = ClientSize.Height;
        if (W <= 0 || H <= 0) return;

        _header = new Rectangle(0, 0, W, Si(HeaderH));
        _footer = new Rectangle(0, H - Si(FooterH), W, Si(FooterH));
        _sidebar = new Rectangle(0, _header.Bottom, Si(SidebarW), Math.Max(0, _footer.Top - _header.Bottom));

        for (var i = 0; i < 3; i++)
            _navItems[i] = new Rectangle(Si(16), _sidebar.Y + Si(22) + i * Si(52), _sidebar.Width - Si(32), Si(44));

        _btnPlay = new Rectangle(Si(24), _footer.Y + Si(18), Si(208), Si(48));
        _btnClose = new Rectangle(W - Si(24) - Si(128), _footer.Y + Si(18), Si(128), Si(48));

        var cx = _sidebar.Right + Si(ContentPad);
        var cw = Math.Max(Si(420), W - cx - Si(ContentPad));
        var cy = _header.Bottom + Si(20);
        _viewport = new Rectangle(cx, cy, cw, Math.Max(Si(240), _footer.Top - cy - Si(10)));

        // reset every interactive rect — a stale rect from the previous tab would keep
        // receiving clicks on a page that no longer draws anything there
        _cardOpen = _cardPreview = _cardSummary = _cardMin = _cardGen = Rectangle.Empty;
        _cardMinInfo = _cardAbout = _btnLogs = Rectangle.Empty;
        _quickMac = _quickIos = Rectangle.Empty;
        _chips = Array.Empty<Rectangle>();
        _openDesc = Rectangle.Empty;
        _graph = _strip = _replayBtn = Rectangle.Empty;
        _segMin = _segFallback = Rectangle.Empty;
        _rowEnabled = _btnEnabled = _rowAuto = _rowCard = _btnAuto = _btnCard = Rectangle.Empty;
        _resetBtn = _resetRow = Rectangle.Empty;
        foreach (var s in _sliders) { s.Row = Rectangle.Empty; s.Track = Rectangle.Empty; }

        switch (_tab)
        {
            case 0: LayoutOpenTab(cx, cy, cw); break;
            case 1: LayoutMinTab(cx, cy, cw); break;
            default: LayoutGeneralTab(cx, cy, cw); break;
        }
    }

    private void ClampScroll()
        => _scroll = Math.Clamp(_scroll, 0, Math.Max(0, _contentH - _viewport.Height + Si(8)));

    private void LayoutOpenTab(int x, int y, int w)
    {
        var split = w >= Si(840);
        var pw = Si(336);
        var ctlW = split ? w - pw - Si(20) : w;
        var bodyW = ctlW - Si(CardPad * 2);
        var offs = ChipOffsets(bodyW);

        var openH = Si(CardPad) + Si(30) + Si(22) + Si(8)
                    + Si(18) + Si(4) + Si(50) + Si(12)
                    + Si(18) + Si(4) + ChipBlockH(offs) + Si(8)
                    + Si(28) + Si(10) + SliderRowH + Si(14)
                    + Si(14) + Si(24) + SliderRowH * 2 + Si(CardPad);
        var previewH = PreviewCardHeight();
        var summaryH = SummaryCardHeight();

        // NO extra bottom padding here: it would make _contentH exceed the viewport by
        // exactly that much and the scrollbar would appear on a page that already fits
        // (a full-height thumb with 20px of travel is a lie about the content).
        _contentH = split
            ? Math.Max(openH, previewH + CardGap + summaryH)
            : openH + CardGap + previewH + CardGap + summaryH;
        ClampScroll();

        var y0 = y - _scroll;
        _cardOpen = new Rectangle(x, y0, ctlW, openH);
        LayoutOpenCardBody(offs);

        if (split)
        {
            _cardPreview = new Rectangle(x + ctlW + Si(20), y0, pw, previewH);
            _cardSummary = new Rectangle(_cardPreview.X, _cardPreview.Bottom + CardGap, pw, summaryH);
        }
        else
        {
            _cardPreview = new Rectangle(x, _cardOpen.Bottom + CardGap, w, previewH);
            _cardSummary = new Rectangle(x, _cardPreview.Bottom + CardGap, w, summaryH);
        }
        LayoutPreviewBody();
        LayoutSummaryBody();
    }

    private void LayoutOpenCardBody(List<Point> offs)
    {
        var bodyX = _cardOpen.X + Si(CardPad);
        var bodyW = _cardOpen.Width - Si(CardPad * 2);
        var cy = _cardOpen.Y + Si(CardPad) + Si(30) + Si(22) + Si(8);

        _openQuickLabelY = cy;
        cy += Si(18) + Si(4);

        var gap = Si(12);
        var qw = (bodyW - gap) / 2;
        _quickMac = new Rectangle(bodyX, cy, qw, Si(50));
        _quickIos = new Rectangle(bodyX + qw + gap, cy, qw, Si(50));
        cy += Si(50) + Si(12);

        _openCurveLabelY = cy;
        cy += Si(18) + Si(4);

        _chips = new Rectangle[offs.Count];
        for (var i = 0; i < offs.Count; i++)
            _chips[i] = new Rectangle(bodyX + offs[i].X, cy + offs[i].Y * Si(40),
                ChipW(AppSettings.CurveOptions[i].Label), Si(34));
        cy += ChipBlockH(offs) + Si(8);

        _openDesc = new Rectangle(bodyX, cy, bodyW, Si(28));
        cy += Si(28) + Si(10);

        PlaceSlider(_sliders[0], bodyX, cy, bodyW);
        cy += SliderRowH + Si(14);

        _openDividerY = cy;
        cy += Si(14);

        _openFeelLabelY = cy;
        cy += Si(24);
        for (var i = 1; i <= 2; i++)
        {
            PlaceSlider(_sliders[i], bodyX, cy, bodyW);
            cy += SliderRowH;
        }
    }

    private void PlaceSlider(SliderDef d, int x, int y, int w)
    {
        d.Row = new Rectangle(x, y, w, SliderRowH);
        // generous hit band around the 6px bar: a 6px target is a precision test, not a
        // control. Anywhere on the lower half of the row scrubs.
        d.Track = new Rectangle(x, y + Si(32), w, Si(22));
    }

    private int PreviewCardHeight() => Si(CardPad) + Si(30) + Si(8) + Si(160) + Si(10) + Si(72) + Si(6) + Si(20) + Si(CardPad);

    private int SummaryCardHeight() => Si(CardPad) + Si(30) + Si(5 * 26) + Si(CardPad) - Si(6);

    private void LayoutPreviewBody()
    {
        var bodyX = _cardPreview.X + Si(CardPad);
        var bodyW = _cardPreview.Width - Si(CardPad * 2);
        var cy = _cardPreview.Y + Si(CardPad) + Si(30) + Si(8);
        _graph = new Rectangle(bodyX, cy, bodyW, Si(160));
        cy += Si(160) + Si(10);
        _strip = new Rectangle(bodyX, cy, bodyW, Si(72));
        var bw = Si(76);
        _replayBtn = new Rectangle(_cardPreview.Right - Si(CardPad) - bw, _cardPreview.Y + Si(CardPad) + Si(2), bw, Si(24));
    }

    private void LayoutSummaryBody()
    {
        // rows are painted from the card rect directly; nothing interactive here
    }

    private void LayoutMinTab(int x, int y, int w)
    {
        var cw = Math.Min(w, Si(860));
        var bodyW = cw - Si(CardPad * 2);
        var h = Si(CardPad) + Si(30) + Si(22) + Si(8) + Si(44) + Si(10) + SliderRowH + Si(10) + Si(44) + Si(CardPad);
        var infoH = Si(CardPad) + Si(30) + Si(3 * 24) + Si(CardPad);
        _contentH = h + CardGap + infoH;
        ClampScroll();

        _cardMin = new Rectangle(x, y - _scroll, cw, h);
        _cardMinInfo = new Rectangle(x, _cardMin.Bottom + CardGap, cw, infoH);
        var bodyX = _cardMin.X + Si(CardPad);
        var cy = _cardMin.Y + Si(CardPad) + Si(30) + Si(22) + Si(8);
        _segMin = new Rectangle(bodyX, cy, bodyW, Si(44));
        cy += Si(44) + Si(10);
        PlaceSlider(_sliders[3], bodyX, cy, bodyW);
    }

    private void LayoutGeneralTab(int x, int y, int w)
    {
        var cw = Math.Min(w, Si(860));
        var bodyW = cw - Si(CardPad * 2);
        var h = Si(CardPad) + Si(30) + Si(22) + Si(8)
                + Si(50) + Si(8) + Si(50) + Si(8) + Si(50) + Si(16)
                + Si(18) + Si(4) + Si(44) + Si(18)
                + Si(1) + Si(18) + Si(50) + Si(CardPad);
        var aboutH = Si(CardPad) + Si(30) + Si(24) + Si(18) + Si(CardPad);
        _contentH = h + CardGap + aboutH;
        ClampScroll();

        _cardGen = new Rectangle(x, y - _scroll, cw, h);
        _cardAbout = new Rectangle(x, _cardGen.Bottom + CardGap, cw, aboutH);
        _btnLogs = new Rectangle(_cardAbout.Right - Si(CardPad) - Si(112),
            _cardAbout.Y + Si(CardPad) + Si(30), Si(112), Si(32));
        var bodyX = _cardGen.X + Si(CardPad);
        var cy = _cardGen.Y + Si(CardPad) + Si(30) + Si(22) + Si(8);

        // The enable switch lives here as well as in the tray menu. The tray menu was
        // previously the only way to turn animation back on, and its own comment claimed
        // both switches were on this page.
        _rowEnabled = new Rectangle(bodyX, cy, bodyW, Si(50));
        _btnEnabled = new Rectangle(bodyX + bodyW - Si(50), cy + Si(10), Si(50), Si(28));
        cy += Si(50) + Si(8);
        _rowAuto = new Rectangle(bodyX, cy, bodyW, Si(50));
        _btnAuto = new Rectangle(bodyX + bodyW - Si(50), cy + Si(10), Si(50), Si(28));
        cy += Si(50) + Si(8);
        _rowCard = new Rectangle(bodyX, cy, bodyW, Si(50));
        _btnCard = new Rectangle(bodyX + bodyW - Si(50), cy + Si(10), Si(50), Si(28));
        cy += Si(50) + Si(16);

        _genFallbackLabelY = cy;
        cy += Si(18) + Si(4);
        _segFallback = new Rectangle(bodyX, cy, bodyW, Si(44));
        cy += Si(44) + Si(18);

        _genDividerY = cy;
        cy += Si(18);
        _resetRow = new Rectangle(bodyX, cy, bodyW, Si(50));
        _resetBtn = new Rectangle(bodyX + bodyW - Si(104), cy + Si(5), Si(104), Si(40));
    }

    // ================================================================ painting
    protected override void OnPaintBackground(PaintEventArgs e) { }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var w = ClientSize.Width;
        var h = ClientSize.Height;

        using (var cb = new SolidBrush(Ui.Canvas)) g.FillRectangle(cb, 0, 0, w, h);

        g.SetClip(_viewport);
        switch (_tab)
        {
            case 0:
                PaintPreviewCard(g);
                PaintSummaryCard(g);
                PaintOpenCard(g);
                break;
            case 1:
                PaintMinCard(g);
                PaintMinInfoCard(g);
                break;
            default:
                PaintGeneralCard(g);
                PaintAboutCard(g);
                break;
        }
        g.ResetClip();

        // chrome last: TextRenderer is GDI and ignores the GDI+ clip above, so a card
        // scrolled under the band would otherwise draw its labels over it
        PaintHeader(g, w);
        PaintSidebar(g);
        PaintFooter(g, w);
        PaintScrollbar(g);
    }

    private static GraphicsPath R(RectangleF r, float rad)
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

    private void Card(Graphics g, Rectangle r, string title, string sub)
    {
        if (r.IsEmpty || r.Width <= 0) return;
        using (var p = R(new RectangleF(r.X + .5f, r.Y + .5f, r.Width - 1, r.Height - 1), Si(16)))
        {
            using (var b = new SolidBrush(Ui.Card)) g.FillPath(b, p);
            using var pen = new Pen(Ui.CardBorder);
            g.DrawPath(pen, p);
        }
        TxtB(g, title, 17.5, Ui.Ink, new Rectangle(r.X + Si(CardPad), r.Y + Si(CardPad), r.Width - Si(CardPad * 2), Si(30)));
        if (sub.Length > 0)
            Txt(g, sub, 12.6, Ui.InkMuted,
                new Rectangle(r.X + Si(CardPad), r.Y + Si(CardPad) + Si(28), r.Width - Si(CardPad * 2), Si(22)),
                TLE);
    }

    private void PaintHeader(Graphics g, int w)
    {
        var r = new Rectangle(0, 0, w, _header.Height);
        using (var b = new LinearGradientBrush(r, Ui.HeaderFrom, Ui.HeaderTo, 0f))
            g.FillRectangle(b, r);
        // two thin arcs as the only decoration — enough to read as "designed", not
        // enough to compete with the text
        using (var arc = new Pen(Color.FromArgb(70, 255, 255, 255), Si(2)))
        {
            g.DrawArc(arc, w - Si(210), -Si(96), Si(300), _header.Height * 2.3f, 90, 90);
            g.DrawArc(arc, w - Si(160), -Si(72), Si(300), _header.Height * 2.3f, 90, 90);
        }
        using (var line = new Pen(Ui.CardBorder)) g.DrawLine(line, 0, _header.Bottom - 1, w, _header.Bottom - 1);

        TxtB(g, "WinMotion", 26.0, Ui.HeaderInk, new Rectangle(Si(24), Si(16), Si(420), Si(38)));
        Txt(g, "窗口从你点击的地方长出来 —— 把这一件事做到极致", 13.0, Ui.HeaderSub,
            new Rectangle(Si(26), Si(54), Si(620), Si(24)));

        var vv = typeof(SettingsForm).Assembly.GetName().Version;
        var v = $"v{vv!.Major}.{vv.Minor}.{vv.Build}";
        var vs = TextRenderer.MeasureText(v, Fp(11.8));
        var chip = new RectangleF(w - vs.Width - Si(46), Si(22), vs.Width + Si(22), Si(26));
        using (var cp = R(chip, chip.Height / 2))
        using (var cb = new SolidBrush(Color.FromArgb(150, 255, 255, 255))) g.FillPath(cb, cp);
        Txt(g, v, 11.8, Ui.AccentDeep, Rectangle.Round(chip), TC);
    }

    private void PaintSidebar(Graphics g)
    {
        using (var b = new SolidBrush(Ui.CanvasDeep)) g.FillRectangle(b, _sidebar);
        using (var line = new Pen(Ui.CardBorder)) g.DrawLine(line, _sidebar.Right - 1, _sidebar.Y, _sidebar.Right - 1, _sidebar.Bottom);

        var names = new[] { "打开动画", "最小化与还原", "常规" };
        for (var i = 0; i < 3; i++)
        {
            var r = _navItems[i];
            var sel = _tab == i;
            var hov = r.Contains(_mouse);
            if (sel)
            {
                using var p = R(new RectangleF(r.X + .5f, r.Y + .5f, r.Width - 1, r.Height - 1), Si(12));
                using (var b = new SolidBrush(Ui.Card)) g.FillPath(b, p);
                using var edge = new Pen(Ui.CardBorder);
                g.DrawPath(edge, p);
            }
            else if (hov)
            {
                using var p = R(new RectangleF(r.X + .5f, r.Y + .5f, r.Width - 1, r.Height - 1), Si(12));
                using var b = new SolidBrush(Color.FromArgb(120, 255, 255, 255));
                g.FillPath(b, p);
            }
            if (sel)
            {
                using var bar = new SolidBrush(Ui.Accent);
                using var bp = R(new RectangleF(r.X + Si(4), r.Y + Si(12), Si(3), r.Height - Si(24)), Si(2));
                g.FillPath(bar, bp);
            }
            using (var dot = new SolidBrush(sel ? Ui.Accent : Color.FromArgb(214, 205, 236)))
                g.FillEllipse(dot, r.X + Si(17), r.Y + r.Height / 2 - Si(3), Si(6), Si(6));
            if (sel)
                TxtB(g, names[i], 14.0, Ui.AccentDeep, new Rectangle(r.X + Si(34), r.Y, r.Width - Si(42), r.Height));
            else
                Txt(g, names[i], 14.0, Ui.InkSoft, new Rectangle(r.X + Si(34), r.Y, r.Width - Si(42), r.Height));
        }
        // The version lives in ONE place (the chip in the header). A second copy down
        // here was the "为什么页面上有两个版本号" report, and a settings page that shows
        // the same number twice looks like two different builds.
    }

    // ---- open tab -------------------------------------------------------------
    private void PaintOpenCard(Graphics g)
    {
        Card(g, _cardOpen, "打开窗口", "窗口从你点击的地方长出来；下面每一项都会立刻作用于下一次打开。");

        Txt(g, "快捷预设 · 只写入动画参数，其他设置一律不动", 11.6, Ui.InkMuted,
            new Rectangle(_cardOpen.X + Si(CardPad), _openQuickLabelY, _cardOpen.Width - Si(CardPad * 2), Si(18)));
        PaintQuickButton(g, _quickMac, "macOS（默认）", "480 ms · 弹簧（临界阻尼）");
        PaintQuickButton(g, _quickIos, "iOS", "480 ms · 弹簧 · 回弹 8%");

        Txt(g, "曲线", 11.6, Ui.InkMuted, new Rectangle(_cardOpen.X + Si(CardPad), _openCurveLabelY, Si(200), Si(18)));
        for (var i = 0; i < _chips.Length && i < AppSettings.CurveOptions.Length; i++)
        {
            var r = _chips[i];
            var sel = _curve == i;
            var hov = r.Contains(_mouse);
            using var p = R(new RectangleF(r.X + .5f, r.Y + .5f, r.Width - 1, r.Height - 1), r.Height / 2f);
            if (sel)
            {
                using var b = new SolidBrush(Ui.Accent);
                g.FillPath(b, p);
            }
            else
            {
                using (var b = new SolidBrush(hov ? Ui.CardHover : Ui.AccentSoft)) g.FillPath(b, p);
                using var pen = new Pen(hov ? Ui.Accent : Ui.AccentLine);
                g.DrawPath(pen, p);
            }
            Txt(g, AppSettings.CurveOptions[i].Label, 13.0, sel ? Color.White : Ui.InkSoft,
                Rectangle.Round(new RectangleF(r.X, r.Y, r.Width, r.Height)), TC);
        }

        Txt(g, AppSettings.DescribeCurve(_settings.OpenCurve), 12.4, Ui.InkSoft, _openDesc,
            TextFormatFlags.Left | TextFormatFlags.Top | TF | TextFormatFlags.WordBreak);

        PaintSlider(g, _sliders[0]);

        using (var line = new Pen(Ui.Divider)) g.DrawLine(line, _cardOpen.X + Si(CardPad), _openDividerY, _cardOpen.Right - Si(CardPad), _openDividerY);
        TxtB(g, "手感微调", 11.8, Ui.InkMuted, new Rectangle(_cardOpen.X + Si(CardPad), _openFeelLabelY - Si(2), Si(200), Si(18)));
        for (var i = 1; i <= 2; i++) PaintSlider(g, _sliders[i]);
    }

    private void PaintQuickButton(Graphics g, Rectangle r, string name, string desc)
    {
        if (r.IsEmpty) return;
        var hov = r.Contains(_mouse);
        using var p = R(new RectangleF(r.X + .5f, r.Y + .5f, r.Width - 1, r.Height - 1), Si(12));
        using (var b = new SolidBrush(hov ? Ui.AccentSoft : Ui.Card)) g.FillPath(b, p);
        using (var pen = new Pen(hov ? Ui.Accent : Ui.CardBorder, hov ? Si(1.6f) : 1f)) g.DrawPath(pen, p);

        TxtB(g, name, 14.2, hov ? Ui.AccentDeep : Ui.Ink, new Rectangle(r.X + Si(16), r.Y + Si(8), r.Width - Si(44), Si(20)));
        Txt(g, desc, 11.3, Ui.InkMuted, new Rectangle(r.X + Si(16), r.Y + Si(30), r.Width - Si(30), Si(16)), TLE);
        // a quiet "apply" affordance so the tile does not read as a radio option
        Txt(g, "›", 15.0, hov ? Ui.Accent : Ui.AccentLine,
            new Rectangle(r.Right - Si(26), r.Y, Si(18), r.Height), TC);
    }

    private void PaintPreviewCard(Graphics g)
    {
        Card(g, _cardPreview, "实时预览", "");
        if (_replayBtn.IsEmpty) return;
        var hov = _replayBtn.Contains(_mouse);
        using (var p = R(new RectangleF(_replayBtn.X + .5f, _replayBtn.Y + .5f, _replayBtn.Width - 1, _replayBtn.Height - 1), Si(8)))
        {
            using (var b = new SolidBrush(hov ? Ui.AccentSoft : Color.FromArgb(250, 247, 255))) g.FillPath(b, p);
            using (var pen = new Pen(hov ? Ui.Accent : Ui.AccentLine)) g.DrawPath(pen, p);
        }
        Txt(g, "▶ 重播", 11.6, hov ? Ui.AccentDeep : Ui.InkSoft, _replayBtn, TC);

        PaintGraph(g);
        PaintStrip(g);

        Txt(g, _play.Enabled
                ? $"正在播放 · 不透明度 {_opacity}%"
                : $"不透明度 {_opacity}% · 点「重播」看它怎么飞",
            11.2, Ui.InkMuted,
            new Rectangle(_cardPreview.X + Si(CardPad), _cardPreview.Bottom - Si(CardPad) - Si(18), _cardPreview.Width - Si(CardPad * 2), Si(18)), TLE);
    }

    private double CurveAt(double p)
    {
        // mirrors the engine: open flights use FadeInFraction=0, so the easing drives
        // the travel from p=0. (The old 6% local fade made the preview sit still while
        // the real copy had already moved.)
        var travel = Math.Clamp(p, 0, 1);
        return Easing.Evaluate(_settings.OpenCurveKind, Math.Clamp(travel, 0, 1), Math.Clamp(_overshoot / 100.0, 0, 0.35));
    }

    private double OpacityAt(double p)
    {
        var st = _opacity / 100.0;
        var o = st + (1 - st) * CurveAt(p);
        return Math.Clamp(o, 0, 1);
    }

    private void PaintGraph(Graphics g)
    {
        var r = _graph;
        using (var p = R(new RectangleF(r.X + .5f, r.Y + .5f, r.Width - 1, r.Height - 1), Si(12)))
        {
            using (var b = new SolidBrush(Color.FromArgb(250, 247, 255))) g.FillPath(b, p);
            using var pen = new Pen(Ui.Divider);
            g.DrawPath(pen, p);
        }

        var padL = Si(14);
        var padR = Si(14);
        var padT = Si(16);
        var padB = Si(18);
        var plotH = r.Height - padT - padB;

        var peak = 1.0;
        for (var i = 0; i <= 60; i++) peak = Math.Max(peak, CurveAt(i / 60.0));
        var yMax = peak * 1.10;

        float X(double t) => (float)(r.X + padL + t * (r.Width - padL - padR));
        float Y(double v) => (float)(r.Y + padT + plotH * (1 - v / yMax));

        using (var grid = new Pen(Color.FromArgb(243, 238, 251)))
            for (var i = 1; i <= 3; i++)
            {
                var gy = r.Y + padT + plotH * i / 4f;
                g.DrawLine(grid, r.X + padL, gy, r.Right - padR, gy);
            }

        using (var tgt = new Pen(Color.FromArgb(206, 195, 233)) { DashPattern = new[] { 4f, 4f } })
            g.DrawLine(tgt, r.X + padL, Y(1), r.Right - padR, Y(1));

        // The curve never changes while the preview plays — rebuilding 141 points, a
        // path and a gradient brush every frame was pure churn (and GC pressure, which
        // is what a "dropped frame" actually is most of the time).
        // The cache key must include the position, not just the size: the preview card
        // keeps a fixed width, so maximising the window moves it without changing its
        // dimensions — a size-only key reused the old path and drew the curve where the
        // card used to be.
        var gkey = $"{r.X},{r.Y},{r.Width}x{r.Height}|{_settings.OpenCurveKind}|{_overshoot}";
        if (_graphPts == null || _graphKey != gkey)
        {
            _graphKey = gkey;
            _graphPts = new PointF[141];
            for (var i = 0; i <= 140; i++)
            {
                var t = i / 140.0;
                _graphPts[i] = new PointF(X(t), Y(CurveAt(t)));
            }
            _graphArea?.Dispose();
            _graphArea = new GraphicsPath();
            _graphArea.AddLines(_graphPts);
            _graphArea.AddLine(_graphPts[^1].X, r.Bottom - padB, _graphPts[0].X, r.Bottom - padB);
            _graphArea.CloseFigure();
        }
        var pts = _graphPts!;
        // soft area under the curve: turns a line into a shape you can read at a glance
        using (var ab = new LinearGradientBrush(
                   new Rectangle(r.X, r.Y + padT, r.Width, plotH + 1),
                   Color.FromArgb(54, Ui.Accent), Color.FromArgb(0, Ui.Accent), 90f))
            g.FillPath(ab, _graphArea!);
        using (var cp = new Pen(Ui.Accent, Si(2.6f)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawCurve(cp, pts, 0.3f);

        if (!_play.Enabled) return;
        var tp = Math.Min(_playT, 1.0);
        var px = X(tp);
        var py = Y(CurveAt(tp));
        using (var guide = new Pen(Color.FromArgb(70, Ui.Accent)) { DashPattern = new[] { 3f, 3f } })
            g.DrawLine(guide, px, r.Y + padT, px, r.Bottom - padB);
        using (var hd = new SolidBrush(Ui.AccentDeep)) g.FillEllipse(hd, px - Si(5.5f), py - Si(5.5f), Si(11), Si(11));
        using (var ring = new Pen(Color.White, Si(2))) g.DrawEllipse(ring, px - Si(5.5f), py - Si(5.5f), Si(11), Si(11));
    }

    /// <summary>
    /// The mini-flight under the curve.
    ///
    /// It used to be five nested translucent rectangles — meant as "the copy at five
    /// points along the path", read by the user as "what on earth is that". It now
    /// shows the ONE thing the settings page is about: a small window leaving the
    /// click point and settling into a dashed landing frame. Same driving math as the
    /// engine (<see cref="CurveAt"/> / <see cref="OpacityAt"/>), so what you see is
    /// what the flight will do.
    /// </summary>
    private void PaintStrip(Graphics g)
    {
        var r = _strip;
        if (r.IsEmpty) return;

        // Fixed, not a preference: the real seed is the icon the user clicked (its own
        // rectangle), so the honest preview is an icon-sized copy. This used to read a
        // "start size" slider that the animation code never consulted.
        const float sc = 0.08f;
        var labelH = Si(14);
        var stage = new Rectangle(r.X, r.Y + labelH, r.Width, r.Height - labelH);

        // landing frame: the window's final place, dashed so it reads as "target",
        // not as another flying copy
        var frameH = stage.Height * 0.9f;
        var frameW = frameH * 1.55f;
        var frame = new RectangleF(stage.Right - frameW - Si(2), stage.Bottom - frameH, frameW, frameH);
        using (var p = R(frame, Si(7)))
        using (var fill = new SolidBrush(Color.FromArgb(250, 247, 255))) g.FillPath(fill, p);

        // the copy lands INSIDE the frame (3px of air), otherwise the finished preview
        // is a window drawn exactly on a dashed rectangle of the same size — the two
        // outlines stack into one muddy edge
        var pad = Si(3);
        var land = new RectangleF(frame.X + pad, frame.Y + pad, frame.Width - pad * 2, frame.Height - pad * 2);

        // the click point
        var dot = new PointF(stage.X + Si(10), stage.Bottom - frameH / 2);
        using (var ring = new SolidBrush(Color.FromArgb(28, Ui.Accent)))
            g.FillEllipse(ring, dot.X - Si(8), dot.Y - Si(8), Si(16), Si(16));
        using (var d = new SolidBrush(Ui.Accent))
            g.FillEllipse(d, dot.X - Si(3), dot.Y - Si(3), Si(6), Si(6));

        var t = _play.Enabled ? Math.Clamp(_playT, 0, 1) : 1.0;
        var e = CurveAt(t);
        if (t >= 0.995) e = 1.0;
        var a = OpacityAt(t);

        var hh = (float)(land.Height * (sc + (1 - sc) * e));
        var ww = hh * 1.55f;
        var cx = (float)(dot.X + (land.X + land.Width / 2 - dot.X) * e);
        var cy = (float)(dot.Y + (land.Y + land.Height / 2 - dot.Y) * e);
        var win = new RectangleF(cx - ww / 2, cy - hh / 2, ww, hh);

        using (var p = R(win, Si(5)))
        {
            using (var fill = new SolidBrush(Color.FromArgb((int)(58 * a), Ui.Accent))) g.FillPath(fill, p);
            using var pen = new Pen(Color.FromArgb((int)(210 * a), Ui.Accent), Si(1.4f));
            g.DrawPath(pen, p);
            // a title bar keeps it reading as a window instead of a rounded blob
            if (hh > Si(16))
                using (var bar = new Pen(Color.FromArgb((int)(150 * a), Ui.Accent), Si(1.6f)))
                    g.DrawLine(bar, win.X + Si(4), win.Y + hh * 0.22f, win.Right - Si(4), win.Y + hh * 0.22f);
        }

        // the target outline goes on TOP so the landed window still shows where its
        // place is — with the frame underneath, a finished preview looked like "a dot
        // and a floating window" and the dashed rectangle never appeared at all
        using (var p = R(frame, Si(7)))
        using (var pen = new Pen(Color.FromArgb(206, 192, 240), Si(1.2f)) { DashPattern = new[] { 4f, 4f } })
            g.DrawPath(pen, p);

        // two 10px captions — the whole point is that nothing here needs guessing
        Txt(g, "点击处", 10.2, Ui.InkMuted,
            new Rectangle((int)dot.X - Si(14), r.Y - Si(1), Si(60), labelH), TL);
        Txt(g, "落点", 10.2, Ui.InkMuted,
            new Rectangle((int)frame.X, r.Y - Si(1), Si(50), labelH), TL);
    }

    private void PaintSummaryCard(Graphics g)
    {
        Card(g, _cardSummary, "当前生效", "");
        var x = _cardSummary.X + Si(CardPad);
        var w = _cardSummary.Width - Si(CardPad * 2);
        var y = _cardSummary.Y + Si(CardPad) + Si(30);

        var curveLabel = _curve >= 0 && _curve < AppSettings.CurveOptions.Length
            ? AppSettings.CurveOptions[_curve].Label : "—";
        var rows = new (string K, string V, bool Accent)[]
        {
            ("曲线", curveLabel, true),
            ("时长", Sec(_durOpen), true),
            ("回弹", AppSettings.IsElastic(_settings.OpenCurveKind) ? _overshoot + " %" : "— 该曲线不适用", false),
            ("飞行不透明度", _opacity + " %", true),
            ("最小化 / 还原", _minMode == 1 ? $"飞向图标 · {Sec(_durMin)}" : "Windows 官方", false),
        };
        for (var i = 0; i < rows.Length; i++)
        {
            var ry = y + i * Si(26);
            Txt(g, rows[i].K, 12.2, Ui.InkMuted, new Rectangle(x, ry, w / 2, Si(24)));
            TxtB(g, rows[i].V, 12.4, rows[i].Accent ? Ui.AccentDeep : Ui.InkSoft,
                new Rectangle(x + w / 2, ry, w / 2, Si(24)), TR);
        }
    }

    // ---- minimize tab ---------------------------------------------------------
    private void PaintMinCard(Graphics g)
    {
        Card(g, _cardMin, "最小化与还原",
            _minMode == 1
                ? "窗口收回它自己的任务栏图标 —— 和打开动画是同一套手感。"
                : "交给 Windows 官方动画，系统的动画设置全程不被修改。");
        PaintSegmented(g, _segMin, new[] { "Windows 官方动画", "WinMotion · 飞向任务栏图标" }, _minMode);
        PaintSlider(g, _sliders[3]);

        var note = new Rectangle(_cardMin.X + Si(CardPad), _segMin.Bottom + Si(10) + SliderRowH + Si(10),
            _cardMin.Width - Si(CardPad * 2), Si(44));
        Txt(g,
            _minMode == 1
                ? "窗口会收回它自己的任务栏图标：与还原互为倒放，几何、曲线与不透明度完全镜像；途中再点一次立刻反向。\n图标位置实时读取，你把图标拖到哪儿，它就回到哪儿。"
                : "打开动画由 WinMotion 接管，最小化 / 还原保持 Windows 的手感。喜欢系统行为就选这个。",
            11.6, Ui.InkMuted, note, TextFormatFlags.Left | TextFormatFlags.Top | TF | TextFormatFlags.WordBreak);
    }

    private void PaintMinInfoCard(Graphics g)
    {
        Card(g, _cardMinInfo, "什么时候不会播放动画", "");
        // one DrawText per line: TextRenderer ignores line spacing, so a single
        // wrapped paragraph packs three bullets into an unreadable block
        var lines = new[]
        {
            "· 应用以管理员权限运行：Windows 不允许外部程序改它的窗口样式，保留原生动画。",
            "· UWP / WinUI 应用（系统设置、商店等）：宿主窗口结构特殊，可能直接原生出现。",
            "· 事件送达太晚（机器卡顿）：宁可不动画，也不先闪一下再飞。",
        };
        var x = _cardMinInfo.X + Si(CardPad);
        var w = _cardMinInfo.Width - Si(CardPad * 2);
        var y = _cardMinInfo.Y + Si(CardPad) + Si(30);
        for (var i = 0; i < lines.Length; i++)
            Txt(g, lines[i], 11.6, Ui.InkSoft, new Rectangle(x, y + i * Si(24), w, Si(22)), TLE);
    }

    private void PaintAboutCard(Graphics g)
    {
        Card(g, _cardAbout, "关于与诊断", "");
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinMotion");
        Txt(g, "配置与日志：" + dir, 11.6, Ui.InkSoft,
            new Rectangle(_cardAbout.X + Si(CardPad), _cardAbout.Y + Si(CardPad) + Si(32),
                _cardAbout.Width - Si(CardPad * 2) - Si(126), Si(20)), TLE);

        Txt(g, "某个窗口没动画时，日志里一定有一行写了原因（不是候选窗口 / 任务栏按钮没找到 / 事件来晚了）。",
            11.4, Ui.InkMuted,
            new Rectangle(_cardAbout.X + Si(CardPad), _cardAbout.Y + Si(CardPad) + Si(56),
                _cardAbout.Width - Si(CardPad * 2), Si(18)), TLE);

        var hov = _btnLogs.Contains(_mouse);
        using (var p = R(new RectangleF(_btnLogs.X + .5f, _btnLogs.Y + .5f, _btnLogs.Width - 1, _btnLogs.Height - 1), Si(9)))
        {
            using (var b = new SolidBrush(hov ? Ui.AccentSoft : Ui.Card)) g.FillPath(b, p);
            using (var pen = new Pen(hov ? Ui.Accent : Ui.AccentLine)) g.DrawPath(pen, p);
        }
        TxtB(g, "打开文件夹", 11.6, hov ? Ui.AccentDeep : Ui.InkSoft, _btnLogs, TC);
    }

    // ---- general tab ---------------------------------------------------------
    private void PaintGeneralCard(Graphics g)
    {
        Card(g, _cardGen, "常规", "这些开关按一下立即生效，不需要确认。");
        PaintToggleRow(g, _rowEnabled, "启用动画", "总开关：关闭后恢复系统原生行为；也可在托盘菜单切换。", _settings.Enabled);
        PaintToggleRow(g, _rowAuto, "开机自动运行", "登录 Windows 后自动启动 WinMotion。", _autoRun);
        PaintToggleRow(g, _rowCard, "冷启动占位卡", "大型应用启动慢时，先在点击处亮出一张小卡片，避免长时间没有任何反馈。", _card);

        Txt(g, "没有点击来源的窗口（后台自动弹出）从哪儿出现", 12.2, Ui.InkSoft,
            new Rectangle(_cardGen.X + Si(CardPad), _genFallbackLabelY, _cardGen.Width - Si(CardPad * 2), Si(18)));
        PaintSegmented(g, _segFallback, new[] { "原地缩放出现", "从任务栏方向飞入" }, _fallback);

        using (var line = new Pen(Ui.Divider))
            g.DrawLine(line, _cardGen.X + Si(CardPad), _genDividerY, _cardGen.Right - Si(CardPad), _genDividerY);

        Txt(g, "恢复全部默认设置", 13.4, Ui.Ink, new Rectangle(_resetRow.X, _resetRow.Y, _resetRow.Width - Si(120), Si(22)));
        Txt(g, "动画回到出厂值并还原回退/占位卡（不动最小化模式、自启与启用）",
            11.2, Ui.InkMuted,
            new Rectangle(_resetRow.X, _resetRow.Y + Si(23), _resetRow.Width - Si(120), Si(18)), TLE);

        var hov = _resetBtn.Contains(_mouse);
        using (var p = R(new RectangleF(_resetBtn.X + .5f, _resetBtn.Y + .5f, _resetBtn.Width - 1, _resetBtn.Height - 1), Si(10)))
        {
            using (var b = new SolidBrush(hov ? Ui.AccentSoft : Ui.Card)) g.FillPath(b, p);
            using (var pen = new Pen(hov ? Ui.Accent : Ui.AccentLine, Si(1.4f))) g.DrawPath(pen, p);
        }
        TxtB(g, "恢复出厂", 12.6, hov ? Ui.AccentDeep : Ui.InkSoft, _resetBtn, TC);
    }

    private void PaintToggleRow(Graphics g, Rectangle r, string label, string hint, bool on)
    {
        Txt(g, label, 13.6, Ui.Ink, new Rectangle(r.X, r.Y + Si(2), r.Width - Si(70), Si(22)));
        Txt(g, hint, 11.4, Ui.InkMuted, new Rectangle(r.X, r.Y + Si(24), r.Width - Si(70), Si(18)), TLE);
        var bx = r.Right - Si(50);
        var by = r.Y + Si(10);
        var w = Si(50);
        var h = Si(28);
        using (var p = R(new RectangleF(bx, by, w, h), h / 2f))
        using (var b = new SolidBrush(on ? Ui.Accent : Color.FromArgb(219, 212, 236))) g.FillPath(b, p);
        var pad = Si(3);
        var kr = (h - pad * 2) / 2f;
        var kx = on ? bx + w - pad - kr * 2 : bx + pad;
        using (var kp = R(new RectangleF(kx, by + pad, kr * 2, kr * 2), kr))
        using (var kb = new SolidBrush(Color.White)) g.FillPath(kb, kp);
    }

    private void PaintSegmented(Graphics g, Rectangle r, string[] opts, int sel)
    {
        if (r.IsEmpty) return;
        using (var p = R(new RectangleF(r.X + .5f, r.Y + .5f, r.Width - 1, r.Height - 1), Si(12)))
        using (var b = new SolidBrush(Color.FromArgb(244, 239, 252))) g.FillPath(b, p);

        var pad = Si(4);
        var gap = Si(4);
        var segW = (r.Width - pad * 2 - gap * (opts.Length - 1)) / opts.Length;
        for (var i = 0; i < opts.Length; i++)
        {
            var sr = new Rectangle(r.X + pad + i * (segW + gap), r.Y + pad, segW, r.Height - pad * 2);
            var s = sel == i;
            var hov = sr.Contains(_mouse) && !s;
            if (s)
            {
                using var p = R(new RectangleF(sr.X + .5f, sr.Y + .5f, sr.Width - 1, sr.Height - 1), Si(9));
                using (var b = new SolidBrush(Color.White)) g.FillPath(b, p);
                using var pen = new Pen(Ui.AccentLine, Si(1.4f));
                g.DrawPath(pen, p);
            }
            else if (hov)
            {
                using var p = R(new RectangleF(sr.X + .5f, sr.Y + .5f, sr.Width - 1, sr.Height - 1), Si(9));
                using var b = new SolidBrush(Color.FromArgb(150, 255, 255, 255));
                g.FillPath(b, p);
            }
            if (s) TxtB(g, opts[i], 12.4, Ui.AccentDeep, sr, TC);
            else Txt(g, opts[i], 12.4, Ui.InkSoft, sr, TC);
        }
    }

    // ---- slider --------------------------------------------------------------
    private void PaintSlider(Graphics g, SliderDef d)
    {
        if (d.Row.IsEmpty) return;
        var dead = d.Disabled?.Invoke() == true;
        var r = d.Row;

        Txt(g, d.Label, 13.4, dead ? Ui.InkMuted : Ui.Ink, new Rectangle(r.X, r.Y, r.Width - Si(120), Si(22)));
        TxtB(g, d.Fmt(), 13.4, dead ? Ui.InkMuted : Ui.AccentDeep,
            new Rectangle(r.Right - Si(140), r.Y, Si(140), Si(22)), TR);
        Txt(g, d.Hint, 11.2, dead ? Color.FromArgb(186, 179, 202) : Ui.InkMuted,
            new Rectangle(r.X, r.Y + Si(21), r.Width, Si(16)), TLE);

        var barY = r.Y + Si(40);
        var bar = new RectangleF(r.X, barY, r.Width, Si(6));
        using (var p = R(bar, Si(3)))
        using (var tb = new SolidBrush(dead ? Color.FromArgb(240, 236, 247) : Ui.Track)) g.FillPath(tb, p);

        var t = (d.Get() - d.Min) / (float)Math.Max(1, d.Max - d.Min);
        if (!dead)
        {
            var fill = new RectangleF(bar.X, bar.Y, Math.Max(Si(6), t * bar.Width), bar.Height);
            using var p = R(fill, Si(3));
            using var fb = new SolidBrush(Ui.Accent);
            g.FillPath(fb, p);
        }

        var hover = !dead && (d.Track.Contains(_mouse) || _dragSlider == _sliders.IndexOf(d));
        var rad = Si(hover ? 9.5f : 7.5f);
        var px = bar.X + t * bar.Width;
        if (hover)
            using (var hb = new SolidBrush(Color.FromArgb(46, Ui.Accent)))
                g.FillEllipse(hb, px - rad - Si(3), barY + Si(3) - rad - Si(3), (rad + Si(3)) * 2, (rad + Si(3)) * 2);
        using (var pl = new SolidBrush(Color.White)) g.FillEllipse(pl, px - rad, barY + Si(3) - rad, rad * 2, rad * 2);
        using (var ring = new Pen(dead ? Color.FromArgb(203, 196, 220) : Ui.Accent, Si(2)))
            g.DrawEllipse(ring, px - rad, barY + Si(3) - rad, rad * 2, rad * 2);
    }

    private void PaintFooter(Graphics g, int w)
    {
        var y = _footer.Y;
        using (var b = new SolidBrush(Color.White)) g.FillRectangle(b, 0, y, w, _footer.Height);
        using (var line = new Pen(Ui.CardBorder)) g.DrawLine(line, 0, y, w, y);

        var hov = _btnPlay.Contains(_mouse);
        using (var p = R(new RectangleF(_btnPlay.X + .5f, _btnPlay.Y + .5f, _btnPlay.Width - 1, _btnPlay.Height - 1), Si(12)))
        using (var b = new LinearGradientBrush(
                   new Rectangle(_btnPlay.X, _btnPlay.Y, _btnPlay.Width, _btnPlay.Height),
                   hov ? Color.FromArgb(138, 106, 234) : Ui.Accent,
                   hov ? Color.FromArgb(116, 82, 220) : Ui.AccentDeep, 0f))
            g.FillPath(b, p);
        TxtB(g, "▶   体验动画", 14.2, Color.White, _btnPlay, TC);

        var hov2 = _btnClose.Contains(_mouse);
        using (var p = R(new RectangleF(_btnClose.X + .5f, _btnClose.Y + .5f, _btnClose.Width - 1, _btnClose.Height - 1), Si(12)))
        {
            using (var b = new SolidBrush(hov2 ? Ui.AccentSoft : Color.White)) g.FillPath(b, p);
            using (var pen = new Pen(hov2 ? Ui.Accent : Ui.AccentLine)) g.DrawPath(pen, p);
        }
        TxtB(g, "关闭", 13.6, hov2 ? Ui.AccentDeep : Ui.InkSoft, _btnClose, TC);

        var mx = _btnPlay.Right + Si(24);
        var mw = _btnClose.X - Si(20) - mx;
        if (mw > Si(120))
        {
            var justOpened = _demoOpenedAt > 0 && Environment.TickCount64 - _demoOpenedAt < 8000;
            using (var dot = new SolidBrush(Color.FromArgb(150, 124, 92, 224)))
                g.FillEllipse(dot, mx, _footer.Y + _footer.Height / 2 - Si(3), Si(6), Si(6));
            TextRenderer.DrawText(g,
                justOpened
                    ? "体验窗口已打开 · 再点一次会关掉它，用新窗口重播；窗口里写着本次实际生效的参数"
                    : "所有更改即时生效并自动保存 —— 无需确认。Ctrl+1/2/3 切换页面，Esc 关闭。",
                Fp(11.6),
                new Rectangle(mx + Si(14), _footer.Y, mw - Si(14), _footer.Height),
                justOpened ? Ui.AccentDeep : Ui.InkMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TF | TextFormatFlags.EndEllipsis);
        }
    }

    private void PaintScrollbar(Graphics g)
    {
        var max = Math.Max(0, _contentH - _viewport.Height + Si(8));
        if (max <= 0) return;
        var vh = _viewport.Height;
        var th = Math.Max(Si(40), (int)((long)vh * vh / Math.Max(1, _contentH)));
        var ty = _viewport.Y + (int)((long)_scroll * (vh - th) / Math.Max(1, max));
        using var b = new SolidBrush(Color.FromArgb(150, 124, 92, 224));
        using var p = R(new RectangleF(_viewport.Right - Si(4), ty, Si(3), th), Si(2));
        g.FillPath(b, p);
    }

    // ================================================================ input
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _mouse = e.Location;
        if (_dragSlider >= 0) DragTo(e.X);
        if (_dragSlider >= 0 || _play.Enabled || _viewport.Contains(e.Location) || _footer.Contains(e.Location) || _sidebar.Contains(e.Location))
            Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _mouse = new Point(-9999, -9999);
        _dragSlider = -1;
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        _dragSlider = -1;
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_dragSlider >= 0)
        {
            var d = _sliders[_dragSlider];
            if (d.Disabled?.Invoke() != true)
            {
                d.Set(Math.Clamp(d.Get() + Math.Sign(e.Delta) * 5, d.Min, d.Max));
                ScheduleSave();
            }
        }
        else
        {
            _scroll = Math.Clamp(_scroll - Math.Sign(e.Delta) * Si(64), 0, Math.Max(0, _contentH - _viewport.Height + Si(8)));
            Relayout();
        }
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        _mouse = e.Location;

        // chrome first: its bands are outside the content viewport by construction
        if (_btnPlay.Contains(e.Location)) { TestAnimation(); return; }
        if (_btnClose.Contains(e.Location)) { _settings.Save(); Close(); return; }
        for (var i = 0; i < 3; i++)
            if (_navItems[i].Contains(e.Location)) { SetTab(i); return; }

        if (!_viewport.Contains(e.Location)) return;

        switch (_tab)
        {
            case 0: ClickOpenTab(e.Location); break;
            case 1: ClickMinTab(e.Location); break;
            default: ClickGeneralTab(e.Location); break;
        }
    }

    private void ClickOpenTab(Point p)
    {
        if (_replayBtn.Contains(p) || _graph.Contains(p)) { Replay(); Invalidate(); return; }

        if (TrySlider(0, p) || TrySlider(1, p) || TrySlider(2, p) || TrySlider(3, p)) return;

        if (_quickMac.Contains(p)) { ApplyPreset(AppSettings.PresetMacos); return; }
        if (_quickIos.Contains(p)) { ApplyPreset(AppSettings.PresetIos); return; }

        for (var i = 0; i < _chips.Length; i++)
            if (_chips[i].Contains(p)) { SelectCurve(i); return; }
    }

    private void ClickMinTab(Point p)
    {
        // index 3 is "最小化 / 还原时长" — the only slider on this page. It was left at
        // 4 when the "起始大小" slider was deleted, and _sliders[4] threw on EVERY mouse
        // down here: the page became completely unclickable (slider and mode switch both).
        if (TrySlider(3, p)) return;
        if (_segMin.Contains(p))
            SetMinMode(p.X < _segMin.X + _segMin.Width / 2 ? 0 : 1);
    }

    private void ClickGeneralTab(Point p)
    {
        if (_btnEnabled.Contains(p) || _rowEnabled.Contains(p))
        {
            _orchestrator.SetEnabled(!_settings.Enabled);
            _settings.Save();
            Invalidate();
            return;
        }
        if (_btnAuto.Contains(p) || _rowAuto.Contains(p))
        {
            var want = !Autostart.IsEnabled();
            if (!Autostart.TrySetEnabled(want, out var why))
            {
                _autoRun = Autostart.IsEnabled();
                MessageBox.Show(this, $"无法修改开机自启：{why}", "WinMotion",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            else _autoRun = want;
            Invalidate();
            return;
        }
        if (_btnCard.Contains(p) || _rowCard.Contains(p))
        {
            _card = !_card;
            _settings.CardEnabled = _card;
            ScheduleSave();
            Invalidate();
            return;
        }
        if (_segFallback.Contains(p))
        {
            _fallback = p.X < _segFallback.X + _segFallback.Width / 2 ? 0 : 1;
            _settings.UnknownOriginFallback = _fallback == 1 ? "taskbar" : "center";
            ScheduleSave();
            Invalidate();
            return;
        }
        if (_btnLogs.Contains(p))
        {
            try
            {
                var dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinMotion");
                Directory.CreateDirectory(dir);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{dir}\"",
                    UseShellExecute = true,
                });
            }
            catch (Exception ex) { MessageBox.Show(this, $"无法打开文件夹：{ex.Message}", "WinMotion"); }
            return;
        }
        if (_resetBtn.Contains(p)) { ResetAllWithConfirm(); }
    }

    private bool TrySlider(int id, Point p)
    {
        // A hard bound, not a comment: this is the second time an index outlived the
        // slider it pointed at, and the failure mode is an exception on every click.
        if (id < 0 || id >= _sliders.Count) return false;
        var d = _sliders[id];
        if (d.Track.IsEmpty || !d.Track.Contains(p)) return false;
        if (d.Disabled?.Invoke() == true) return true; // swallow: a dead slider must not scrub
        _dragSlider = id;
        DragTo(p.X);
        Invalidate();
        return true;
    }

    private void DragTo(int x)
    {
        var d = _sliders[_dragSlider];
        var t = Math.Clamp((x - d.Track.X) / (float)Math.Max(1, d.Track.Width), 0f, 1f);
        if (_loading) return;
        d.Set((int)Math.Round(d.Min + t * (d.Max - d.Min)));
        // Persist the same way every other control does. Until now a slider value only
        // reached disk in OnFormClosing, so a crash (or a kill) silently discarded it.
        ScheduleSave();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        Relayout();
        Invalidate();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        lock (_fonts) { foreach (var f in _fonts.Values) f.Dispose(); _fonts.Clear(); }
        Font = Fp(14.0);
        // The old MinimumSize (high-DPI monitor) can be larger than the new target client
        // size; WinForms clamps SetBoundsCore to it and never shrinks back on its own.
        MinimumSize = Size.Empty;
        SizeWindowToFitScreen();
        Relayout();
        Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _save.Stop(); _save.Dispose();
            _play.Stop(); _play.Dispose();
            _demoTick?.Stop(); _demoTick?.Dispose();
            lock (_fonts) { foreach (var f in _fonts.Values) f.Dispose(); _fonts.Clear(); }
            _graphArea?.Dispose();
            _graphArea = null;
        }
        base.Dispose(disposing);
    }

    // ================================================================ semantics
    private void ApplyPreset(string preset)
    {
        if (_loading) return;
        AppSettings.ApplyPreset(_settings, preset);
        _orchestrator.Settings = _settings;
        LoadFromSettings();
        ScheduleSave();
        Relayout(); // the curve/chips changed → chip rows and the summary must follow
        Replay();
        Invalidate();
    }

    private void SelectCurve(int i)
    {
        if (i < 0 || i >= AppSettings.CurveOptions.Length) return;
        var same = i == _curve;
        _curve = i;
        _settings.OpenCurve = AppSettings.CurveOptions[i].Value;
        // Selecting a curve never seeds Overshoot: Spring at 0% is the critically damped
        // macOS motion, and a user who wants bounce sets the slider explicitly.
        if (!same) Touched();
        ScheduleSave();
        Replay();
        Invalidate();
    }

    private void SetMinMode(int m)
    {
        if (_loading || m == _minMode) return;
        _minMode = m;
        _settings.MinimizeRestoreMode = m == 1 ? AppSettings.ModeWinmotion : AppSettings.ModeOfficial;
        // the orchestrator owns the system flag now: re-apply so the mode takes effect
        // immediately instead of on the next launch
        _orchestrator.Settings = _settings;
        _orchestrator.SetEnabled(_settings.Enabled);
        Touched();
        ScheduleSave();
        Invalidate();
    }

    private void ResetAllWithConfirm()
    {
        var ok = MessageBox.Show(this,
            "动画参数会回到出厂值 —— 与点「macOS（默认）」预设得到的数值完全相同。\n\n" +
            "这个按钮还会把预设不管的两项一起还原：无来源窗口的回退方式、冷启动占位卡开关。\n\n" +
            "不会影响：最小化模式、开机自启、「是否启用」。",
            "恢复全部默认设置", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (ok != DialogResult.Yes) return;

        AppSettings.ResetAll(_settings);
        _orchestrator.Settings = _settings;
        _orchestrator.SetEnabled(_settings.Enabled);
        LoadFromSettings();
        ScheduleSave();
        Relayout();
        Replay();
        Invalidate();
    }

    /// <summary>Any hand edit detaches the config from the preset it was seeded with, so
    /// config.json stops claiming a style it no longer matches (invisible to the user,
    /// but the file is read by the migration logic).</summary>
    private void Touched()
    {
        if (_loading) return;
        _settings.Preset = AppSettings.PresetCustom;
    }

    private void ScheduleSave() { _save.Stop(); _save.Start(); }

    private void Replay()
    {
        _playT0 = Environment.TickCount64;
        _playT = 0;
        _play.Start();
    }

    private static string Sec(int ms) => (ms / 1000.0).ToString("0.00") + " 秒";

    private void LoadFromSettings()
    {
        _loading = true;
        try
        {
            _durOpen = Math.Clamp(_settings.OpenDurationMs, 150, 900);
            _durMin = Math.Clamp(_settings.MinimizeDurationMs, 150, 900);
            _overshoot = Math.Clamp((int)Math.Round(_settings.Overshoot * 100), 0, 35);
            _opacity = Math.Clamp((int)Math.Round(_settings.StartOpacity * 100), 30, 100);
            _curve = Math.Max(0, Array.FindIndex(AppSettings.CurveOptions,
                c => string.Equals(c.Value, _settings.OpenCurve, StringComparison.OrdinalIgnoreCase)));
            _minMode = _settings.MinimizeRestoreMode == AppSettings.ModeWinmotion ? 1 : 0;
            _fallback = _settings.UnknownOriginFallback == "taskbar" ? 1 : 0;
            _card = _settings.CardEnabled;
            _autoRun = Autostart.IsEnabled();
        }
        finally { _loading = false; }
    }

    private void TestAnimation()
    {
        _settings.Save();
        _orchestrator.Settings = _settings;
        _orchestrator.SetEnabled(_settings.Enabled);
        // TestAnimation must not write OS autostart state: playing a demo has nothing to
        // do with the Run key, and writing the stale _autoRun here could undo a change
        // made elsewhere while the page was open.

        // One demo window at a time — and every click still gets a NEW window.
        //
        // A window has an open animation exactly once, so "play it again" needs a fresh
        // window, which is why the demo is a separate process. The price used to be that
        // twenty clicks left twenty windows on screen, each of them needing its own X;
        // the page now closes the previous demo first (closing is instant — WinMotion
        // does not animate closes), so the screen never holds more than one.
        CloseDemoWindows(TimeSpan.FromMilliseconds(700));

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = Path.Combine(AppContext.BaseDirectory, "WinMotionDemo.exe"),
                UseShellExecute = false,
            });
            _demoOpenedAt = Environment.TickCount64;
            StartDemoHintTimer();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法启动演示窗口：{ex.Message}", "WinMotion");
        }
        Invalidate();
    }

    /// <summary>Closes every demo process, then waits (bounded) until they are gone so
    /// the new window cannot appear beside a half-closed predecessor.</summary>
    private static void CloseDemoWindows(TimeSpan wait)
    {
        static System.Diagnostics.Process[] Running()
        {
            try { return System.Diagnostics.Process.GetProcessesByName("WinMotionDemo"); }
            catch { return Array.Empty<System.Diagnostics.Process>(); }
        }

        var any = Running();
        if (any.Length == 0) return;

        foreach (var p in any)
        {
            try
            {
                // CloseMainWindow is the graceful path (the demo's FormClosed exits the
                // process); a window that never appeared has no main window to close.
                if (p.MainWindowHandle == IntPtr.Zero || !p.CloseMainWindow()) p.Kill();
            }
            catch { /* already gone */ }
            finally { p.Dispose(); }
        }

        var deadline = DateTime.UtcNow + wait;
        while (DateTime.UtcNow < deadline)
        {
            var left = Running();
            if (left.Length == 0) return;
            foreach (var p in left) { try { p.Kill(); } catch { } p.Dispose(); }
            Thread.Sleep(30);
        }
    }

    private System.Windows.Forms.Timer? _demoTick;

    /// <summary>Repaints while the "demo is open" hint is on screen, then stops.</summary>
    private void StartDemoHintTimer()
    {
        if (_demoTick != null) return;
        var t = new System.Windows.Forms.Timer { Interval = 500 };
        _demoTick = t;
        t.Tick += (_, _) =>
        {
            if (Environment.TickCount64 - _demoOpenedAt < 8000) { Invalidate(); return; }
            t.Stop();
            t.Dispose();
            _demoTick = null;
            Invalidate();
        };
        t.Start();
    }
}
