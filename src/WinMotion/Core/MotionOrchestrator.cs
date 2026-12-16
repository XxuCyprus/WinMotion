using System.Collections.Concurrent;

namespace WinMotion;

/// <summary>
/// Coordinates every animation WinMotion performs.
///
///  OPEN: a candidate window is dimmed (layered alpha 8) the moment it is created,
///  before its first composition — nothing ever pops on screen. When it shows, a
///  DWM-thumbnail copy flies from the user's click point and lands exactly on the
///  real window. At landing the copy's pixels ARE the window's pixels; the layered
///  style is removed UNDER the still-covering copy, and only then is the copy
///  removed. No flash, ever, on the open path.
///
///  MINIMIZE / RESTORE: handed to Windows by default. The "fly to the taskbar icon"
///  mode instead takes the gesture over, by swallowing the taskbar click that would
///  restore a window we recognize. Maximize, snap and close are always left to the
///  shell.
///
///  The layered style is always removed after landing: a layered window gets no DWM
///  transitions, so leaving it on would silence the shell's own animations.
///
/// All handlers run on the watcher thread.
/// </summary>
internal sealed class MotionOrchestrator : IDisposable
{
    private const long WatchdogAnimStuckMs = 3000;
    // WindowRecord.FlightKind values
    private const byte FlightNone = 0, FlightOpen = 1, FlightMinimize = 2, FlightRestore = 3;

    /// <summary>
    /// How long a dimmed window may sit ON SCREEN without an animation before the
    /// watchdog gives it back. This is the worst-case invisibility for a window the user
    /// can already see, so it is deliberately short.
    ///
    /// It does NOT cover the slow-start case. A window that has never been shown is
    /// invisible by definition, so its dim is held by <see cref="WatchdogNeverShownHoldMs"/>
    /// instead — and once it does show, the takeover needs a dim that is still there.
    /// That is why the pre-show write keeps retrying for seconds (see
    /// <see cref="TryDimAfterCreate"/>): releasing the dim early is what made a cold
    /// start play the native animation.
    /// </summary>
    private const long WatchdogDimLeakMs = 1500;
    /// <summary>
    /// How long a dim on a window that has NEVER been on screen may be held. Such a
    /// dim is invisible by definition (the window is not shown), and giving it back at
    /// the 1.5s leak threshold is what killed the animation for slow starters: an app
    /// that creates its main window, loads for 4-8s and only then calls ShowWindow had
    /// its dim released long before the SHOW arrived, so the window appeared natively
    /// (or worse, was re-dimmed after the user had already seen it). The horizon is
    /// long enough for any cold start and still bounded so a permanently hidden helper
    /// window does not hold a ledger entry forever.
    /// </summary>
    private const long WatchdogNeverShownHoldMs = 60_000;

    private volatile AppSettings _settings;

    private readonly WinEventWatcher _watcher = new();
    private readonly AnimationEngine _engine = new();
    private readonly RectCache _rects = new();
    private volatile IntPtr _currentFg;
    /// <summary>
    /// Class and process of the CURRENT foreground window, published by <see cref="OnForeground"/>
    /// on the watcher thread for the hook thread to READ.
    ///
    /// The hook callback must answer "do we own this press" in microseconds, so it cannot
    /// look any of this up itself — but it does need one fact that is not about the
    /// taskbar: whether the foreground belongs to a SCREEN CAPTURE tool. A snipping
    /// selection is a drag that can start anywhere, including on the taskbar, and a
    /// swallowed press there leaves the tool with no marquee at all (measured as
    /// "截图工具卡住 / 框选没反应"). Volatile string writes are atomic references; a
    /// one-event staleness is harmless because the class changes exactly when the tool
    /// takes the foreground.
    /// </summary>
    private volatile string _foregroundClass = string.Empty;
    private volatile string _foregroundProcess = string.Empty;
    private readonly ConcurrentDictionary<IntPtr, WindowRecord> _records = new();
    /// <summary>Flights currently holding a DWM thumbnail on the overlay; the overlay
    /// hides itself the moment this drops to zero (see BeginFlight/EndFlight).</summary>
    private int _flights;
    private System.Windows.Forms.Timer? _watchdog;
    private bool _disposed;
    /// <summary>
    /// Set at the very top of Dispose. Every event handler and the background dim retry
    /// check this first: once teardown begins, no NEW dim may be created — a dim landed
    /// after RestoreAll has no owner left (watchdog stopped, handlers dead) and leaves
    /// the window invisible until the next WinMotion start.
    /// </summary>
    private volatile bool _shuttingDown;

    /// <summary>How long the frozen frame covers the window after it is restored.
    ///
    /// The picture is captured FROM the live copy, i.e. it already shows the window's real
    /// content — it exists to cover the frames in which the real window has not presented
    /// yet (measured 5-40ms: WPS white, Electron blank), not to give the app a second to
    /// catch up. 200ms was 5-10x the measured need, and every one of those milliseconds is
    /// a static image sitting on top of a window that may already be repainting: measured
    /// by the user as "还原之后总要卡一下". Three compositions (32-64ms) still covers the
    /// worst measured case with margin.
    ///
    /// The picture is painted into the overlay host, so an overrun cannot strand a window
    /// on screen — the host is parked at the bottom the moment the flight ends.</summary>
    /// <remarks>
    /// The floor was 32ms, and on a 165Hz panel `window uncovered after` read exactly 32ms
    /// in 136 of 136 landings — the clamp WAS the value, not the composition period. 32ms
    /// is below this very comment's stated worst case (Electron blanking for 40ms), so a
    /// slow-painting app was uncovered before it had drawn. 48ms clears that case with a
    /// composition of margin and costs 16ms on a hand-over that already takes ~500ms;
    /// it is deliberately NOT raised to 96+: every millisecond here is a static frame over
    /// a window the user may already be trying to use.
    /// </remarks>
    /// <summary></summary>

    /// <summary>
    /// Attempt count at which a hand-over that will not take is reported once and slowed
    /// down. See <see cref="LandingRescue"/>: the copy is never dropped, so this is a
    /// reporting/rate decision, not a give-up.
    /// </summary>
    private const int RescueWarnAttempts = 30;

    public MotionOrchestrator(AppSettings settings) => _settings = settings;

    public AppSettings Settings
    {
        get => _settings;
        set => _settings = value;
    }

    public bool IsRunning { get; private set; }

    /// <summary>Watcher thread fault notification, forwarded to the tray so the user is
    /// told animation stopped instead of discovering it click by click.</summary>
    public event Action<string>? Faulted;

    public void Start()
    {
        if (IsRunning) return;

        _watcher.Handlers.ObjectCreate += OnObjectCreate;
        _watcher.Handlers.ObjectShow += OnObjectShow;
        _watcher.Handlers.ObjectHide += OnObjectHide;
        _watcher.Handlers.ObjectDestroy += OnObjectDestroy;
        _watcher.Handlers.Ready += OnWatcherReady;
        _watcher.Faulted += msg =>
        {
            Log.Error($"watcher faulted: {msg}");
            try { Faulted?.Invoke(msg); } catch { /* tray may be gone */ }
        };

        _watcher.Start();
        IsRunning = true;
        Log.Info("orchestrator started");
    }

    /// <summary>
    /// Startup inventory: windows already open when WinMotion starts have no event
    /// history, so their first minimize/restore used to fall back native. Seed records,
    /// geometry caches and the taskbar map before the first click can arrive.
    /// </summary>
    private void RunStartupInventory()
    {
        try
        {
            _ = NativeMethods.EnumWindows((h, l) =>
            {
                try
                {
                    if (!WindowFilter.IsTopLevel(h) || WindowFilter.IsIgnoredClass(h)) return true;
                    if (!WindowFilter.LooksLikeAppWindow(h)) return true;
                    if (!NativeMethods.IsWindowVisible(h) && !NativeMethods.IsIconic(h)) return true;
                    var rec = GetOrAddRecord(h);
                    rec.Tag = $"[{WindowHelpers.GetProcessName(h)}|{WindowHelpers.GetClassName(h)}]";
                    if (NativeMethods.IsIconic(h))
                    {
                        rec.Minimized = true;
                        rec.Desired = DesiredState.Minimized;
                        var placed = WindowHelpers.GetRestoreRect(h);
                        if (placed.IsOnScreen) { rec.LastVisibleRect = placed; _rects.Seed(h, placed, placed); }
                    }
                    else
                    {
                        rec.Desired = DesiredState.Visible;
                        RememberRect(rec, h);
                        var full = WindowHelpers.GetRect(h);
                        var vis = WindowHelpers.GetVisibleRect(h);
                        _rects.Seed(h, full, vis);
                        rec.LastRect = full;
                        if (vis.IsOnScreen) rec.LastVisibleRect = vis;
                    }
                    if (h == NativeMethods.GetForegroundWindow()) rec.LastForegroundMs = Environment.TickCount64;
                }
                catch { }
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception ex) { Log.Debug($"startup inventory failed: {ex.Message}"); }
    }

    private void OnWatcherReady()
    {
        // watcher thread
        // Seed the foreground cache with the LIVE foreground at startup: without this
        // `_currentFg` stayed Zero until the first foreground event, and any gesture
        // started before that saw currentFg != fgAtStart and was misjudged MovedOn.
        var fgNow = NativeMethods.GetForegroundWindow();
        _currentFg = fgNow;
        try
        {
            _foregroundClass = fgNow != IntPtr.Zero ? WindowHelpers.GetClassName(fgNow) : string.Empty;
            _foregroundProcess = fgNow != IntPtr.Zero ? WindowHelpers.GetProcessName(fgNow) : string.Empty;
        }
        catch { /* identity read is best effort */ }
        WindowDimmer.ActiveProbe = h => _records.TryGetValue(h, out var r) && (r.Animating || r.Landing);
        _engine.Attach(_watcher.Host!);
        _watcher.Host!.Reposition();
        // the guardian needs the overlay handle (async-hide it on a stall) and the
        // click hook (unhook it, freeing the system mouse) — never a lock we hold
        Guardian.Register(_watcher.Host.Handle, _watcher.Clicks);
        Guardian.Touch();
        _watcher.Host.DisplayChanged += OnDisplayChanged;
        _watcher.Handlers.Foreground += OnForeground;
        _watcher.Handlers.MinimizeStart += OnMinimizeStart;
        _watcher.Handlers.MinimizeEnd += OnMinimizeEnd;
        _watcher.Handlers.ObjectUncloak += OnObjectUncloak;
        // observed BEFORE the click reaches its window — see OnClickDown
        _watcher.Clicks.PressStarted += OnPressStarted;
        _watcher.Clicks.PressReleased += OnPressReleased;
        _watcher.Clicks.PressHandedOff += OnPressHandedOff;
        _watcher.Clicks.MouseMove += OnMouseMove;
        _rects.Changed += OnRectChanged;
        _rects.Start();

        if (!_settings.Enabled)
        {
            // a previous run may have left our value in place; hand the user's back.
            // Off-thread: NativeAnimation.Restore does registry + file I/O and must
            // not stall the thread that is about to start animating.
            _ = Task.Run(() => RestoreNativeMinimizeAnimation());
        }

        _watchdog = new System.Windows.Forms.Timer { Interval = 1000 };
        _watchdog.Tick += (_, _) =>
        {
            // the watchdog shares the watcher thread's message loop with every event
            // handler and animation completion — one exception here would take the
            // whole animation system down, so it never throws
            Guardian.Touch();
            try
            {
                SweepParkedCopy();
                RunWatchdog();
            }
            catch (Exception ex)
            {
                Log.Error($"watchdog tick failed: {ex.Message}");
            }
        };
        _watchdog.Start();

        // map the windows that are already open to their taskbar buttons (see the
        // method: without it their FIRST minimize is native and the second animated)
        RunStartupInventory();
        StartTaskbarSnapshotLoop();
        PublishRoutes();
    }

    /// <summary>Watcher thread, once a second: a parked copy must not outlive the window
    /// it was parked for, or sit there forever if the pointer never moved again.</summary>
    private void SweepParkedCopy()
    {
        if (_parkedThumb == IntPtr.Zero) return;
        var hwnd = _parkedHwnd;
        if (!NativeMethods.IsWindow(hwnd) || !NativeMethods.IsWindowVisible(hwnd)
            || NativeMethods.IsIconic(hwnd))
        {
            UnparkCopy();
            return;
        }
        // The 30s timer exists to catch a copy whose window went away, NOT to punish a
        // pointer that is still resting on the same button — which is exactly the user the
        // pre-park exists for. It used to unpark unconditionally at 30s; the hand never
        // moved, so no mouse-move would ever re-park it, and the next click went down the
        // non-primed path (measured: 16ms of empty screen before the copy appeared).
        // Re-arm instead: the slot is still correct, and the liveness test above remains
        // the only reason to drop it.
        if (Environment.TickCount64 - _parkedMs > 30_000)
        {
            _parkedMs = Environment.TickCount64;
            Log.Debug($"parked copy 0x{hwnd:X}: still wanted after 30s — kept, timer re-armed");
        }
    }

    // ------------------------------------------------------------- show watch
    //
    // A dim that landed before its window showed leaves that window INVISIBLE (alpha 0).
    // From that moment on, nothing in the system is more important than noticing when the
    // window actually appears: the SHOW event is the normal signal, but it is not a
    // guarantee. Measured on a cold Notepad start: the dim landed,
    // the app showed the window, and NO SHOW event ever reached us — the window stayed at
    // alpha 0 until the 1.5s leak check, i.e. "I click the app, nothing happens for two
    // seconds, then it pops with no animation".
    //
    // So the dim owns the detection of its own reveal. A 12ms sweep runs ONLY while at
    // least one dimmed-but-never-shown window exists, and feeds the normal SHOW handler
    // the moment the window becomes visible. That makes the animation independent of a
    // lost event instead of hostage to it.
    private readonly Dictionary<IntPtr, long> _awaitingShow = new();
    private readonly object _awaitGate = new();
    private System.Windows.Forms.Timer? _showWatch;

    private void ArmShowWatch(IntPtr hwnd)
    {
        lock (_awaitGate)
        {
            _awaitingShow[hwnd] = Environment.TickCount64;
            if (_showWatch == null)
            {
                _showWatch = new System.Windows.Forms.Timer { Interval = 12 };
                _showWatch.Tick += (_, _) => PumpShowWatch();
            }
            if (!_showWatch.Enabled) _showWatch.Start();
        }
    }

    private void DisarmShowWatch(IntPtr hwnd)
    {
        lock (_awaitGate)
        {
            if (!_awaitingShow.Remove(hwnd)) return;
            if (_awaitingShow.Count == 0) _showWatch?.Stop();
        }
    }

    /// <summary>Watcher thread, every 12ms while something is waiting.</summary>
    private void PumpShowWatch()
    {
        List<IntPtr> batch;
        lock (_awaitGate)
        {
            if (_awaitingShow.Count == 0) { _showWatch?.Stop(); return; }
            var now = Environment.TickCount64;
            // a window that never shows (a helper created and hidden forever) must not
            // keep this sweep alive for the session; the hold horizon is 60s
            foreach (var (h, since) in _awaitingShow.ToList())
                if (now - since > WatchdogNeverShownHoldMs) _awaitingShow.Remove(h);
            if (_awaitingShow.Count == 0) { _showWatch?.Stop(); return; }
            batch = new List<IntPtr>(_awaitingShow.Keys);
        }
        foreach (var h in batch)
        {
            try
            {
                if (!NativeMethods.IsWindow(h)) { DisarmShowWatch(h); continue; }
                if (_records.TryGetValue(h, out var rec) && (rec.EverShown || rec.Animating))
                {
                    DisarmShowWatch(h);
                    continue;
                }
                if (!NativeMethods.IsWindowVisible(h) || NativeMethods.IsIconic(h)) continue;
                if (IsCloaked(h)) continue;
                DisarmShowWatch(h);
                Log.Debug($"show watch 0x{h:X}: became visible without a SHOW event "
                          + $"— handing it to the SHOW handler");
                OnObjectShow(h, Environment.TickCount);
            }
            catch (Exception ex)
            {
                DisarmShowWatch(h);
                Log.Error($"show watch 0x{h:X}: {ex.Message}");
            }
        }
    }

    private void OnDisplayChanged()
    {
        // watcher thread — keep host bounds and the engine's rect mapping in sync.
        // Origin FIRST, host second: a frame pushed in between then maps through the
        // NEW origin onto the OLD host placement instead of the reverse
        var bounds = NativeMethods.GetVirtualScreenBounds();
        _engine.SetVirtualOrigin((int)bounds.X, (int)bounds.Y);
        _watcher.Host!.Reposition();
        _watcher.ParkHost?.Reposition();
        Log.Info($"display topology changed; overlay re-anchored to {bounds.X:F0},{bounds.Y:F0} {bounds.W:F0}x{bounds.H:F0}");
    }

    // ------------------------------------------------------------------ events

    private void OnObjectCreate(IntPtr hwnd, int eventTime)
    {
        var s = _settings;
        if (_shuttingDown || !s.Enabled) return;
        if (!IsCandidate(hwnd))
        {
            Log.Debug($"create skip 0x{hwnd:X}: not a candidate window");
            return;
        }

        // A stale ledger entry can outlive its window if the DESTROY event was lost and
        // the OS recycled the hwnd value; trusting it would later restore window A's
        // style into window B. Drop foreign entries before any decision reads IsDimmed.
        WindowDimmer.PruneIfForeign(hwnd);

        // A CREATE for a window that is ALREADY VISIBLE is not a first appearance.
        //
        // WinEvent delivery is unreliable: the same window delivers CREATE twice, and the
        // second one can arrive 120-190ms after SHOW — i.e. while the copy is already in
        // the air. Resetting the record there wiped DimOk/OpenSpec/Animating mid-flight,
        // which is exactly the "闪" and the "播到一半没了". The dim exists to hide a
        // window BEFORE its first composition; a window that is already on screen has
        // nothing to gain from it, so the whole handler is a no-op.
        if (NativeMethods.IsWindowVisible(hwnd) && !IsCloaked(hwnd))
        {
            // Keep a record so the SHOW that follows can still take the window over —
            // GetOrAddRecord never touches an existing record, so a flight that is
            // already in the air is left completely alone.
            var late = GetOrAddRecord(hwnd);
            if (!late.Animating)
            {
                late.CreatedMs = Environment.TickCount64;
                BindLaunch(late, late.CreatedMs);
                late.PrimeAtCreate = WindowFilter.IsPrimeCreate(hwnd);
            }
            if (string.IsNullOrEmpty(late.Tag) || late.Tag == "[|]")
                late.Tag = $"[{WindowHelpers.GetProcessName(hwnd)}|{WindowHelpers.GetClassName(hwnd)}]";
            Log.Debug($"create 0x{hwnd:X}: already visible — not a first appearance, recorded only");
            return;
        }

        // Belt and braces for the same class of problem: never reset a record whose
        // flight is in the air, whatever the visibility says.
        if (_records.TryGetValue(hwnd, out var running) && running.Animating)
        {
            Log.Debug($"create 0x{hwnd:X}: a flight is already running — ignored");
            return;
        }

        var rec = GetOrAddRecord(hwnd);

        // HWND values are recycled by Windows: if the previous owner's destroy event
        // is still in flight, GetOrAddRecord hands back a stale record — cancel any
        // animation still flying for it, then reset every field so the new window
        // never inherits a dead window's origin or state.
        //
        // This block is reached ONLY when the window is INVISIBLE (the late branch
        // above returns for a visible one), so it cannot be a duplicate CREATE for the
        // same live window: that case is always visible and never gets here. A
        // EverShown=true at this point can only belong to a dead window whose DESTROY
        // was lost, and leaving it set would make every future window on this hwnd show
        // the "already shown" branch and go native — permanently, since pure-first has
        // no race-dim fallback.
        AbortPrimedCopy(rec);
        if (rec.Animating)
        {
            _engine.Cancel(rec.AnimId);
        }
        // An eligible CREATE is a layout-changing event for routing freshness.
        _layoutDirtyAt = Environment.TickCount64;
        rec.CreatedMs = Environment.TickCount64;
        BindLaunch(rec, rec.CreatedMs);
        // Schedule the pre-show dim BEFORE bookkeeping: the dim must race the first
        // composition, not queue behind text lookups and rect reads.
        ScheduleDimAfterCreate(hwnd, rec.CreatedMs);
        rec.PrimeAtCreate = WindowFilter.IsPrimeCreate(hwnd);
        rec.DimOk = false;
        rec.Animating = false;
        rec.FlightKind = FlightNone;
        rec.OpenSpec = null;
        rec.EverShown = false;
        rec.EverAnimated = false;
        rec.Landing = false;
        rec.TakeoverCancelled = false;
        rec.ShowSeenMs = 0;
        rec.LastSkip = "never shown";
        rec.LastTaskbarIconRect = default;   // the dead window's button is not this one's
        rec.TransitionLiftDueMs = 0;         // and neither is its lift deadline
        unchecked { rec.Gen++; }             // invalidate every continuation armed for the old one
        rec.Minimized = false;
        rec.PendingDecloak = false;
        // Recycled hwnd: the toggle state belongs to the dead window too.
        rec.Desired = DesiredState.Unknown;
        rec.Epoch = 0;
        rec.ClickCount = 0;
        rec.SelfMinimizeReq = 0;
        rec.SelfRestoreReq = 0;
        rec.RaiseGen++;
        rec.ClaimPressSeq = 0;
        rec.ClaimOnTarget = false;
        rec.LandingGen++;
        rec.LandingThumb = IntPtr.Zero;
        rec.LandingSpec = null;
        rec.LandingRelease = null;
        rec.HiddenByApp = false;
        rec.ClaimFgAtStart = IntPtr.Zero;
        rec.ClaimGestureAtStart = 0;
        rec.ClaimStartedByUser = false;
        rec.ClaimStartMs = 0;
        rec.ClaimAnchorRect = default;
        rec.ClaimAnchorPoint = default;
        rec.ClaimAnchorTick = 0;
        rec.LastForegroundMs = 0;
        rec.DimPending = 0;
        RememberRect(rec, hwnd);
        rec.Tag = $"[{WindowHelpers.GetProcessName(hwnd)}|{WindowHelpers.GetClassName(hwnd)}]";

        // Hide BEFORE first composition so nothing ever pops on screen — but NEVER on
        // this thread. SetWindowLongPtr to a window whose owner is still inside
        // CreateWindowEx can block for tens of milliseconds before refusing (measured:
        // tonight's verify run — one refused attempt delayed the NEXT window's SHOW
        // event by 31ms, which is exactly the queue backlog that flashes windows on a
        // busy machine). The background task makes its first attempt within a
        // millisecond; this thread returns immediately and stays ready for SHOW.
        Log.Debug($"create 0x{hwnd:X} origin={(rec.Origin.HasValue ? $"{rec.Origin.Value.X:F0},{rec.Origin.Value.Y:F0}" : "none")} dim handed to background");
    }

    /// <summary>
    /// Dims a just-created window on a sender lane, first attempt immediately and then
    /// every few milliseconds (callback-driven, no thread parked in a sleep loop) until
    /// the window becomes visible, we win, or the runway runs out. The owner is usually
    /// still inside CreateWindowEx, where the cross-process style write is silently
    /// dropped (measured: return 0, style unchanged, GetLastError 0 — the shipped log
    /// showed ~70% of creates refused on the first try); it succeeds the moment
    /// CreateWindowEx returns, which is still before ShowWindow for most apps. A dim
    /// landed here turns a would-be-flashy window into a guaranteed-invisible one. The
    /// visible-check keeps it safe: once the window is on screen, dimming it from here
    /// would BE the flash, so we stop and let the SHOW handler make that call with its
    /// own latency budget.
    /// </summary>
    private void ScheduleDimAfterCreate(IntPtr hwnd, long createdMs)
    {
        if (!_records.TryGetValue(hwnd, out var rec)) return;
        if (!rec.DimChain.Begin(createdMs + DimRetryRunwayMs)) return;
        rec.PrimeAtCreate = WindowFilter.IsPrimeCreate(hwnd);
        Interlocked.Increment(ref rec.DimPending);
        TryDimAfterCreate(hwnd, createdMs, 0, rec);
    }

    private void CompleteDimChain(WindowRecord rec, DimChainState state, string reason)
    {
        if (!rec.DimChain.Complete(state, reason)) return;
        if (Interlocked.Decrement(ref rec.DimPending) < 0)
            Interlocked.Exchange(ref rec.DimPending, 0);
    }

    private const int NonPrimeDimAttempts = 3;

    /// <summary>
    /// Backoff for the pre-show dim write, in order, and the wall clock it must cover.
    ///
    /// These two numbers ARE the animation coverage for cold starts, which is why they are
    /// named data instead of literals: this budget was shortened to 260ms by a change that
    /// looked harmless (it only touched helper windows), and the result was "large apps
    /// open with no animation, small ones always have it". The self-test asserts that the
    /// schedule still spans seconds and never gets faster.
    /// </summary>
    internal static readonly int[] DimRetryDelaysMs =
        [4, 11, 27, 58, 110, 250, 500, 1000, 2000, 2000, 2000, 2000, 2000, 2000];

    internal const long DimRetryRunwayMs = 8000;

    private void TryDimAfterCreate(IntPtr hwnd, long createdMs, int attempt, WindowRecord rec)
    {
        // The chain stays PENDING across backoff gaps: DimPending covers the whole
        // chain, so a SHOW arriving while a retry is pending never declares the window
        // native and a late dim never flashes.
        if (_shuttingDown || !_settings.Enabled)
        {
            CompleteDimChain(rec, DimChainState.Refused, "disabled");
            return;
        }
        if (!_records.TryGetValue(hwnd, out var live) || live.CreatedMs != createdMs)
        {
            CompleteDimChain(rec, DimChainState.Refused, "record-replaced");
            return;
        }
        if (!rec.DimChain.IsActive) return;
        if (Environment.TickCount64 - createdMs > DimRetryRunwayMs)
        {
            CompleteDimChain(rec, DimChainState.Refused, "runway");
            return;
        }
        if (NativeMethods.IsWindowVisible(hwnd) && !IsCloaked(hwnd))
        {
            CompleteDimChain(rec, DimChainState.VisibleDuringWrite, "visible-before-write");
            return;
        }
        if (WindowDimmer.IsDimmed(hwnd))
        {
            CompleteDimChain(rec, DimChainState.Landed, "already-dimmed");
            return;
        }
        // Re-evaluate at every attempt: prime created hidden and only later adds a
        // caption/APPWINDOW style must still get the retry budget.
        var prime = rec.PrimeAtCreate || WindowFilter.IsPrimeCreate(hwnd);
        if (!prime && attempt >= NonPrimeDimAttempts)
        {
            CompleteDimChain(rec, DimChainState.Refused, "non-prime-exhausted");
            return;
        }

        WindowDimmer.HideAsyncPreShow(hwnd, ok =>
        {
            if (ok && (_shuttingDown || !_settings.Enabled))
            {
                WindowDimmer.RestoreAsync(hwnd);
                WindowDimmer.LiftTransitionsAsync(hwnd);
                CompleteDimChain(rec, DimChainState.Refused, "disabled-mid-write");
                return;
            }
            if (!ok)
            {
                var maxAttempts = prime ? DimRetryDelaysMs.Length : NonPrimeDimAttempts;
                if (!rec.DimChain.Retry("refused", Environment.TickCount64, maxAttempts))
                {
                    CompleteDimChain(rec, DimChainState.Refused, rec.DimChain.LastReason);
                    return;
                }
                var delay = DimRetryDelaysMs[Math.Min(attempt, DimRetryDelaysMs.Length - 1)];
                _ = Task.Run(async () =>
                {
                    await Task.Delay(delay).ConfigureAwait(false);
                    TryDimAfterCreate(hwnd, createdMs, attempt + 1, rec);
                });
                return;
            }

            // The write landed. Every undo decision is made on the WATCHER thread via
            // BeginOnHost: deciding on the sender thread raced the SHOW handler (the
            // window can show DURING the write, the SHOW takes the dim over through
            // the IsDimmed fast path, and this undo then strips that dim out from
            // under the flying copy — a flash at hand-over). Serialized on the
            // watcher, the Animating/DimPending guards see the takeover.
            _watcher.Host!.BeginOnHost(() =>
            {
                if (_shuttingDown || !_settings.Enabled)
                {
                    // the animation system went away mid-write; nobody else will own
                    // this dim — hand the window straight back
                    WindowDimmer.RestoreAsync(hwnd);
                    WindowDimmer.LiftTransitionsAsync(hwnd);
                    CompleteDimChain(rec, DimChainState.Refused, "disabled");
                    return;
                }
                if (!_records.TryGetValue(hwnd, out var live) || live.CreatedMs != createdMs)
                {
                    // hwnd recycled during the write. UNLESS the record that exists now
                    // is mid-flight — undoing here would rip the dim out from under the
                    // flying copy (mid-flight alpha-255 pop).
                    if (live is { Animating: true } or { DimPending: > 0 }) return;
                    WindowDimmer.RestoreAsync(hwnd);
                    WindowDimmer.LiftTransitionsAsync(hwnd);
                    CompleteDimChain(rec, DimChainState.Refused, "record-replaced");
                    return;
                }
                if (NativeMethods.IsWindowVisible(hwnd) && !IsCloaked(hwnd))
                {
                    // a flight already in the air owns this dim — its completion performs
                    // the two-phase hand-over
                    if (live.Animating)
                    {
                        CompleteDimChain(rec, DimChainState.Landed, "flight-owns");
                        return;
                    }
                    CompleteDimChain(rec, DimChainState.Landed, "landed-visible");
                    // ------------------------------------------------------------------
                    // ONE DECISION POINT, TWO FACTS.
                    //
                    // This write is COMPLETE (that is why this continuation is running).
                    // What it cannot know on its own is whether the window was already on
                    // screen while the write landed. ShowSeenMs answers that: the SHOW
                    // handler stamps it the first time anybody knows the window is up.
                    //
                    //   ReadyMs <= ShowSeenMs → the write completed while nobody could see
                    //     the window. It was never composited visible, so flying from this
                    //     dark frame is a clean take-over — pure-first explicitly allows it,
                    //     and this is the common case for fast-show apps (Chromium, WinUI).
                    //   ReadyMs >  ShowSeenMs → the window was composited first and our
                    //     write landed on top of it. That IS the blink: hand it back.
                    //
                    // Undoing unconditionally here is how every fast-show clean take-over
                    // was lost; ruling "native" at SHOW whenever a write was in flight is
                    // how every one of them became a guaranteed flash instead. Neither
                    // side alone has both facts.
                    // ------------------------------------------------------------------
                    var readyAt = WindowDimmer.ReadyAt(hwnd);
                    var seen = live.ShowSeenMs;
                    if (seen == 0)
                    {
                        // the SHOW handler has not run yet (it is queued behind us, we
                        // posted first); let it run, then apply the same rule
                        Log.Debug($"dim 0x{hwnd:X}: visible at continuation — SHOW handler decides");
                        PostOnHost(DimContinuationGraceMs, () => RecheckDeferredDim(hwnd, createdMs));
                        return;
                    }
                    if (readyAt > seen)
                    {
                        RestoreLateDim(hwnd, live, "late-dim-after-show");
                        return;
                    }
                    Log.Debug($"dim 0x{hwnd:X}: won the race by {seen - readyAt}ms — flying from the dark frame");
                    live.EverShown = true;
                    live.DimOk = true;
                    live.TransitionsSuppressed = true;
                    // Same licence as the SHOW handler: this window is dark, so only a
                    // fact that makes a flight impossible may veto it — never where its
                    // borders are while the app is still resizing itself.
                    if (IsOpenAnimatable(hwnd, WindowDimmer.IsReady(hwnd), out var why))
                    {
                        RememberRect(live, hwnd);
                        StartOpenAnimation(live);
                    }
                    else
                    {
                        live.TakeoverCancelled = true;
                        live.LastSkip = $"native-no-pre-dim ({why})";
                        NativeSkip("native-no-pre-dim", hwnd, why);
                        WindowDimmer.RestoreAsync(hwnd);
                    }
                    return;
                }
                Log.Debug($"dim 0x{hwnd:X}: landed before first show");
                // The SHOW event for this window has a measured habit of never arriving
                // (cold start: half a dozen helper windows are created in the same 30ms
                // and the real one's SHOW is lost in the burst). The dim therefore owns
                // the detection of its own reveal, for EVERY window whose dim landed.
                ArmShowWatch(hwnd);
                CompleteDimChain(rec, DimChainState.Landed, "landed");
            });
        }, urgent: attempt == 0 && prime);
    }


    /// <summary>
    /// The create-dim landed on a window that was already visible, and the SHOW event is
    /// still queued BEHIND this callback. Wait one message turn plus a margin: if the
    /// handler ran, EverShown/Animating/TakeoverCancelled says which way it ruled and we
    /// touch nothing. If it never ran (lost event), hand the window back — an invisible
    /// window with nobody animating it is the worst state there is.
    /// </summary>
    private void RecheckDeferredDim(IntPtr hwnd, long createdMs)
    {
        if (_shuttingDown || !_settings.Enabled) return;
        if (!_records.TryGetValue(hwnd, out var live) || live.CreatedMs != createdMs) return;
        if (live.Animating || live.EverShown) return;      // a handler owns it now
        // A handler DID run and handed the verdict to this write's completion (that is
        // what ShowSeenMs being stamped means). Bailing out here would strip the dim out
        // from under the very hand-off it just started.
        if (live.ShowSeenMs != 0) return;
        if (!WindowDimmer.IsDimmed(hwnd)) return;  // already handed back
        Log.Debug($"dim 0x{hwnd:X}: no SHOW handler within {DimContinuationGraceMs}ms — handing back");
        RestoreLateDim(hwnd, live, "late-dim-after-show");
    }

    private bool IsLayoutRelevant(IntPtr hwnd)
        => _records.ContainsKey(hwnd)
           || (WindowFilter.IsTopLevel(hwnd) && !WindowFilter.IsIgnoredClass(hwnd)
               && WindowFilter.LooksLikeAppWindow(hwnd));

    private void OnObjectShow(IntPtr hwnd, int eventTime)
    {
        if (IsLayoutRelevant(hwnd))
        {
            _layoutDirtyAt = Environment.TickCount64;
            KickTaskbarSnapshot();
        }
        DisarmShowWatch(hwnd);   // the real event arrived; the sweep is no longer needed
        NoteCaptureSurface(hwnd); // BEFORE the ignored-class reject: the overlay IS ignored
        var s = _settings;
        if (_shuttingDown || !s.Enabled) return;

        // IME candidate hosts and shell input UI show/hide on every keystroke burst
        // (116 SHOWs/day for one host measured) — never records, never dims, and the
        // cheap reject keeps the log (and the PruneIfForeign probe per SHOW) quiet.
        if (WindowFilter.IsIgnoredClass(hwnd)) return;

        // a recycled hwnd can carry a stale ledger entry (lost DESTROY) whose restore
        // would write the dead window's style into this one — drop it before trusting
        // any IsDimmed answer below
        WindowDimmer.PruneIfForeign(hwnd);

        // Known window: animate it. The dim is (re)applied below when needed — the
        // watchdog may have released it, or the create-time write may have been refused
        // while the owner was still inside CreateWindowEx.
        if (!_records.TryGetValue(hwnd, out var rec))
        {
            // Unknown window = the CREATE was never a candidate (or was lost). There is
            // no pre-show dim for it by definition, and we must NOT create one now: at
            // SHOW the window is already on screen, so dimming it here is precisely the
            // "appear → vanish → fly" bounce the pure-first rule forbids. Record it —
            // its taskbar button and later gestures still need a record — and let
            // Windows show it.
            var why = "not a candidate window";
            if (!IsCandidate(hwnd) || !IsOpenAnimatable(hwnd, WindowDimmer.IsReady(hwnd), out why))
            {
                Log.Debug($"show skip 0x{hwnd:X}: unknown window ({why})");
                return;
            }
            rec = GetOrAddRecord(hwnd);
            rec.CreatedMs = Environment.TickCount64;
            rec.Tag = $"[{WindowHelpers.GetProcessName(hwnd)}|{WindowHelpers.GetClassName(hwnd)}]";
            if (_watcher.Clicks.TryGetRecentClick(out var click, out _)) rec.Origin = click;
            rec.EverShown = true;
            rec.TakeoverCancelled = true;
            rec.LastSkip = "native-no-pre-dim";
            NativeSkip("native-no-pre-dim", hwnd, "unknown window — no create dim");
            return;
        }
        rec.HiddenByApp = false;
        // A second SHOW while a copy is still in flight is the app calling ShowWindow
        // again; the flight already owns the window and its completion restores it.
        // Returning here is safe *because* Animating implies a completion is coming.
        if (rec.Animating) return;

        // Only the FIRST appearance of a window has an open animation. Apps routinely
        // show a window more than once during startup (Show, SetVisible, Show again), and
        // without this guard each SHOW started its own flight: two copies of the same
        // window flew at once, overlapping at different sizes and positions — measured as
        // 12 open animations for 6 windows. That is what "闪" looked like. Anything after
        // the first show is a plain visibility change, so just make sure it is visible.
        if (rec.EverShown)
        {
            // A cancelled takeover owns its own dim: the late write's continuation puts
            // the window back itself. Restoring here would race it with a second style
            // write into a window the user is already looking at.
            if (rec.DimPending == 0 && !rec.TakeoverCancelled) WindowDimmer.RestoreAsync(hwnd);
            SyncDesired(rec, "show");
            return;
        }

        // THE LICENCE, asked before the verdict: if we are already HOLDING this window
        // at alpha 4 then it is not on screen, so no frame of it can be protected or
        // spoiled by flying it. Measured on PhotoCraft (v0.9.38): the dim had
        // landed before the first show, and this handler still cancelled the take-over
        // 132ms later on a transient "fullscreen" reading and spent 281ms restoring.
        var held = WindowDimmer.IsReady(hwnd);

        if (!IsOpenAnimatable(hwnd, held, out var reason))
        {
            if (reason.StartsWith("cloaked"))
            {
                // UWP cloak dance: the frame window SHOWs while its content is still
                // assembling. A cloaked window cannot flash, so keep the dim (make one
                // if none landed) and let the UNCLOAK hook fly the animation when the
                // app is actually ready — Store apps (计算器/设置/照片) used to pop
                // with no animation 100% of the time on this path.
                rec.PendingDecloak = true;
                if (!WindowDimmer.IsDimmed(hwnd) && rec.DimPending == 0)
                {
                    Interlocked.Increment(ref rec.DimPending);
                    WindowDimmer.HideAsyncPreShow(hwnd, ok => _watcher.Host!.BeginOnHost(() =>
                    {
                        Interlocked.Decrement(ref rec.DimPending);
                        if (!ok) return;
                        // A cloaked window is not on screen, so this dim cannot have flashed
                        // anything. It is still only a HOLD: if the takeover was cancelled
                        // while the write was in flight, give the window back instead of
                        // keeping it invisible for an animation that will never run.
                        if (rec.TakeoverCancelled) { RestoreLateDim(hwnd, rec, "cloaked-dim-cancelled"); return; }
                        rec.DimOk = true;
                        rec.TransitionsSuppressed = true;
                    }));
                }
                Log.Debug($"show 0x{hwnd:X}: cloaked — animation deferred to decloak");
                return;
            }
            // This appearance is native: the window is on screen (or cannot fly at all)
            // and there is nothing to take over.
            //
            // EverShown is deliberately NOT latched here. It used to be, and that turned
            // a single unlucky reading into a permanent verdict for the rest of the
            // window's life: PhotoCraft's 158ms of bounds-settling was read as
            // "fullscreen", and the record then short-circuited every later SHOW at the
            // `if (rec.EverShown)` guard above — including the ones where the create dim
            // had finally landed and a clean take-over was sitting right there waiting.
            // TakeoverCancelled stays, because it is what stops THIS appearance from
            // being re-opened by a duplicate SHOW, the decloak hook or the watchdog. The
            // only path that can still fly this window is `held` — a confirmed alpha-4
            // hold — and that is not a re-opened take-over of a visible window, it is the
            // flight of a window that was never visible in the first place.
            rec.TakeoverCancelled = true;
            rec.LastSkip = $"native-no-pre-dim ({reason})";
            NativeSkip("native-no-pre-dim", hwnd, held ? $"{reason} (after a successful hold)" : reason);
            if (rec.DimPending == 0) WindowDimmer.RestoreAsync(hwnd);
            return;
        }
        // The first moment WE know this window is on screen. Compared with the dim's
        // ReadyMs by the dim's own completion: whichever is earlier decides whether the
        // dim hid the window (clean win) or blinked it (late write).
        //
        // EverShown is deliberately NOT set here any more: the pending-dim branch below
        // hands the decision to the write's completion, and that check ("has anyone
        // claimed this window yet?") reads exactly this flag. Setting it before the
        // verdict is what made every in-flight write look like a late one.
        rec.ShowSeenMs = Environment.TickCount64;

        // ------------------------------------------------------------------
        // PURE-FIRST: exactly two outcomes, and nothing else.
        //
        //   · an OWNED pre-show dim that landed BEFORE this SHOW event → animate;
        //   · anything else → native show, and never start a new dim.
        //
        // The old code had four paths here (already dimmed / race-dim / queued behind a
        // dim / give up). Each could fail on its own, so the same app could animate on
        // one launch and pop on the next — the "sometimes it has an animation, sometimes
        // it does not" this rewrite exists to end. Two of those paths dimmed a window
        // that was ALREADY on screen, which is the one thing a spatial-continuity tool
        // must never do: the user sees the real window, it vanishes, then a copy flies
        // in. No coverage number is worth that frame.
        // ------------------------------------------------------------------

        // "Owned" means the dim's style+alpha write COMPLETED and the ledger still holds
        // it. IsReady, not IsDimmed: the ledger entry is written AHEAD of the cross-process
        // write (that is what makes it crash-recoverable), so an entry can exist while the
        // window is still fully opaque. Deciding on the entry alone is how a visible window
        // got taken over — the frame pure-first exists to prevent.
        if (held)
        {
            // Wrap-safe delta against the CONFIRMED write time (not the ledger stamp):
            // AtMs is when the write started, so a slow write would look like it landed
            // earlier than it did and be mis-read as a clean win.
            var dimDelta = (int)WindowDimmer.ReadyAt(hwnd) - eventTime;
            if (dimDelta > 0)
            {
                RestoreLateDim(hwnd, rec, "late-dim-after-show");
                return;
            }
            rec.DimOk = true;
            rec.TransitionsSuppressed = true;
            rec.EverShown = true;
            Log.Debug($"show 0x{hwnd:X}: clean take-over — owned pre-show dim "
                      + $"{-dimDelta}ms before the event");
            RememberRect(rec, hwnd);
            StartOpenAnimation(rec);
            return;
        }

        // No owned dim. If a write is still in flight, this handler is NOT the one that
        // decides — see below.
        // A write is still coming while the chain is active — including its backoff gap.
        var pending = rec.DimPending > 0 || rec.DimChain.IsActive
                      || WindowDimmer.IsHideInProgress(hwnd)
                      || WindowDimmer.IsWriting(hwnd);
        if (pending)
        {
            // ------------------------------------------------------------------
            // DO NOT RULE HERE. This used to latch TakeoverCancelled and declare the
            // window native the instant a write was in flight. The write then landed
            // (it was already in flight, so it always lands), we restored it, and the
            // user saw the window appear → vanish → appear. That is the "闪一下" —
            // and it was GUARANTEED, not intermittent, on exactly the apps that show
            // their window fastest (Chromium family, WinUI).
            //
            // The completion has one fact this handler does not: its own ReadyMs. And
            // this handler has one fact the completion does not: ShowSeenMs, the first
            // moment the window was known visible. If ReadyMs <= ShowSeenMs the write
            // completed while nobody could see the window — a clean win, animate it.
            // If ReadyMs > ShowSeenMs the window was composited first — honest native,
            // hand it back. One decision point, two facts, no guessing.
            // ------------------------------------------------------------------
            rec.LastSkip = "pending-dim-handoff";
            Log.Debug($"show 0x{hwnd:X}: dim write in flight — the write's completion decides");
            // A lost completion must not leave the window dark: same bounded recheck the
            // create path uses. It only acts when nobody claimed the window by then.
            var genAtShow = rec.Gen;
            PostOnHost(DimHandoffGraceMs, () =>
            {
                if (rec.Gen != genAtShow || rec.Animating || rec.EverShown) return;
                // The write's own completion may already have ruled (and be restoring
                // right now): TakeoverCancelled is set by RestoreLateDim. Without this
                // the timeout posts a SECOND restore for the same window — two "open
                // native" lines 400ms apart and two cross-proc writes where one is
                // enough.
                if (rec.TakeoverCancelled) return;
                if (!WindowDimmer.IsDimmed(hwnd))
                {
                    // The dim never landed, or it was undone on its own lane because the
                    // window became visible during the write. Nothing claimed this window
                    // and nothing is coming — close the state machine HERE.
                    rec.TakeoverCancelled = true;
                    rec.EverShown = true;
                    rec.LastSkip = "native-pending-dim";
                    NativeSkip("native-pending-dim", hwnd, "pending dim never landed before show");
                    return;
                }
                RestoreLateDim(hwnd, rec, "dim-handoff-timeout");
            });
            return;
        }
        // An entry that is neither READY nor still being WRITTEN can only be an orphan
        // from crash recovery: RecoverFromDisk materialises the ledger with ReadyMs=0 and
        // Writing=false. If we latch EverShown below without handing it back, this window
        // is at alpha 4, the handler never runs for it again (line 591 sees EverShown), and
        // the only rescue left is the watchdog 1.5s later — measured as "点了任务栏，窗口
        // 半天不出来". Not counted as late-dim: nothing of ours landed after this show.
        if (WindowDimmer.IsDimmed(hwnd)) WindowDimmer.RestoreAsync(hwnd);
        rec.TakeoverCancelled = true;
        rec.EverShown = true;
        rec.LastSkip = "native-no-pre-dim";
        NativeSkip("native-no-pre-dim", hwnd, "no pre-show dim");
    }

    /// <summary>
    /// The window became visible without a pre-show dim, or the dim landed after the
    /// SHOW event was emitted. Either way the user has seen (or is seeing) the real
    /// window, so the takeover is cancelled and the only remaining job is to give the
    /// window back — VERIFIED, not assumed: the restore core reads the style/alpha back,
    /// and a false answer leaves the ledger entry to the watchdog instead of pretending
    /// the window is fine. An unverified restore that silently failed is an invisible
    /// window with no copy covering it, the worst outcome of all.
    /// </summary>
    private void RestoreLateDim(IntPtr hwnd, WindowRecord rec, string why)
    {
        rec.TakeoverCancelled = true;
        rec.DimOk = false;
        rec.LastSkip = why;
        DisarmShowWatch(hwnd);   // nobody is waiting for this window's reveal any more
        NativeSkip(why, hwnd, "dim landed after the show event");
        WindowDimmer.RestoreAsync(hwnd, ok =>
        {
            if (!ok) Log.Debug($"late-dim 0x{hwnd:X}: restore not confirmed — watchdog owns it");
        });
    }

    /// <summary>
    /// Counts every first-show deliberately left to Windows, split by WHY. These three
    /// numbers are the field evidence for the pure-first trade:
    ///   native-no-pre-dim    — the create dim never landed (fix the create path);
    ///   native-pending-dim   — writes queued behind a busy owner (fix the lane);
    ///   late-dim-after-show  — must stay at zero: every occurrence is a frame the user
    ///                          could have seen, and no animation is worth it.
    /// </summary>
    private void NativeSkip(string reason, IntPtr hwnd, string detail)
    {
        switch (reason)
        {
            case "native-no-pre-dim": Interlocked.Increment(ref _nativeNoPreDim); break;
            case "native-pending-dim": Interlocked.Increment(ref _nativePendingDim); break;
            case "late-dim-after-show": Interlocked.Increment(ref _nativeLateDim); break;
        }
        if (detail.Contains("iconic", StringComparison.OrdinalIgnoreCase))
            Interlocked.Increment(ref _iconicNative);
        // One counter for four unrelated problems. `fullscreen`, `iconic`, `rect too
        // small` and "the write was refused" all landed in native-no-pre-dim, so the
        // session summary reported a single number whose causes have OPPOSITE fixes:
        // a take-over lost to a transient fullscreen reading is a verdict bug (v0.9.39),
        // one lost because the create dim never landed is a lane bug. Splitting the
        // bucket by the reason word is what makes the summary readable without a
        // --verbose log: `reasons[native-no-pre-dim:fullscreen=0]` is an assertion.
        var bucket = reason;
        if (reason == "native-no-pre-dim")
        {
            var sp = detail.IndexOf(' ');
            bucket = reason + ":" + (sp > 0 ? detail[..sp] : detail);
        }
        _nativeSkipByReason.AddOrUpdate(bucket, 1, (_, v) => v + 1);
        Log.Info($"open native 0x{hwnd:X} [{reason}] [{WindowHelpers.GetProcessName(hwnd)}|{WindowHelpers.GetClassName(hwnd)}] {detail}");
    }

    /// <summary>
    /// UWP decloak: the frame window showed cloaked (see the cloaked branch in
    /// OnObjectShow), the dim is sitting on it, and now the app is actually ready —
    /// fly the open animation from the recorded click. The window is at alpha 4, so
    /// even a late detection cannot flash.
    /// </summary>
    private void OnObjectUncloak(IntPtr hwnd)
    {
        if (_shuttingDown || !_settings.Enabled) return;
        if (!_records.TryGetValue(hwnd, out var rec) || !rec.PendingDecloak) return;
        if (rec.Animating || rec.EverShown || rec.TakeoverCancelled)
        {
            rec.PendingDecloak = false;
            return;
        }
        rec.ShowSeenMs = Environment.TickCount64;
        if (!WindowDimmer.IsReady(hwnd))
        {
            // The dim is still in flight (including its retry backoff): keep PendingDecloak
            // so the write's completion / show-watch can still fly when it lands.
            if (rec.DimPending > 0 || rec.DimChain.IsActive
                || WindowDimmer.IsHideInProgress(hwnd) || WindowDimmer.IsWriting(hwnd))
            {
                Log.Debug($"show 0x{hwnd:X}: decloaked while the dim write is still in flight — waiting");
                return;
            }
            rec.PendingDecloak = false;
            Log.Debug($"decloak 0x{hwnd:X}: without a ready dim");
            rec.EverShown = true;
            rec.TakeoverCancelled = true;
            rec.LastSkip = "decloak-without-dim";
            NativeSkip("native-no-pre-dim", hwnd, "decloak without dim");
            return;
        }
        // Uncloak is NOT a licence to skip the flight vetoes: honour fullscreen/iconic/
        // invisible like the SHOW and completion paths do.
        if (!IsOpenAnimatable(hwnd, WindowDimmer.IsReady(hwnd), out var decloakWhy))
        {
            rec.PendingDecloak = false;
            RestoreLateDim(hwnd, rec, $"native-no-pre-dim ({decloakWhy})");
            return;
        }
        rec.PendingDecloak = false;
        rec.EverShown = true;
        rec.DimOk = true;
        rec.TransitionsSuppressed = true;
        RememberRect(rec, hwnd);
        Log.Debug($"show 0x{hwnd:X}: decloaked — flying deferred animation");
        StartOpenAnimation(rec);
    }

    private void OnObjectHide(IntPtr hwnd)
    {
        if (IsLayoutRelevant(hwnd))
        {
            _layoutDirtyAt = Environment.TickCount64;
            KickTaskbarSnapshot();
        }
        ReleaseCaptureSurface(hwnd);
        if (!_records.TryGetValue(hwnd, out var rec)) return;
        SyncDesired(rec, "hide");

        // A HIDE is also how Windows reports a window going iconic. For a minimize
        // gesture that is the moment the primed copy exists FOR — tearing it down here
        // is what made every minimize fall back to "copy up, gone, native collapse".
        if (!rec.Minimized) AbortPrimedCopy(rec);

        var ownMinimize = rec.FlightKind == FlightMinimize
                          && (rec.Minimized || NativeMethods.IsIconic(hwnd));
        if (!ownMinimize)
        {
            // A HIDE that is not our minimize is the APP hiding itself. A landing must
            // never show it back: remember it, cancel the hand-over, drop cover/copy.
            var hiddenByApp = !NativeMethods.IsIconic(hwnd) && !rec.Minimized;
            if (hiddenByApp)
            {
                rec.HiddenByApp = true;
                if (rec.Landing)
                {
                    Log.Debug($"landing 0x{hwnd:X}: app hid the window during the hand-over — landing cancelled");
                    rec.LandingGen++;
                    var lt = rec.LandingThumb;
                    var lr = rec.LandingRelease;
                    rec.Landing = false;
                    rec.LandingThumb = IntPtr.Zero;
                    rec.LandingSpec = null;
                    rec.LandingRelease = null;
                    if (lt != IntPtr.Zero) _engine.Unregister(lt);
                    try { lr?.Invoke(); } catch { }
                    try { _watcher.Host?.ClearFreeze(hwnd); } catch (ObjectDisposedException) { }
                }
            }
            if (rec.Animating)
            {
                _engine.Cancel(rec.AnimId);
                rec.Animating = false;
                rec.FlightKind = FlightNone;
                rec.OpenSpec = null;
            }
        }
        if (rec.DimPending == 0) WindowDimmer.RestoreAsync(hwnd);
        PublishRoutes();
    }

    private void OnObjectDestroy(IntPtr hwnd)
    {
        if (IsLayoutRelevant(hwnd))
        {
            _layoutDirtyAt = Environment.TickCount64;
            KickTaskbarSnapshot();
        }
        DisarmShowWatch(hwnd);
        ReleaseCaptureSurface(hwnd);
        _records.TryRemove(hwnd, out var rec);
        WindowDimmer.RestoreAsync(hwnd); // no-op unless dimmed; keeps the dim map clean

        if (rec == null) return;
        // Any continuation still holding this record must stop touching the window: the
        // hwnd value can be handed to a brand-new window within milliseconds.
        unchecked { rec.Gen++; }
        var tag = rec.Tag;
        var verdict = rec.EverAnimated
            ? "animated"
            : rec.EverShown ? $"SHOWN but not animated ({rec.LastSkip})"
            : $"never shown ({rec.LastSkip})";
        Log.Debug($"lifecycle 0x{hwnd:X} {tag}: {verdict}");
        AbortPrimedCopy(rec);
        if (rec.LandingSpec != null || rec.Landing || rec.LandingThumb != IntPtr.Zero || rec.LandingRelease != null)
        {
            var lt = rec.LandingThumb;
            var lr = rec.LandingRelease;
            rec.LandingGen++;
            rec.Landing = false;
            rec.LandingThumb = IntPtr.Zero;
            rec.LandingSpec = null;
            rec.LandingRelease = null;
            if (lt != IntPtr.Zero && _engine.IsRegistered(lt)) _engine.Unregister(lt);
            try { lr?.Invoke(); } catch { /* flight release is idempotent */ }
        }
        try { _watcher.Host?.ClearFreeze(hwnd); } catch (ObjectDisposedException) { }
        if (rec.Animating)
        {
            _engine.Cancel(rec.AnimId);
            rec.Animating = false;
            rec.FlightKind = FlightNone;
            rec.OpenSpec = null;
        }
        PublishRoutes();
    }

    /// <summary>Runs on the RectCache thread — keep it cheap and thread-safe.</summary>
    private void OnRectChanged(IntPtr hwnd)
    {
        // a parked copy is a STATIC picture: if the window moves, the copy would be left
        // behind in the vacated area (a ghost that follows a drag), so it goes
        //
        // NOT from this thread. OnRectChanged runs on the RectCache thread while
        // _parkedHwnd/_parkedThumb belong to the watcher, and this fires on the
        // LOCATIONCHANGE a window emits WHILE IT IS BEING MINIMISED — usually before
        // MINIMIZESTART. Calling UnparkCopy (→ DwmUnregisterThumbnail) here raced the
        // minimize flight that had just adopted that very thumbnail: measured as one frame
        // of desktop and then the copy re-registering and flying out again ("跳闪"), and as
        // a Play() over a handle DWM had already recycled ("闪断").
        if (_parkedHwnd == hwnd)
            _watcher.Host?.BeginOnHost(() =>
            {
                if (_parkedHwnd != hwnd) return;                                  // re-parked or already gone
                if (_records.TryGetValue(hwnd, out var live)
                    && (live.Animating || live.Primed || live.Landing)) return;   // a flight adopted it
                if (_parkWanted == hwnd) return;                                 // gesture in progress
                UnparkCopy();
            });
        if (!_records.TryGetValue(hwnd, out var rec)) return;
        if (!_rects.TryGetBoth(hwnd, out var rect, out var visible) || !rect.IsValid) return;
        // An ICONIC window's live rect is the -32000 sentinel. It is "valid" by size, so
        // storing it made the next restore fly to it (see DRect.IsOnScreen). LOCATIONCHANGE
        // fires on minimize, so this is not a rare event — Electron announces it twice.
        if (NativeMethods.IsIconic(hwnd)) return;
        rec.LastRect = rect;

        // the copy is a picture of the VISIBLE window; every animation rectangle must
        // live in that space. The cache stores both spaces now, so this costs nothing —
        // it used to be a DWM query per move, and a fallback to the full rect (11px/side
        // too big at 150%) whenever that query came back empty.
        if (visible.IsOnScreen) rec.LastVisibleRect = visible;

        // apps resize/reposition themselves during startup: keep the flying copy on
        // target. Local reference: the watcher nulls OpenSpec on completion, and a
        // check-then-dereference race would NRE this thread
        // Only a flight whose TARGET is the window's own rectangle may be re-aimed here.
        // A minimize flight aims at the taskbar icon, and OnMinimizeStart stores that spec
        // in the same field: a LOCATIONCHANGE still in the queue at that moment used to
        // rewrite the target back to the window's own (large) rectangle, so the copy flew
        // halfway out, turned around, or vanished ("闪现/中途弹回").
        var spec = rec.OpenSpec;
        if (spec != null && rec.FlightKind is FlightOpen or FlightRestore)
            spec.To = visible.IsValid ? visible : rect;
    }

    /// <summary>Watcher thread only — both the writer and every reader live there.</summary>
    private void OnForeground(IntPtr hwnd)
    {
        if (hwnd == _currentFg) return;
        _currentFg = hwnd;
        // published for the hook thread — see _foregroundClass. Both reads are cheap
        // win32k lookups (no message is sent to the target), which is why they can live
        // here and must NOT live in the hook callback. Guarded because this runs inside a
        // WinEvent callback: a throw here would abort the rest of the foreground handling
        // (rect memory + pre-park) for a window that is perfectly fine.
        try
        {
            _foregroundClass = WindowHelpers.GetClassName(hwnd);
            _foregroundProcess = WindowHelpers.GetProcessName(hwnd);
        }
        catch (Exception ex) { Log.Debug($"foreground identity read failed: {ex.Message}"); }

        // A window that was ALREADY open when WinMotion started (or one that was just
        // restored from a state we never animated) has no recorded rectangle. Its first
        // minimize then fails the "where does it start" lookup — the live query returns
        // the -32000 sentinel because the window is already iconic by the time the event
        // reaches us — and the whole gesture falls back to the native animation. This is
        // literally the "有的窗口没有动画，点第二次又有了" report.
        //
        // FOREGROUND is the one moment the rectangle is guaranteed to be valid and
        // un-minimized, so remember it here.
        var fgRec = GetOrAddRecord(hwnd);
        fgRec.LastForegroundMs = Environment.TickCount64;
        SyncDesired(fgRec, "foreground");
        RememberRect(fgRec, hwnd);

        WarmTaskbarAnchor(hwnd);
        // Pre-place the copy the moment a window becomes foreground — NOT only on hover.
        //
        // The hover path only covers a user who moves the pointer onto the caption button
        // or the taskbar icon and then clicks. A fast click (or a keyboard minimize) had
        // no copy standing behind the window, so the flight could only start one
        // composition AFTER the window vanished: a single frame of desktop showing
        // through. That is the "有时候闪一下，有时候不闪" — whether it flashed depended
        // on where the pointer had been a moment earlier.
        //
        // Parking here makes it unconditional: the copy is behind the window (invisible,
        // it cannot cover the window's own menus), lives until the window moves, and is
        // adopted as-is by the next minimize.
        ApplyPark(hwnd);
        PublishRoutes();
    }

    // ------------------------------------------------------------- animations

    /// <summary>When the last taskbar press happened, across ALL windows — the cadence
    /// the user is clicking at is a property of the session, not of one icon.</summary>

    /// <summary>
    /// The window of the most recent press we OWNED (swallowed), as opposed to merely
    /// counted.
    ///
    /// <see cref="GestureSeq"/> advances on every left button down anywhere, so a landing
    /// could never tell "the user clicked this same icon again" (an interrupt — they still
    /// want this window) from "the user moved on to another window" (hands off). It treated
    /// both as "moved on", and the foreground half of the raise was skipped: measured as
    /// 10 `raise … z-order only` lines in one session, i.e. restored windows that were
    /// stacked correctly but never activated (grey title bar — "层级还是不对").
    /// </summary>
    private volatile RouteRow[] _routes = Array.Empty<RouteRow>();
    private long _pressSeq;
    private IntPtr _pressTarget;
    private int _lastPressX, _lastPressY;
    private long _lastPressMs;
    private long _layoutDirtyAt;
    private long _staleRoutingNative;
    private long _selfReqSeq;

    /// <summary>
    /// A screen-capture surface is on screen (Win+Shift+S, snipping tool), until this
    /// timestamp. Written on the watcher thread from window events, read on the hook
    /// thread — hence volatile, and a timestamp rather than a bool so a missed HIDE
    /// cannot disable WinMotion for the rest of the session.
    ///
    /// WHY A SESSION FLAG AND NOT A LOOKUP
    /// -----------------------------------
    /// The overlay is WS_EX_NOACTIVATE: it never becomes the foreground window, so asking
    /// "who is in front" answers the app that was in front BEFORE the hotkey. Checking
    /// the class under the pointer covers the selection area but not the edge cases that
    /// matter — a press that starts on the taskbar strip, a child/input-site window, a
    /// build whose overlay class is a generic XAML host. The cost of being wrong is the
    /// user's selection rectangle: the press gets owned, the down is replayed at the
    /// CURRENT point, and the rubber band starts wherever the pointer had already moved.
    /// Standing the whole press path down while a capture surface exists is the only
    /// version of this that cannot be defeated by geometry.
    /// </summary>
    private long _captureActiveUntilMs;
    private IntPtr _captureHwnd;

    private IntPtr _pendingHwnd;
    private DRect _pendingButton;
    private bool _pendingGroup;

    private const int LaunchRingSize = 8;
    private LaunchIntent[] _launchRing = Array.Empty<LaunchIntent>();
    private long _launchSeq;

    // Claim anchor of the press target for the pending click (hook thread writes; watcher
    // reads on release through the record).
    private long _pressAnchorTick;

    /// <summary>
    /// Every left press the user makes, counted. A raise of a window's z-order is only
    /// allowed while the gesture that caused it is still the newest one: if the user has
    /// pressed anything since, they are looking somewhere else and bringing the old
    /// window forward would put it ON TOP of what they just opened. That is the exact
    /// "点 B 打开，B 却跑到 A 下面" report: A's landing continuation ran after B had
    /// become foreground and called SetWindowPos(HWND_TOP) on A.
    /// </summary>
    private long _gestureSeq;
    private long GestureSeq => Volatile.Read(ref _gestureSeq);

    /// <summary>Lifetime of an intent whose window can be PROVEN to postdate the press.
    /// Longer than any cold start we care about; short enough that a stale intent cannot
    /// outlive the user's attention.</summary>
    private const int LaunchIntentMaxMs = 30_000;

    /// <summary>Lifetime for the no-evidence case (a press on an already-open window).
    /// Short on purpose: nothing ties it to the window except recency.</summary>
    private const int LaunchOriginMs = 2500;

    /// <summary>How long the create-dim continuation waits for the SHOW handler to make
    /// the late-vs-won decision before it gives the window back itself. Covers a lost
    /// SHOW event without leaving the window dark for the 60s "never shown" hold.</summary>
    private const int DimContinuationGraceMs = 60;

    /// <summary>How long a dim whose write was in flight at SHOW may take before the
    /// handler hands the window back itself. Long enough for one cross-process write to
    /// finish, short enough that a wedged lane cannot leave the window dark.</summary>
    private const int DimHandoffGraceMs = 400;

    /// <summary>Where the last resolved anchor came from. Watcher thread only; it exists
    /// so a log line can answer "why did it grow out of THERE" without guessing —
    /// `taskbar-press` is the only value that means "the icon the user clicked".</summary>
    private string AnchorSource = "none";

    /// <summary>The MEASURED rectangle behind <see cref="AnchorSource"/>, when there is
    /// one (a desktop item). Empty for a bare press point — the caller must then use an
    /// icon-sized seed and say it is an estimate.</summary>
    private DRect AnchorRect;

    /// <summary>Label of the desktop item / taskbar button the anchor came from, for the
    /// log line only ("why did it grow out of THERE" answered with a name).</summary>
    private string AnchorName = "";

    // First shows left to Windows, split by reason (see NativeSkip). Reported once at
    // shutdown so a field log answers "how often does pure-first actually fall back?"
    // without anyone having to count log lines.
    private long _nativeNoPreDim;
    private long _nativePendingDim;
    private long _nativeLateDim;
    private long _openAnimated;
    private long _openLanded;
    private long _openCancelled;
    private long _iconicNative;
    /// <summary>Same fall-backs, bucketed by WHY (reason, or reason:detail-word for
    /// native-no-pre-dim). Printed in the shutdown summary so a single line can assert
    /// "fullscreen=0" without --verbose.</summary>
    private readonly ConcurrentDictionary<string, int> _nativeSkipByReason = new();

    /// <summary>
    /// Landings whose DWM transition suppression had to be lifted by the watchdog instead
    /// of by the landing itself. This is a REGRESSION METER, not a statistic: the landing
    /// owns the flag and hands it back 160ms after the reveal; only a broken ownership
    /// test makes the 1s sweep do it. It read 11/11 while the freeze branch still gated
    /// its lift on `flight.IsDone` — every one of those windows spent 244-836ms unable to
    /// play its own minimize/restore animation, which the user feels as the next dock
    /// click being a hard cut. Must be 0 in a healthy session.
    /// </summary>
    private long _transitionsLiftedByWatchdog;

    /// <summary>
    /// Hand-overs that reached <see cref="RescueWarnAttempts"/> without the window ever
    /// accepting a restore. The copy is still standing and the window is unusable, so this
    /// is a HARD failure counter, not a statistic: it must be 0, and it was invisible
    /// before — 17 `reveal … still not visible` errors across 11-13 and 11-15 belonged to
    /// one HWND and never appeared in any summary.
    /// </summary>
    private long _landingRescueStuck;

    /// <summary>
    /// Hook thread. Must be PURE MEMORY: no UIA, no GetWindowText, no DWM call, no
    /// logging. Windows delivers low-level hook callbacks on one thread and serialises
    /// every pointer event in the system behind them, so any cross-process call here is
    /// felt as a sticky cursor — and under load it also made the decision itself
    /// non-deterministic, which is exactly why the interruption "sometimes worked and
    /// sometimes did not". The table lookup below costs nanoseconds and never blocks.
    ///
    /// Two gestures arrive on this same click:
    ///   • window is iconic  -> RESTORE. The click is swallowed so Explorer cannot turn
    ///     the window on before our copy has grown over it.
    ///   • window is on screen -> MINIMIZE. The click passes through; we only suppress
    ///     DWM's own genie (off-thread) and let Explorer do the minimize.
    /// </summary>
    /// <summary>
    /// Hook thread, on mouse-DOWN. Returns true when WinMotion takes the gesture, which
    /// means the tracker swallows BOTH the press and its release.
    ///
    /// Why both and not just the release: a press that reaches Explorer and then never gets
    /// a release leaves the shell holding a capture it cannot drop — the taskbar button
    /// stays pressed, the icon keeps following the cursor after the user let go, and only
    /// another click clears it. That was measured, and it is why this contract is
    /// all-or-nothing.
    ///
    /// What is decided here is only the CANDIDATE. The gesture itself runs on release,
    /// because that is when a taskbar commits a click and the first moment "click" and
    /// "drag" are physically different things. If the pointer travels past the shell's own
    /// drag threshold, the tracker hands the whole gesture to Explorer and calls
    /// <see cref="OnPressHandedOff"/> — the icon drags, and nothing here ever runs.
    /// </summary>
    /// <summary>
    /// Foreground windows whose drag gesture is not ours to take: screen-capture tools.
    /// Matched by process (covers the Win10/Win11 tools and the two that are common
    /// enough to meet in the wild) and by class (the Windows snipping overlay publishes a
    /// class, not always an obvious process name). Being wrong here costs an animation,
    /// never a click — the safe direction.
    /// </summary>
    private static bool IsCaptureTool(string process, string cls)
    {
        if (LooksLikeCaptureClass(cls)) return true;
        if (process.Equals("SnippingTool", StringComparison.OrdinalIgnoreCase)
            || process.Equals("ScreenSketch", StringComparison.OrdinalIgnoreCase)
            || process.Equals("ScreenClippingHost", StringComparison.OrdinalIgnoreCase)
            || process.Equals("Snipaste", StringComparison.OrdinalIgnoreCase)
            || process.Equals("PixPin", StringComparison.OrdinalIgnoreCase)) return true;

        // The cached foreground pair above is refreshed by EVENT_SYSTEM_FOREGROUND and
        // nothing else, and the Win11 snipping overlay is WS_EX_NOACTIVATE — it never
        // becomes foreground. A press that landed on the overlay was therefore judged
        // against whichever app had been in front a moment earlier, the press was taken
        // over, and HandOffToShell replayed the down at the CURRENT point: the rubber band
        // started at the wrong corner (and for a one-shot press, nowhere at all). Ask the
        // window under the pointer instead. WindowFromPoint and GetClassNameW are win32k
        // reads that put no message on the target's queue, so they are safe where this
        // runs — on the hook thread, which is the session's serial mouse queue.
        return CaptureClassUnderPointer();
    }

    /// <summary>
    /// Class-name match for screen-capture surfaces. Prefix-based on purpose: the snipping
    /// overlay's class has changed spelling across Windows builds (SnipOverlayRootWindow,
    /// SnipOverlayHost, … measured on Win11 26100), and an exact list is how the first gap
    /// appeared. Deliberately NOT matched: "XamlWindow", which is every WinUI app.
    /// </summary>
    private static bool LooksLikeCaptureClass(string cls)
    {
        if (string.IsNullOrEmpty(cls)) return false;
        if (cls is "ScreenClippingHost" or "SnippingTool" or "ScreenClipper") return true;
        return cls.StartsWith("SnipOverlay", StringComparison.OrdinalIgnoreCase)
               || cls.StartsWith("ScreenClipping", StringComparison.OrdinalIgnoreCase)
               || cls.StartsWith("SnippingOverlay", StringComparison.OrdinalIgnoreCase);
    }

    private static bool CaptureClassUnderPointer()
    {
        try
        {
            if (!NativeMethods.GetCursorPos(out var p)) return false;
            var under = NativeMethods.WindowFromPoint(p);
            if (under == IntPtr.Zero) return false;
            if (LooksLikeCaptureClass(NativeMethods.GetClassName(under))) return true;
            // The overlay hosts XAML/input-site CHILDREN, and WindowFromPoint answers the
            // child. Walking to the root is what makes the prefix match actually hit —
            // without it the guard was dead exactly where it was needed.
            var root = NativeMethods.GetAncestor(under, NativeMethods.GA_ROOT);
            return root != IntPtr.Zero && root != under
                   && LooksLikeCaptureClass(NativeMethods.GetClassName(root));
        }
        catch
        {
            return false;   // never let a probe on the hook thread decide a press
        }
    }

    /// <summary>
    /// Is the pointer ACTUALLY over the taskbar right now?
    ///
    /// <see cref="TaskbarLocator.TryGetButtonAt"/> is a pure cache lookup: it answers from
    /// the last snapshot's rectangles and never asks what is on screen. That is fine until
    /// something covers the taskbar — and the one thing that reliably does is the snip
    /// overlay, which is `WS_EX_NOACTIVATE` (so it never becomes foreground and the cached
    /// foreground stays on the previous app) and whose class on Windows 11 is
    /// `Windows.UI.Core.CoreWindow` (so the name table does not match either). All three
    /// guards therefore miss, the cached rectangle hits, the press is swallowed, and the
    /// click tracker later replays a synthesized LEFT DOWN at the CURRENT cursor position —
    /// which is why a snip started near the taskbar selects from the wrong origin, or
    /// selects nothing at all.
    ///
    /// This check is a win32k read on the hook thread, exactly like
    /// <see cref="CaptureClassUnderPointer"/> which already runs there. The parent walk
    /// (not GA_ROOT) is deliberate: XAML taskbar buttons are children of the tray window,
    /// while a hovering tooltip is its own root — going straight to the root would reject
    /// legitimate presses under a tooltip.
    ///
    /// Failure direction is native: a wrong `false` costs one animation, a wrong `true`
    /// costs the user's screenshot.
    /// </summary>
    private static bool IsPressReallyOnTaskbar(DPoint pt)
    {
        try
        {
            var under = NativeMethods.WindowFromPoint(new NativeMethods.POINT
            {
                X = (int)pt.X,
                Y = (int)pt.Y,
            });
            if (under == IntPtr.Zero) return false;
            var h = under;
            for (var i = 0; i < 8 && h != IntPtr.Zero; i++)
            {
                var cls = NativeMethods.GetClassName(h);
                if (cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return true;
                h = NativeMethods.GetAncestor(h, NativeMethods.GA_PARENT);
            }
            return false;
        }
        catch
        {
            return false;   // never let a probe on the hook thread decide a press
        }
    }

    /// <summary>How long a capture surface keeps the press path standing down if its HIDE
    /// or DESTROY never arrives. The failure mode is "no animation for a while", never
    /// "dead clicks": the path returns false, i.e. exactly what Windows would do.</summary>
    private const long CaptureSessionMs = 8000;

    /// <summary>Watcher thread: a capture surface appeared (or an unrelated window did).</summary>
    private void NoteCaptureSurface(IntPtr hwnd)
    {
        if (!LooksLikeCaptureClass(WindowHelpers.GetClassName(hwnd)))
        {
            // a window that is NOT a capture surface recycled the handle we were tracking
            if (_captureHwnd == hwnd) ReleaseCaptureSurface(hwnd);
            return;
        }
        _captureHwnd = hwnd;
        Interlocked.Exchange(ref _captureActiveUntilMs, Environment.TickCount64 + CaptureSessionMs);
        Log.Debug($"capture 0x{hwnd:X}: '{WindowHelpers.GetClassName(hwnd)}' is on screen "
                  + "— the press path stands down");
    }

    /// <summary>Watcher thread: the capture surface went away.</summary>
    private void ReleaseCaptureSurface(IntPtr hwnd)
    {
        if (_captureHwnd != hwnd) return;
        _captureHwnd = IntPtr.Zero;
        // a short tail so the release of the gesture still in flight is not swallowed
        Interlocked.Exchange(ref _captureActiveUntilMs, Environment.TickCount64 + 250);
        Log.Debug($"capture 0x{hwnd:X}: gone — press path resumed");
    }

    private void AppendLaunch(LaunchIntent intent)
    {
        var old = _launchRing;
        var len = Math.Min(old.Length + 1, LaunchRingSize);
        var next = new LaunchIntent[len];
        var firstOld = old.Length + 1 - len;
        for (var i = 0; i < len - 1; i++) next[i] = old[firstOld + i];
        next[len - 1] = intent;
        Volatile.Write(ref _launchRing, next);
    }

    private bool OnPressStarted(DPoint pt)
    {
        // HOOK THREAD. Pure memory + win32k reads only: no record reads, no DWM, no UIA.
        if (_shuttingDown) return false;
        var s = _settings;
        if (!s.Enabled) return false;

        if (Environment.TickCount64 < Volatile.Read(ref _captureActiveUntilMs))
        {
            Log.Debug($"press ({pt.X:F0},{pt.Y:F0}): capture session active — native");
            return false;
        }

        // Every press advances the sequence and records its point/target. Raise/claim
        // decisions compare these against the gesture that started a flight.
        var seq = Interlocked.Increment(ref _gestureSeq);
        Volatile.Write(ref _pressSeq, seq);
        var now64 = Environment.TickCount64;
        Volatile.Write(ref _lastPressX, (int)pt.X);
        Volatile.Write(ref _lastPressY, (int)pt.Y);
        Volatile.Write(ref _lastPressMs, now64);
        var under = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = (int)pt.X, Y = (int)pt.Y });
        var root = under != IntPtr.Zero ? NativeMethods.GetAncestor(under, NativeMethods.GA_ROOT) : IntPtr.Zero;
        var pressRoot = root != IntPtr.Zero ? root : under;
        Volatile.Write(ref _pressTarget, pressRoot);

        // ---- launch intent ring (only launch surfaces are eligible) ----
        var onTaskbar = IsPressReallyOnTaskbar(pt);
        var onDesktop = !onTaskbar && PressIsOnDesktop(pt);
        var shellSurface = !onTaskbar && !onDesktop && pressRoot != IntPtr.Zero
                           && (WindowFilter.IsIgnoredClass(pressRoot)
                               || WindowHelpers.GetClassName(pressRoot) is "Progman" or "WorkerW"
                               or "SHELLDLL_DefView" or "SysListView32");
        var eligible = onTaskbar || onDesktop || shellSurface;

        var ring = _launchRing;
        var prev = ring.Length > 0 ? ring[^1] : null;
        var dragX = Math.Max(4, NativeMethods.GetSystemMetrics(NativeMethods.SM_CXDRAG));
        var dragY = Math.Max(4, NativeMethods.GetSystemMetrics(NativeMethods.SM_CYDRAG));
        var isDbl = eligible && prev != null
                    && now64 - prev.Tick64 <= (long)NativeMethods.GetDoubleClickTime()
                    && Math.Abs(prev.Point.X - pt.X) <= dragX
                    && Math.Abs(prev.Point.Y - pt.Y) <= dragY
                    && prev.OnTaskbar == onTaskbar;
        if (eligible && !isDbl)
        {
            var intent = new LaunchIntent
            {
                Point = pt,
                Tick64 = now64,
                OnTaskbar = onTaskbar,
                Seq = Interlocked.Increment(ref _launchSeq),
                LastPressSeq = seq,
                PressKind = onTaskbar ? "taskbar" : onDesktop ? "desktop" : "shell",
                ForegroundAtPress = NativeMethods.GetForegroundWindow(),
                SnapshotAtMs = TaskbarLocator.SnapshotAtMs,
            };
            if (!intent.OnTaskbar && onDesktop) intent.DesktopListView = TaskbarLocator.DesktopListViewHwnd();
            AppendLaunch(intent);
            if (onDesktop) ProbeDesktopItem(intent);
        }
        else if (eligible && isDbl && prev != null)
        {
            // Second press of a double-click: merge into the same intent (update time and
            // press sequence), never create a second intent and never re-probe.
            prev.LastPressSeq = seq;
            prev.Tick64 = now64;
            prev.Point = pt;
        }
        // Clicks inside an application are NOT launch surfaces: they never enter the
        // ring and never overwrite the press that actually launched a window.

        _pendingHwnd = IntPtr.Zero;
        _pendingGroup = false;

        if (s.MinimizeRestoreMode != AppSettings.ModeWinmotion) return false;
        if (NativeMethods.AnyModifierDown()) return false;
        if (IsCaptureTool(_foregroundProcess, _foregroundClass))
        {
            Log.Debug($"press ({pt.X:F0},{pt.Y:F0}): '{_foregroundProcess}' is a capture tool — not owning it");
            return false;
        }

        // Routing table published by the watcher: {Rect, Hwnd, Own}. The hook never
        // reads WindowRecord's mutable gesture fields.
        var routes = _routes;
        var row = default(RouteRow);
        var found = false;
        for (var i = 0; i < routes.Length; i++)
        {
            var r = routes[i];
            if (pt.X < r.Rect.X || pt.X >= r.Rect.Right) continue;
            if (pt.Y < r.Rect.Y || pt.Y >= r.Rect.Bottom) continue;
            row = r;
            found = true;
            break;
        }
        if (!found)
        {
            Log.Debug($"press ({pt.X:F0},{pt.Y:F0}): not over a taskbar button");
            return false;
        }
        if (String.IsNullOrEmpty(row.Name))
        {
            return false;
        }
        var snapAt = TaskbarLocator.SnapshotAtMs;
        if (!RouteFreshness.Accept(row.SnapshotAtMs, snapAt, row.BuiltAtMs, now64,
                Volatile.Read(ref _layoutDirtyAt), out var staleWhy))
        {
            Interlocked.Increment(ref _staleRoutingNative);
            Log.Info($"press ({pt.X:F0},{pt.Y:F0}): stale routing ({staleWhy}, "
                     + $"age={now64 - Math.Min(row.SnapshotAtMs, row.BuiltAtMs)}ms, "
                     + $"dirty={Volatile.Read(ref _layoutDirtyAt) - row.SnapshotAtMs}ms) — native");
            return false;
        }
        if (!row.Own || row.Hwnd == IntPtr.Zero)
        {
            Log.Debug($"press ({pt.X:F0},{pt.Y:F0}): button '{row.Name}' is native (own={row.Own})");
            return false;
        }
        if (!onTaskbar)
        {
            Log.Debug($"press ({pt.X:F0},{pt.Y:F0}): live root under the pointer is not the taskbar — native");
            return false;
        }

        // The press TARGET for claim evaluation is the routed window (single window or
        // group candidate), not the taskbar root it physically landed on.
        Volatile.Write(ref _pressTarget, row.Hwnd);

        // Record the button rect/name on the newest intent at press time: the animation
        // must use the rectangle that was true when the user clicked, never re-query a
        // snapshot after Win11 re-centres the taskbar.
        var current = _launchRing;
        if (current.Length > 0)
        {
            var li = current[^1];
            if (li.Seq == _launchSeq)
            {
                li.RouteRect = row.Rect;
                li.RouteName = row.Name;
                li.RouteHwnd = row.Hwnd;
            }
        }

        _pendingHwnd = row.Hwnd;
        _pendingButton = row.Rect;
        _pendingGroup = row.Group;
        Volatile.Write(ref _pressAnchorTick, now64);
        Log.Debug($"press 0x{row.Hwnd:X}: owning toggle ({row.Name}, own={row.Own}, group={row.Group}) — decided on release");
        return true;
    }

    /// <summary>
    /// Hook thread: the press turned into a drag, and the tracker handed the whole gesture
    /// to Explorer. Forget the candidate, so no animation starts and nothing is left owed.
    /// </summary>
    private void OnPressHandedOff()
    {
        _pendingHwnd = IntPtr.Zero;
        _pendingGroup = false;
        _pendingButton = default;
    }

    /// <summary>
    /// Hook thread, on the release of a press we own. Explorer never saw the press, so this
    /// is the only place the gesture can happen.
    /// </summary>
    private void OnPressReleased(DPoint pt)
    {
        var hwnd = _pendingHwnd;
        var button = _pendingButton;
        var group = _pendingGroup;
        _pendingHwnd = IntPtr.Zero;
        _pendingGroup = false;
        _pendingButton = default;
        if (hwnd == IntPtr.Zero) return;
        if (!NativeMethods.IsWindow(hwnd))
        {
            Log.Debug($"release 0x{hwnd:X}: window is gone — toggle dropped");
            return;
        }
        if (!button.Contains(pt, 8))
        {
            Log.Debug($"release 0x{hwnd:X}: released outside the button — toggle cancelled");
            return;
        }
        if (!IsPressReallyOnTaskbar(pt))
        {
            Log.Debug($"release 0x{hwnd:X}: the taskbar is covered now — toggle dropped");
            return;
        }

        // ONE entry point on the watcher thread: flip Desired exactly once and reconcile
        // against the live phase/visual. The direction is never taken from the press.
        var host = _watcher.Host;
        if (host != null && host.BeginOnHost(() => ApplyOwnedToggle(hwnd, button, group))) return;

        // The host is gone: the click was swallowed, so honour it natively off this thread.
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                if (!NativeMethods.IsWindow(hwnd)) return;
                if (NativeMethods.IsIconic(hwnd)) HonourSwallowedRestore(hwnd, "host gone");
                else HonourSwallowedMinimize(hwnd, "host gone");
            }
            catch { }
        });
    }

    /// <summary>Watcher thread: one owned click = one Desired flip = one reconcile.</summary>
    private void ApplyOwnedToggle(IntPtr hwnd, DRect button, bool group)
    {
        if (_shuttingDown || !_settings.Enabled)
        {
            NativeApplyDesired(hwnd, !NativeMethods.IsIconic(hwnd));
            return;
        }
        if (!NativeMethods.IsWindow(hwnd) || !_records.TryGetValue(hwnd, out var rec))
        {
            NativeApplyDesired(hwnd, !NativeMethods.IsIconic(hwnd));
            return;
        }
        if (button.IsValid) rec.LastTaskbarIconRect = button;
        var iconic = NativeMethods.IsIconic(hwnd);
        // Stable state: replay Desired from the OBSERVABLE state before flipping. A lost
        // MINIMIZEEND, an app hiding/showing itself, or a shell restore left Desired stale
        // and the click used to be swallowed while Reconcile did nothing.
        if (!rec.Animating && !rec.Landing && !rec.Primed)
        {
            var liveDesired = iconic ? DesiredState.Minimized
                : NativeMethods.IsWindowVisible(hwnd) ? DesiredState.Visible : rec.Desired;
            if (liveDesired != DesiredState.Unknown && rec.Desired != DesiredState.Unknown
                && rec.Desired != liveDesired)
                Log.Info($"route resync 0x{hwnd:X}: {rec.Desired} -> {liveDesired} at click");
            rec.Desired = liveDesired;
        }
        else if (rec.Desired == DesiredState.Unknown)
        {
            rec.Desired = iconic ? DesiredState.Minimized : DesiredState.Visible;
        }
        var prior = rec.Desired;
        rec.Epoch++;
        rec.ClickCount++;
        rec.ClaimAnchorRect = button;
        rec.ClaimAnchorPoint = new DPoint(Volatile.Read(ref _lastPressX), Volatile.Read(ref _lastPressY));
        rec.ClaimAnchorTick = Volatile.Read(ref _pressAnchorTick);
        rec.Desired = ToggleModel.Next(rec.Desired);
        Log.Info($"gesture 0x{hwnd:X}: click#{rec.ClickCount} prior={prior} desired={rec.Desired} "
                 + $"phase={ToggleModel.PhaseOf(rec.Animating, rec.Landing, rec.FlightKind)} "
                 + $"iconic={iconic} anim={rec.Animating}/{rec.FlightKind} landing={rec.Landing} "
                 + $"epoch={rec.Epoch} click=({rec.ClaimAnchorPoint.X:F0},{rec.ClaimAnchorPoint.Y:F0}) "
                 + $"group={group} routeAge={TaskbarLocator.SnapshotAgeMs}ms");
        Reconcile(rec);
        PublishRoutes();
    }

    /// <summary>Replays Desired from live state while no gesture owns the window.</summary>
    private void SyncDesired(WindowRecord rec, string source)
    {
        if (_shuttingDown || rec.Animating || rec.Landing || rec.Primed) return;
        if (!NativeMethods.IsWindow(rec.Hwnd)) return;
        var live = NativeMethods.IsIconic(rec.Hwnd) ? DesiredState.Minimized
            : NativeMethods.IsWindowVisible(rec.Hwnd) ? DesiredState.Visible
            : rec.Desired;
        if (live == DesiredState.Unknown || rec.Desired == live) return;
        if (rec.Desired != DesiredState.Unknown)
            Log.Info($"route resync 0x{rec.Hwnd:X}: {rec.Desired} -> {live} ({source})");
        rec.Desired = live;
    }

    /// <summary>
    /// The single coordinator: bring the live state to rec.Desired, reversing whatever is
    /// in the air from its current visual. No dependency on the shell's stale taskbar model.
    /// </summary>
    private void Reconcile(WindowRecord rec)
    {
        var hwnd = rec.Hwnd;
        if (_shuttingDown || !NativeMethods.IsWindow(hwnd)) return;
        var wantVisible = rec.Desired == DesiredState.Visible;
        var iconic = NativeMethods.IsIconic(hwnd);
        var landing = rec.Landing && !rec.Animating;

        if (_settings.MinimizeRestoreMode != AppSettings.ModeWinmotion)
        {
            NativeApplyDesired(hwnd, wantVisible);
            return;
        }

        if (!wantVisible)
        {
            if (rec.Animating)
            {
                if (rec.FlightKind == FlightMinimize) return; // already going away
                BeginMinimizeInterrupt(hwnd, rec);
                return;
            }
            if (landing)
            {
                ReverseLandingToMinimize(rec);
                return;
            }
            if (iconic)
            {
                rec.Minimized = true;
                return;
            }
            StartOwnedMinimize(rec);
            return;
        }

        // want visible
        if (rec.Animating)
        {
            if (rec.FlightKind == FlightRestore) return; // already coming back
            BeginRestoreInterrupt(hwnd, rec);
            return;
        }
        if (landing) return; // an arrival hand-over is already in progress
        if (!iconic)
        {
            rec.Minimized = false;
            // The user asked for this window and it is ALREADY visible (background):
            // clearing the flag and returning was the silent swallowed click. Put it on
            // top and activate it — the same thing the shell would have done.
            ActivateUserIntent(hwnd, rec);
            return;
        }

        // Settled iconic → grow out of the (freshly recorded) taskbar button.
        var icon = rec.LastTaskbarIconRect;
        if (!icon.IsValid) TaskbarLocator.TryGetIconForWindow(hwnd, out icon);
        var to = rec.LastVisibleRect;
        if (!to.IsOnScreen && _rects.TryGetVisible(hwnd, out var cached) && cached.IsOnScreen) to = cached;
        if (!to.IsOnScreen)
        {
            var placed = WindowHelpers.GetRestoreRect(hwnd);
            if (placed.IsOnScreen) to = placed;
        }
        if (!to.IsValid)
        {
            NativeApplyDesired(hwnd, true);
            return;
        }
        rec.LastVisibleRect = to;
        if (!icon.IsValid) icon = FitInside(to, to.W / Math.Max(1.0, to.H));
        if (StartRestoreFromIcon(hwnd, rec, icon, to)) return;
        NativeApplyDesired(hwnd, true);
    }

    /// <summary>Last-resort native execution of the desired state (the click is still honoured).</summary>
    private void NativeApplyDesired(IntPtr hwnd, bool wantVisible)
    {
        if (!NativeMethods.IsWindow(hwnd)) return;
        if (wantVisible) HonourSwallowedRestore(hwnd, "native fallback");
        else HonourSwallowedMinimize(hwnd, "native fallback");
    }

    private static double DurationOf(int settingMs) => Math.Clamp(settingMs, 150, 900);

    /// <summary>
    /// Owned minimize of a settled visible window: copy first, hide the real window UNDER
    /// the copy, fly to the icon. The shell's MINIMIZESTART is only a confirmation (see
    /// SelfMinimizeEpoch) and never starts a second animation.
    /// </summary>
    private void StartOwnedMinimize(WindowRecord rec)
    {
        var hwnd = rec.Hwnd;
        var s = _settings;
        var iconRect = rec.LastTaskbarIconRect;
        if (!iconRect.IsValid) TaskbarLocator.TryGetIconForWindow(hwnd, out iconRect);
        if (!iconRect.IsValid)
        {
            NativeApplyDesired(hwnd, false);
            return;
        }
        var from = default(DRect);
        if (!NativeMethods.IsIconic(hwnd)) from = WindowHelpers.GetVisibleRect(hwnd);
        if (!from.IsValid && _rects.TryGetVisible(hwnd, out var cached) && cached.IsValid) from = cached;
        if (!from.IsValid) from = rec.LastVisibleRect;
        if (!from.IsValid) from = WindowHelpers.GetRect(hwnd);
        if (!from.IsValid || from.X < -20000 || from.Y < -20000)
        {
            NativeApplyDesired(hwnd, false);
            return;
        }
        rec.LastVisibleRect = from;

        var parked = _parkedHwnd == hwnd && _parkedThumb != IntPtr.Zero;
        var parkedRect = _parkedRect;
        IntPtr thumb;
        if (parked)
        {
            thumb = _parkedThumb;
            _parkedThumb = IntPtr.Zero;
            _parkedHwnd = IntPtr.Zero;
            _parkedRect = default;
        }
        else if (!TryRegisterThumbnail(hwnd, out thumb))
        {
            NativeApplyDesired(hwnd, false);
            return;
        }

        WindowDimmer.SuppressTransitionsNow(hwnd);
        rec.TransitionsSuppressed = true;
        var spec = new AnimSpec
        {
            SourceHwnd = hwnd,
            From = from,
            To = FitInside(iconRect, from.W / Math.Max(1.0, from.H)),
            DurationMs = DurationOf(s.MinimizeDurationMs),
            Curve = s.OpenCurveKind,
            Overshoot = 0.0,
            StartOpacity = 1.0,
            EndOpacity = 0.0,
            FadeInFraction = 0,
            FadeOutStartFraction = 1.0,
        };
        var alreadyPrimed = parked && RectDelta(parkedRect, from) <= 24;
        Flight flight;
        try { flight = PrimeFlight(thumb, spec, alreadyPrimed); }
        catch (Exception ex)
        {
            Log.Debug($"minimize owned 0x{hwnd:X}: prime failed ({ex.Message}) — native");
            _engine.Unregister(thumb);
            WindowDimmer.LiftTransitionsAsync(hwnd);
            rec.TransitionsSuppressed = false;
            NativeApplyDesired(hwnd, false);
            return;
        }

        rec.Primed = true;
        rec.PrimedAtMs = Environment.TickCount64;
        rec.PrimeThumb = thumb;
        rec.OpenSpec = spec;
        rec.FlightKind = FlightMinimize;
        rec.FlightRelease = flight.End;
        rec.DimOk = false;
        rec.Minimized = true;
        rec.Desired = DesiredState.Minimized;

        // Hide the real window UNDER the still-identical copy, and WAIT (bounded to one
        // composition) until it is actually hidden before the frame clock starts. Starting
        // the shrink while an async SW_MINIMIZE is still queued let the shrinking copy and
        // the still-visible window diverge — the "闪/重影".
        rec.SelfMinimizeReq = ++_selfReqSeq;
        if (alreadyPrimed) _watcher.Host?.ShowForFlight(hwnd, true);
        ShowGuarded(hwnd, NativeMethods.SW_MINIMIZE);
        var wait = System.Diagnostics.Stopwatch.StartNew();
        while (wait.ElapsedMilliseconds < 32 && !NativeMethods.IsIconic(hwnd) && NativeMethods.IsWindowVisible(hwnd))
            Thread.Sleep(2);
        if (!NativeMethods.IsIconic(hwnd) && NativeMethods.IsWindowVisible(hwnd))
            Log.Debug($"minimize owned 0x{hwnd:X}: still visible {wait.ElapsedMilliseconds}ms after SW_MINIMIZE — starting under the identical copy");

        rec.Animating = true;
        rec.AnimStartedMs = Environment.TickCount64;
        rec.ClaimFgAtStart = NativeMethods.GetForegroundWindow();
        rec.ClaimGestureAtStart = GestureSeq;
        rec.ClaimStartedByUser = true;
        rec.ClaimStartMs = Environment.TickCount64;
        rec.RaiseGen++;
        WireFlight(rec, thumb, spec, flight, dwellRemoval: false, onOwned: () =>
        {
            rec.Animating = false;
            rec.FlightKind = FlightNone;
            rec.OpenSpec = null;
            WindowDimmer.LiftTransitionsAsync(hwnd);
            rec.TransitionsSuppressed = false;
            rec.TransitionLiftDueMs = 0;
            Log.Info($"flight min 0x{hwnd:X} {spec.FramesPushed}f {spec.ActualMs:F0}ms");
            PublishRoutes();
        });
        rec.Primed = false;
        rec.PrimeThumb = IntPtr.Zero;
        Log.Debug($"minimize owned 0x{hwnd:X} {rec.Tag} -> icon ({iconRect.CenterX:F0},{iconRect.CenterY:F0}) "
                  + $"dur={spec.DurationMs:F0}ms curve={spec.Curve}");
        PublishRoutes();
    }

    /// <summary>
    /// A click arrived while the landing hand-over was still covering the window and
    /// asked for it to go away. Adopt the still-registered copy and fly it back to the
    /// icon — the click must produce the collapse, not merely cancel the reveal.
    /// </summary>
    private void ReverseLandingToMinimize(WindowRecord rec)
    {
        var hwnd = rec.Hwnd;
        var thumb = rec.LandingThumb;
        // On the frozen-frame half of the landing the DWM copy is already unregistered
        // (the freeze bitmap took over as the cover). Adopting a dead handle made the
        // reversed flight fail its frame pushes and end with 0 frames; register fresh.
        if (thumb != IntPtr.Zero && !_engine.IsRegistered(thumb)) thumb = IntPtr.Zero;
        var spec = rec.LandingSpec;
        var release = rec.LandingRelease;
        rec.LandingGen++;          // invalidate every landing continuation
        rec.Landing = false;
        rec.LandingThumb = IntPtr.Zero;
        rec.LandingSpec = null;
        rec.LandingRelease = null;
        // Keep the frozen cover until the new collapse copy is actually prime and the
        // real window is hidden — clearing it first leaves a frame with neither a valid
        // cover nor a valid live copy.
        release?.Invoke();
        rec.Animating = false;
        rec.FlightKind = FlightNone;
        rec.OpenSpec = null;
        rec.Minimized = true;
        rec.Desired = DesiredState.Minimized;
        if (spec == null)
        {
            _watcher.Host?.ClearFreeze(hwnd);
            NativeApplyDesired(hwnd, false);
            return;
        }
        // thumb == Zero here means the copy was already replaced by the frozen picture:
        // StartMinimizeFrom registers a fresh copy and starts from the last pushed rect.
        var from = spec.PushedRect.IsValid ? spec.PushedRect : spec.To;
        var carry = spec.LastVelocity;
        var opacity = spec.FramesPushed == 0 && spec.LastOpacityBytes == 0
            ? 1.0
            : spec.LastOpacityBytes / 255.0;
        var icon = rec.LastTaskbarIconRect;
        if (!icon.IsValid) TaskbarLocator.TryGetIconForWindow(hwnd, out icon);
        if (!icon.IsValid) icon = FitInside(from, from.W / Math.Max(1.0, from.H));
        rec.RaiseGen++;
        var started = StartMinimizeFrom(rec, from, icon, thumb, carry, opacity);
        if (!started)
        {
            _watcher.Host?.ClearFreeze(hwnd);
            NativeApplyDesired(hwnd, false);
            return;
        }
        if (!NativeMethods.IsIconic(hwnd))
        {
            rec.SelfMinimizeReq = ++_selfReqSeq;
            ShowGuarded(hwnd, NativeMethods.SW_MINIMIZE);
        }
        // Drop the frozen cover once the live copy owns the window (one beat after the
        // collapse started) or the window is already iconic.
        PostOnHost(16, () =>
        {
            if (rec.Animating && rec.FlightKind == FlightMinimize
                && (NativeMethods.IsIconic(hwnd) || !NativeMethods.IsWindowVisible(hwnd)))
                _watcher.Host?.ClearFreeze(hwnd);
        });
        Log.Debug($"landing 0x{hwnd:X}: click during hand-over — reversing the copy to the icon");
        PublishRoutes();
    }

    /// <summary>
    /// Hook thread. Finish a click we swallowed and then found "stale".
    ///
    /// A swallowed press is a DEBT: the low-level hook returned true, so Explorer never
    /// saw the press and there is nobody else who can act on it. Every one of the three
    /// branches below used to log and return — press and release both consumed, no state
    /// change, click gone. Measured on the 500ms scan: `47.637 press → owning Restore`
    /// (swallowed) then `47.703 release: restore gesture is stale (iconic=False)` — 66ms
    /// apart, and nothing happened. The project already had this rule written down at
    /// HonourSwallowedRestore ("A swallowed press must never evaporate") and implemented
    /// the cure, but only called it from the two interrupt paths; the release-time exits
    /// were never wired to it. Today's ledger: 7 `restore ... stale`, 2 `interrupt ...
    /// stale`, 0 `honouring the swallowed click`.
    ///
    /// The direction comes from the state on screen NOW, not from the one the press saw.
    /// The taskbar button is a TOGGLE, and a restore flight holds its window iconic for
    /// the whole flight by design (StartRestoreFromIcon), so the press routinely reads a
    /// state that is already obsolete by the time the finger comes up: a 60ms hold spans
    /// the end of a 365ms flight easily.
    ///
    /// ShowWindow never runs here: it is a synchronous cross-process call and this thread
    /// is the system's serial mouse queue (one frozen owner would stall every pointer
    /// event on the machine). The work is posted to the watcher thread.
    /// </summary>
    /// <summary>Watcher thread: reverse a growing copy back into its icon.</summary>
    /// <summary>
    /// A swallowed press must never evaporate.
    ///
    /// `OwnClickFor*` returns true, which means the low-level hook handed the click to us
    /// and Explorer will never see it. Everything after that hop runs on the watcher
    /// thread, one or more queues later — and by then the flight it meant to reverse may
    /// have ENDED (a 312ms minimize interrupted at 230ms has 80ms left; one BeginOnHost
    /// hop can outlast that). Every bail-out below therefore has to finish the gesture
    /// itself. Bailing silently leaves the window in the state the user asked to leave
    /// and the click with no effect at all: measured as "the third of three clicks did
    /// nothing" and, at one in eight, as a single click that restored natively.
    /// </summary>
    private void HonourSwallowedRestore(IntPtr hwnd, string why)
    {
        if (!NativeMethods.IsWindow(hwnd)) return;
        Log.Debug($"interrupt 0x{hwnd:X}: {why} — honouring the swallowed click with a native restore");
        WindowRecord? rec = null;
        if (_records.TryGetValue(hwnd, out var r))
        {
            rec = r;
            rec.SelfRestoreReq = ++_selfReqSeq;
            rec.RaiseGen++;
        }
        ShowGuarded(hwnd, NativeMethods.SW_RESTORE);
        NativeMethods.SetWindowPos(hwnd, TargetTopMost(hwnd), 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        TryActivate(hwnd, rec?.RaiseGen ?? 0, "honour-restore");
    }

    /// <summary>Mirror of <see cref="HonourSwallowedRestore"/> for the collapse direction:
    /// the click asked for the window to go away, so it must go away.</summary>
    private void HonourSwallowedMinimize(IntPtr hwnd, string why)
    {
        if (!NativeMethods.IsWindow(hwnd)) return;
        if (NativeMethods.IsIconic(hwnd)) return;      // already where the user wanted it
        Log.Debug($"interrupt 0x{hwnd:X}: {why} — honouring the swallowed click with a native minimize");
        if (_records.TryGetValue(hwnd, out var rec)) rec.SelfMinimizeReq = ++_selfReqSeq;
        ShowGuarded(hwnd, NativeMethods.SW_MINIMIZE);
    }

    /// <summary>
    /// ShowWindow, except it cannot wedge the caller.
    ///
    /// ShowWindow is a SYNCHRONOUS cross-thread call: on a window whose owner is not
    /// pumping messages it blocks until the OS gives up — measured in the seconds. Every
    /// call site here runs on the watcher thread, i.e. the one thread that drives flight
    /// completion, landing hand-over and every grace callback. One frozen app was
    /// therefore able to stall EVERY animation in the session, and the stall itself is
    /// what let a landing rescue run long enough to fight a newer gesture.
    /// IsHungAppWindow is the OS's own verdict and costs a syscall; when it says hung,
    /// the async form is the only safe one (we verify visibility afterwards anyway).
    /// </summary>
    private static void ShowGuarded(IntPtr hwnd, int cmd)
    {
        if (!NativeMethods.IsWindow(hwnd)) return;
        if (NativeMethods.IsHungAppWindow(hwnd))
        {
            _ = NativeMethods.ShowWindowAsync(hwnd, cmd);
            return;
        }
        NativeMethods.ShowWindow(hwnd, cmd);
    }

    /// <summary>
    /// "Show it, and only raise it once it is actually on screen."
    ///
    /// The two halves cannot be separated for a HUNG target. `ShowGuarded` degrades to
    /// `ShowWindowAsync` there — the request is only queued, the window stays iconic for
    /// hundreds of milliseconds — and any `SetWindowPos(HWND_TOP)` issued in between
    /// re-orders the MINIMIZED SNAPSHOT rather than the restored band. When the queued
    /// restore finally lands, the window takes its old band position back: restored,
    /// animated, buried, and the user has to click a second time. Measured as
    /// `reveal … still not visible after 6 restores` on an Electron window
    /// (10 occurrences in one session) followed by a window that appeared seconds later
    /// underneath everything opened since.
    ///
    /// So: raise immediately when the window is already up; otherwise poll (bounded) until
    /// the restore has taken, then raise. Polling is `IsIconic`, a win32k read — no send
    /// into the target, so a frozen app cannot turn this into a watcher stall.
    /// </summary>
    private void ShowGuardedAndRaise(IntPtr hwnd, int cmd, long token)
    {
        if (!NativeMethods.IsWindow(hwnd)) return;
        if (cmd is not (NativeMethods.SW_RESTORE or NativeMethods.SW_SHOW))
        {
            ShowGuarded(hwnd, cmd);
            return;
        }
        var rec = _records.TryGetValue(hwnd, out var r) ? r : null;
        if (rec != null && token != 0 && rec.RaiseGen != token) return; // stale landing
        // Evaluate the claim ONCE, with the reason logged when it is not already the
        // foreground or when we are about to activate.
        var claim = rec != null ? EvaluateClaim(rec) : Claim.Background;
        var activate = ClaimEvaluator.MayActivate(claim);
        if (rec != null && claim != Claim.Claimed) LogClaim(rec, claim, "show-guarded");
        var iconic = NativeMethods.IsIconic(hwnd);
        var visible = NativeMethods.IsWindowVisible(hwnd);
        if (iconic)
        {
            if (rec != null) rec.SelfRestoreReq = ++_selfReqSeq;
            ShowGuarded(hwnd, activate ? NativeMethods.SW_RESTORE : NativeMethods.SW_SHOWNOACTIVATE);
        }
        else if (!visible)
        {
            ShowGuarded(hwnd, activate ? NativeMethods.SW_SHOW : NativeMethods.SW_SHOWNOACTIVATE);
        }
        // Already visible: NEVER call ShowWindow(SW_RESTORE), which un-maximizes a
        // visible maximized window.
        if (NativeMethods.IsIconic(hwnd) || !NativeMethods.IsWindowVisible(hwnd))
            ArmRaiseWhenRestored(hwnd, token, 40);
        else if (ClaimEvaluator.MayRaise(claim))
            RaiseToFront(hwnd, token, "show-guarded");
        else
            QuietPlaceBelowForeground(hwnd, claim);
    }

    /// <summary>
    /// Wait for a queued restore to take, then raise.
    ///
    /// "Restored" has two observable stages — out of the iconic state, and WS_VISIBLE set —
    /// and an Electron/WinUI app can sit between them for a second or more while its queue
    /// drains. The first version polled 12×25ms = 300ms and then gave up silently, so the
    /// window appeared afterwards with NOBODY left to raise it: it came up at its old band
    /// position, under everything opened since. Budget is now ~3s (fast beat first, then
    /// 100ms) and the give-up is logged, so a miss is visible in the log instead of looking
    /// like success.
    /// </summary>
    private void ArmRaiseWhenRestored(IntPtr hwnd, long token, int attempts)
    {
        if (attempts <= 0 || _shuttingDown)
        {
            if (attempts <= 0) Log.Debug($"raise 0x{hwnd:X}: never became visible — raise abandoned");
            return;
        }
        var delay = attempts > 28 ? 25 : 100;
        PostOnHost(delay, () =>
        {
            if (!NativeMethods.IsWindow(hwnd)) return;
            if (token != 0 && _records.TryGetValue(hwnd, out var owner) && owner.RaiseGen != token)
                return; // a newer landing owns the raise chain
            if (NativeMethods.IsIconic(hwnd) || !NativeMethods.IsWindowVisible(hwnd))
            {
                ArmRaiseWhenRestored(hwnd, token, attempts - 1);
                return;
            }
            RaiseToFront(hwnd, token, "raise-when-restored");
        });
    }

    private void BeginMinimizeInterrupt(IntPtr hwnd, WindowRecord rec)
    {
        if (_shuttingDown || !_settings.Enabled) { HonourSwallowedMinimize(hwnd, "disabled"); return; }
        if (rec.FlightKind is not (FlightRestore or FlightOpen) || rec.OpenSpec is not { } growing)
        {
            HonourSwallowedMinimize(hwnd, "the growing flight had already finished");
            return;
        }
        if (!growing.PushedRect.IsValid)
        {
            HonourSwallowedMinimize(hwnd, "no landing frame to reverse from");
            return;
        }

        var from = growing.PushedRect;
        var carry = growing.LastVelocity;
        // Read the opacity BEFORE the spec is dropped: 0 with nothing ever pushed means
        // "invisible, use the default"; anything else is the value on screen right now.
        var fromOpacity = growing.FramesPushed == 0 && growing.LastOpacityBytes == 0
            ? 1.0
            : growing.LastOpacityBytes / 255.0;
        var adopted = _engine.Detach(rec.AnimId);
        rec.FlightRelease?.Invoke();
        rec.FlightRelease = null;
        rec.Animating = false;
        rec.OpenSpec = null;
        Log.Debug($"minimize interrupt 0x{hwnd:X} {rec.Tag}: reversing from "
                  + $"({from.CenterX:F0},{from.CenterY:F0} {from.W:F0}x{from.H:F0}) "
                  + $"v=({carry.VX:F2},{carry.VY:F2})px/ms"
                  + (adopted != IntPtr.Zero ? " (copy adopted)" : ""));

        var icon = rec.LastTaskbarIconRect;
        if (!icon.IsValid)
        {
            if (adopted != IntPtr.Zero) _engine.Unregister(adopted);
            HonourSwallowedMinimize(hwnd, "no icon to fly to");
            return;
        }
        // dwellRemoval:false — the flight ends on the icon and the window STAYS iconic,
        // which is exactly the state the user just asked for. The suppression the restore
        // flight installed must be handed back, or the window keeps DWMWA_TRANSITIONS_
        // FORCEDISABLED until the watchdog sweep (measured: "leaked suppression lifted").
        rec.Minimized = true;
        rec.Desired = DesiredState.Minimized;
        // Suppress FIRST, hide the real window only while a copy already covers it, and
        // lift the suppression only when the collapse flight completes (its onOwned does).
        WindowDimmer.SuppressTransitionsNow(hwnd);
        rec.TransitionsSuppressed = true;
        if (!NativeMethods.IsIconic(hwnd) && adopted != IntPtr.Zero)
        {
            rec.SelfMinimizeReq = ++_selfReqSeq;
            ShowGuarded(hwnd, NativeMethods.SW_MINIMIZE);
        }
        rec.RaiseGen++;
        if (!StartMinimizeFrom(rec, from, icon, adopted, carry, fromOpacity))
        {
            if (!NativeMethods.IsIconic(hwnd))
            {
                rec.SelfMinimizeReq = ++_selfReqSeq;
                ShowGuarded(hwnd, NativeMethods.SW_MINIMIZE);
            }
            WindowDimmer.LiftTransitionsAsync(hwnd);
            rec.TransitionsSuppressed = false;
            return;
        }
        if (!NativeMethods.IsIconic(hwnd))
        {
            // Interrupted an OPEN flight: the real window is still visible under the
            // adopted copy. Hide it ourselves under the copy (owned click = no shell).
            rec.SelfMinimizeReq = ++_selfReqSeq;
            ShowGuarded(hwnd, NativeMethods.SW_MINIMIZE);
        }
    }

    /// <summary>
    /// True while a pass-through press on this window is waiting for the shell to act.
    /// The pre-arm and the resulting MINIMIZESTART are ~80ms apart; any rescue that looks
    /// at "iconic and nothing flying" inside that gap is looking at a gesture in progress,
    /// not at a failure. Read from a background thread, so it only trusts the volatile
    /// handle and a plain long read (aligned, x64-atomic) — no locks here on purpose.
    /// </summary>
    private void BeginRestoreInterrupt(IntPtr hwnd, WindowRecord rec)
    {
        if (_shuttingDown || !_settings.Enabled)
        {
            HonourSwallowedRestore(hwnd, "disabled");
            return;
        }
        if (rec.FlightKind != FlightMinimize || rec.OpenSpec is not { } collapsing)
        {
            HonourSwallowedRestore(hwnd, "the minimize had already finished");
            return;
        }
        if (!collapsing.PushedRect.IsValid)
        {
            HonourSwallowedRestore(hwnd, "no departure frame to reverse from");
            return;
        }

        var from = collapsing.PushedRect;
        var carry = collapsing.LastVelocity;
        var adopted = _engine.Detach(rec.AnimId);
        rec.FlightRelease?.Invoke();
        rec.FlightRelease = null;
        rec.Animating = false;
        rec.OpenSpec = null;
        Log.Debug($"restore interrupt 0x{hwnd:X} {rec.Tag}: reversing from "
                  + $"({from.CenterX:F0},{from.CenterY:F0} {from.W:F0}x{from.H:F0}) "
                  + $"v=({carry.VX:F2},{carry.VY:F2})px/ms"
                  + (adopted != IntPtr.Zero ? " (copy adopted)" : ""));

        var to = rec.LastVisibleRect;
        if (!to.IsValid) to = WindowHelpers.GetRestoreRect(hwnd);
        if (!to.IsValid)
        {
            if (adopted != IntPtr.Zero) _engine.Unregister(adopted);
            HonourSwallowedRestore(hwnd, "no rectangle to fly back to");
            return;
        }
        var fromOpacity = collapsing.FramesPushed == 0 && collapsing.LastOpacityBytes == 0
            ? 1.0
            : collapsing.LastOpacityBytes / 255.0;
        rec.RaiseGen++;
        StartRestoreAnimation(rec, to, from, adopted, carry, fromOpacity, owned: true);
    }

    /// <summary>
    /// The whole top-right caption-button area (all three buttons plus slack), in screen
    /// pixels. Invalid for windows that cannot be minimized through a caption.
    /// </summary>
    private static DRect CaptionZone(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd)) return default;
        if (NativeMethods.IsIconic(hwnd)) return default;
        if (!NativeMethods.GetWindowRect(hwnd, out var r)) return default;
        var w = r.Right - r.Left;
        var h = r.Bottom - r.Top;
        if (w < 160 || h < 90) return default;
        if ((NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE) & NativeMethods.WS_CAPTION) == 0)
            return default; // borderless / fullscreen windows have no caption buttons

        var dpi = NativeMethods.GetDpiForWindow(hwnd);
        if (dpi == 0) dpi = 96;
        var bw = (int)Math.Round(46 * dpi / 96.0);         // caption button, Windows 11 metric
        var bh = (int)Math.Round(40 * dpi / 96.0);
        if (bw < 14) bw = 46;
        if (bh < 14) bh = 40;
        // 4 buttons wide: the three real ones plus a margin for chrome that insets them
        return new DRect(r.Right - 4.0 * bw, r.Top, 4.0 * bw, bh + bh * 0.6);
    }

    // ------------------------------------------------------- hover pre-park

    /// <summary>What the hook thread currently believes should be parked (IntPtr.Zero =
    /// nothing). Read/written with volatile semantics; the actual DWM work always runs on
    /// the watcher thread.</summary>
    private volatile IntPtr _parkWanted;

    private IntPtr _parkedHwnd;
    private IntPtr _parkedThumb;
    private DRect _parkedRect;
    private long _parkedMs;

    /// <summary>
    /// Hook thread. Tracks whether the pointer sits on a control that can start a
    /// MINIMIZE right now — the caption's minimize button, or the foreground window's own
    /// taskbar button — and has the copy standing behind that window before the click.
    ///
    /// This is the piece that removes the last visible frame of the gesture. Everything
    /// else (no DwmFlush, a direct transition write, a cached taskbar anchor) takes the
    /// minimize path down to about one composition; that one composition is the window
    /// already gone and the copy not yet composited — a flash of desktop. A copy that is
    /// ALREADY on screen cannot be one frame late.
    /// </summary>
    private void OnMouseMove(DPoint pt)
    {
        if (_shuttingDown) return;
        var s = _settings;
        if (!s.Enabled || s.MinimizeRestoreMode != AppSettings.ModeWinmotion) return;

        var fg = NativeMethods.GetForegroundWindow();
        var want = IntPtr.Zero;
        if (fg != IntPtr.Zero)
        {
            // (a) the foreground window's own taskbar button
            if (_records.TryGetValue(fg, out var rec) && rec.LastTaskbarIconRect.IsValid
                && rec.LastTaskbarIconRect.Contains(pt, 10))
            {
                want = fg;
            }
            else
            {
                // (b) the minimize cell of the window under the pointer. Restricted to the
                //     FOREGROUND window: a background window's caption is about to be
                //     activated by this very click, not minimized.
                var h = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = (int)pt.X, Y = (int)pt.Y });
                if (h != IntPtr.Zero)
                {
                    var root = NativeMethods.GetAncestor(h, NativeMethods.GA_ROOT);
                    var target = root != IntPtr.Zero ? root : h;
                    if (target == fg && CaptionZone(target).Contains(pt)) want = target;
                }
            }
        }

        if (want == _parkWanted) return;
        _parkWanted = want;
        var host = _watcher.Host;
        if (host == null) return;
        var targetWanted = want;
        host.BeginOnHost(() => ApplyPark(targetWanted));
    }

    /// <summary>Watcher thread: materialise (or tear down) the parked copy.</summary>
    private void ApplyPark(IntPtr hwnd)
    {
        Log.Debug($"pre-park: apply 0x{hwnd:X} (current 0x{_parkedHwnd:X})");
        if (_shuttingDown) return;
        if (!_settings.Enabled)
        {
            _parkWanted = IntPtr.Zero;
            UnparkCopy();
            return;
        }

        // Official mode does not animate minimize at all — so a parked copy has no job
        // there, and nothing will ever collect it: OnMinimizeStart returns from the
        // official branch BEFORE the park cleanup, the real window goes iconic, and the
        // copy stays on screen as a click-through ghost until the 1s watchdog sweep or the
        // next mouse move ("窗口已经最小化了，屏幕上还站着一个"). This frame is the only
        // place that decides whether the stage exists, so the mode check belongs here and
        // not only in OnMouseMove.
        if (_settings.MinimizeRestoreMode != AppSettings.ModeWinmotion)
        {
            _parkWanted = IntPtr.Zero;
            UnparkCopy();
            return;
        }

        // THE OVERLAY BELONGS TO THE FLIGHT, NOT TO THE FOREGROUND WINDOW.
        //
        // This is the "豆包最小化时突然跑到 Qoder 后面" defect, exactly:
        //   1. 豆包 starts minimizing; its copy is on the shared overlay, which
        //      BeginFlight() has just raised to topmost;
        //   2. the shell makes Qoder foreground, because 豆包 is now iconic;
        //   3. OnForeground(Qoder) calls ApplyPark(Qoder);
        //   4. ApplyPark only checked whether QODER was animating — it never asked
        //      whether ANY window was — and called ParkBelow(Qoder);
        //   5. that moves the whole host, with 豆包's copy still on it, underneath
        //      Qoder. The copy keeps flying, perfectly, where nobody can see it.
        // The window's own z-order never changed; what changed was the surface the
        // animation was drawn on. So: while any flight owns the host, parking is not
        // allowed to touch it. A foreground change may still refresh rectangles and
        // taskbar caches — it may not move the stage.
        if (Volatile.Read(ref _flights) > 0) return;

        if (hwnd == _parkedHwnd && hwnd != IntPtr.Zero) return;
        UnparkCopy();
        if (hwnd == IntPtr.Zero) return;
        if (!NativeMethods.IsWindow(hwnd) || NativeMethods.IsIconic(hwnd)) return;
        if (!NativeMethods.IsWindowVisible(hwnd)) return;
        if (WindowFilter.IsIgnoredClass(hwnd)) return;   // desktop / taskbar / alt-tab
        if (WindowFilter.IsFullscreen(hwnd)) return;     // games / fullscreen: no pre-park
        if (IsCloaked(hwnd)) return;
        if (WindowDimmer.IsDimmed(hwnd)) return;
        if (_records.TryGetValue(hwnd, out var rec) && (rec.Animating || rec.Primed)) return;
        var rect = WindowHelpers.GetVisibleRect(hwnd);
        if (!rect.IsValid || rect.W < 80 || rect.H < 60) return;
        var host = _watcher.ParkHost ?? _watcher.Host;
        if (host == null) return;
        if (!TryRegisterThumbnailOn(host, hwnd, out var thumb)) return;
        // below the window on a SEPARATE layer: moving the flight layer can never move
        // the parked copy, and ParkBelow stays structurally unable to cover the window.
        host.ParkBelow(hwnd);
        _engine.ParkAt(thumb, rect, 255);
        _parkedHwnd = hwnd;
        _parkedThumb = thumb;
        _parkedRect = rect;
        _parkedMs = Environment.TickCount64;
    }

    /// <summary>Watcher thread. Removes the parked copy (the flight may have adopted it —
    /// in that case the fields are already clear and this is a no-op).</summary>
    private void UnparkCopy()
    {
        var thumb = _parkedThumb;
        _parkedThumb = IntPtr.Zero;
        _parkedHwnd = IntPtr.Zero;
        _parkedRect = default;
        if (thumb != IntPtr.Zero) _engine.Unregister(thumb);
    }

    /// <summary>
    /// Publishes the immutable click routing table. Own is precomputed here (watcher
    /// thread) from the live phase/intent/foreground; the hook only looks up Rect/Own.
    /// </summary>
    private void PublishRoutes()
    {
        var btns = TaskbarLocator.SnapshotWithAt(out var snapAt);
        var rows = new RouteRow[btns.Length];
        var now = Environment.TickCount64;
        var fg = NativeMethods.GetForegroundWindow();
        for (var i = 0; i < btns.Length; i++)
        {
            var b = btns[i];
            var hwnd = b.Hwnd;
            var own = false;
            var group = false;
            if (hwnd != IntPtr.Zero && b.WindowCount <= 1)
            {
                _records.TryGetValue(hwnd, out var rec);
                var anim = rec?.Animating ?? false;
                var landing = rec?.Landing ?? false;
                var inFlight = anim || landing;
                // Own is computed from the LIVE iconic state, never from Desired (which
                // can lag after a lost MINIMIZEEND or an app hide/show).
                var iconic = NativeMethods.IsIconic(hwnd);
                own = ToggleModel.ShouldOwn(true, inFlight, iconic, hwnd == fg, false, false);
            }
            else if (b.WindowCount > 1 && b.Members is { Length: > 0 } members)
            {
                group = true;
                IntPtr cand = IntPtr.Zero;
                long bestMs = 0;
                var allIconic = true;
                foreach (var m in members)
                {
                    if (m == IntPtr.Zero || !NativeMethods.IsWindow(m) || !NativeMethods.IsIconic(m))
                    {
                        allIconic = false;
                        break;
                    }
                    // Only a member we have actually seen foreground is a determinate
                    // restore candidate; otherwise the click stays with the shell.
                    if (_records.TryGetValue(m, out var mr) && mr.LastForegroundMs > bestMs)
                    {
                        bestMs = mr.LastForegroundMs;
                        cand = m;
                    }
                }
                if (allIconic && cand != IntPtr.Zero)
                {
                    own = ToggleModel.ShouldOwn(false, false, false, false, true, true);
                    hwnd = cand;
                }
                else hwnd = IntPtr.Zero;
            }
            rows[i] = new RouteRow(b.Rect, b.Name, own ? hwnd : IntPtr.Zero, own, group, GestureSeq, now, snapAt);
        }
        _routes = rows;
    }

    private void OnMinimizeStart(IntPtr hwnd)
    {
        var s = _settings;
        var enteredMs = Environment.TickCount64;
        if (_shuttingDown) return;


        // Minimize is a system-wide event: it fires for consoles, tool palettes and
        // shell surfaces too. Never create bookkeeping for something we would refuse to
        // animate — that is how _records grew on windows this app does not own.
        if (!WindowFilter.IsTopLevel(hwnd) || WindowFilter.IsIgnoredClass(hwnd)) return;

        // The user put the window away while its picture was still covering it: the
        // picture must go with it, or a still of the window floats over the desktop for
        // the rest of the hold while the copy is already flying to the icon.
        _watcher.Host?.ClearFreeze(hwnd);

        if (!_records.TryGetValue(hwnd, out var rec))
        {
            // never seen at creation (WinMotion started after the app was already
            // running): only take it over if it really looks like an app window
            if (!WindowFilter.LooksLikeAppWindow(hwnd)) return;
            rec = GetOrAddRecord(hwnd);
        }
        // Our OWN ShowWindow(SW_MINIMIZE) (owned taskbar click): the confirm event must
        // not start a second animation, clear the copy or touch the intent. Decided by
        // the monotonic self-request sequence, not Epoch equality: a delayed event can
        // arrive after another click moved Epoch.
        if (ToggleModel.IsOwnMinimize(rec.SelfMinimizeReq, rec.SelfRestoreReq)
            && (rec.Animating || rec.Desired == DesiredState.Minimized || rec.Minimized))
        {
            rec.Minimized = true;
            Log.Debug($"minimize-start 0x{hwnd:X}: own minimize confirmed (click#{rec.ClickCount} "
                      + $"minReq={rec.SelfMinimizeReq} restReq={rec.SelfRestoreReq})");
            PublishRoutes();
            return;
        }
        rec.Minimized = true;
        if (rec.Desired == DesiredState.Unknown || rec.Desired == DesiredState.Visible)
        {
            rec.Desired = DesiredState.Minimized;
            rec.Epoch++; // external state change
        }

        if (!s.Enabled || s.MinimizeRestoreMode != AppSettings.ModeWinmotion)
        {
            // Official mode: if we still own a dim on this window, give it back NOW.
            // A layered window never receives DWM's own minimize transition, so leaving
            // the dim in place turned "official animation" into "window vanishes
            // instantly" for exactly the windows whose open flight was interrupted.
            if (rec.Animating)
            {
                _engine.Cancel(rec.AnimId);
                rec.Animating = false;
                rec.OpenSpec = null;
            }
            if (WindowDimmer.IsDimmed(hwnd))
            {
                WindowDimmer.RestoreAsync(hwnd);
                WindowDimmer.LiftTransitionsAsync(hwnd);
            }
            return;
        }

        // COPY FIRST, CURTAIN SECOND.
        //
        // This is the opposite of the obvious order and it is the whole fix for
        // "点最小化它先变成全透明，再恢复原状，然后才收起来".
        //
        // Hiding the window is a cross-process style write. Measured on WPS it lands
        // 30–70ms after the click — and until it lands there is no copy either, so the
        // window goes BLANK for those milliseconds, comes back when the copy is finally
        // painted, and only then collapses. Nothing failed: that gap IS the flash.
        //
        // So register the copy and paint frame zero over the window FIRST. A copy of a
        // window drawn exactly on that window is invisible, so from the first
        // millisecond the screen shows the window's own pixels — the real window, then
        // its copy — and there is no frame in between showing neither.
        //
        // Everything below is ordered by that rule: nothing that can fail (taskbar
        // lookup, thumbnail registration) may happen after a curtain was taken, and
        // the curtain only goes up while the copy is already standing in for the
        // window.

        // 1. Where it lands. Cached lookups only: TryGetIconForWindow never walks the
        //    UIA tree (a 30–80ms walk here would be a visible dead gap).
        // The record's rectangle WINS, and it is stamped by the click hook itself: when the
        // user minimizes from the taskbar, that click landed on this window's button a few
        // milliseconds ago, so `rec.LastTaskbarIconRect` is literally the button under the
        // pointer. The shared cache is at best one snapshot old — and Windows 11 re-centres
        // the whole taskbar whenever a window opens or closes, so "one snapshot old" was
        // measured 264px wrong. That is the copy flying to a neighbour's icon.
        // Icon source: for an external minimize (caption button / keyboard / Win+D) the
        // remembered rectangle can be up to one snapshot + reflow stale, so the LIVE
        // cache is preferred; the record's rectangle is the fallback (it is fresh only
        // for the taskbar-click path, which is handled by the owned click itself).
        var iconRect = default(DRect);
        var tIcon = Environment.TickCount64;
        var iconKnown = TaskbarLocator.TryGetIconForWindow(hwnd, out iconRect) && iconRect.IsValid;
        if (!iconKnown && rec.LastTaskbarIconRect.IsValid)
        {
            iconRect = rec.LastTaskbarIconRect;
            iconKnown = true;
        }
        var tAfterIcon = Environment.TickCount64;

        // 2. A MINIMIZESTART that lands inside the priming gap of the previous one is
        //    the same gesture delivered twice. Restarting would stack two copies.
        if (rec.Primed) return;

        // 3. INTERRUPTION: a minimize that arrives while the OPEN copy is still in the
        //    air must reverse from where that copy actually is. Restarting from the
        //    full window rect (the old behaviour) snapped the copy back to 100% for one
        //    frame and then collapsed it — the visible stutter users reported when
        //    double-clicking a taskbar icon.
        if (rec.Animating)
        {
            if (rec.FlightKind == FlightMinimize) return; // duplicate of this gesture
            if (!iconKnown)
            {
                Log.Info($"anim skip 0x{hwnd:X} {rec.Tag}: taskbar button unknown — native minimize");
                _engine.Cancel(rec.AnimId);
                rec.Animating = false;
                rec.OpenSpec = null;
                WindowDimmer.RestoreAsync(hwnd);
                return;
            }
            // BOTH directions reverse the same way: a growing copy (open or restore) that
            // is asked to collapse must collapse from where it IS, at the speed it has.
            // Handling only FlightOpen left the restore→minimize half of a double dock
            // click doing cancel-then-restart, which snapped the copy back to full size
            // for one frame exactly when the user was watching the reversal.
            if (rec.FlightKind is FlightOpen or FlightRestore
                && rec.OpenSpec is { } open && open.PushedRect.IsValid)
            {
                var current = open.PushedRect;
                // the speed the copy already carries — the reversal must not restart
                // from rest, or the user sees it stop dead before turning around
                var carry = open.LastVelocity;
                var fromOpacity = open.FramesPushed == 0 && open.LastOpacityBytes == 0
                    ? double.NaN
                    : open.LastOpacityBytes / 255.0;
                // HAND-OUT, not cancel-then-register. Cancel unregisters the copy and
                // StartMinimizeFrom registers a fresh one; for the 10-40ms in between
                // nothing covered a window that was already dimmed to alpha 0 — the
                // window blinked out and back on every rapid dock click ("连点会一闪
                // 一闪，动画差点消失"). Detach keeps the running copy alive and hands us
                // its handle, so the shrink continues from the very pixels on screen.
                var adopted = _engine.Detach(rec.AnimId);
                rec.FlightRelease?.Invoke(); // the flight we take over must release the overlay
                rec.FlightRelease = null;
                rec.Animating = false;
                rec.OpenSpec = null;
                Log.Debug($"minimize interrupt 0x{hwnd:X} {rec.Tag}: reversing from "
                          + $"({current.CenterX:F0},{current.CenterY:F0} {current.W:F0}x{current.H:F0}) "
                          + $"v=({carry.VX:F2},{carry.VY:F2})px/ms"
                          + (adopted != IntPtr.Zero ? " (copy adopted)" : ""));
                StartMinimizeFrom(rec, current, iconRect, adopted, carry, fromOpacity);
                return;
            }
            _engine.Cancel(rec.AnimId);
            rec.Animating = false;
            rec.OpenSpec = null;
        }

        if (!iconKnown)
        {
            // Nothing has been hidden at this point, so bailing out here is invisible:
            // the window keeps its own pixels and Windows plays its own animation.
            // The parked copy must go FIRST, though: with the window gone it would be
            // revealed as a frozen picture of it.
            if (_parkedHwnd == hwnd) UnparkCopy();
            Log.Info($"anim skip 0x{hwnd:X} {rec.Tag}: taskbar button unknown — native minimize");
            // …and learn it for the NEXT one. A window that was already open when
            // WinMotion started has never been foregrounded, so its button was never
            // resolved; without this, its first minimize is native and its second is
            // animated, which reads as "有的窗口没动画".
            _uiaWarmedMs[hwnd] = 0;      // the throttle must not swallow this one
            WarmTaskbarAnchorNow(hwnd);
            return;
        }
        rec.LastTaskbarIconRect = iconRect;

        // 4. NOTE: no IsIconic check here. EVENT_SYSTEM_MINIMIZESTART says "about to be
        // minimized", but by the time the async WinEvent reaches this thread the
        // synchronous part of ShowWindow(SW_MINIMIZE) has already flagged the window
        // iconic — with the check, the fly-to-icon take-over could essentially never
        // start (measured: SC_MINIMIZE → iconic=true at handler time → return, no
        // animation at all). The pre-minimize rect comes from the LOCATIONCHANGE cache,
        // which deliberately never records iconic geometry, so it still holds the
        // window's real on-screen rect; the -32000 sentinel check below rejects the
        // rare case where only GetWindowRect's minimized garbage is available.
        // Freshest first: if the window has not gone iconic yet, ask DWM right now
        // (the LOCATIONCHANGE cache can be a few ms behind a fast drag). Once it is
        // iconic the live query returns the -32000 sentinel, so the cache — which
        // never records iconic geometry — is the correct source.
        // "从哪来" has to be the rectangle the user is LOOKING AT when they press the
        // button. Ordered by freshness, and the LOCATIONCHANGE cache beats the record:
        // rec.LastVisibleRect survives from the last gesture and is stale the moment the
        // window is moved, resized or maximised between two minimizes — which reads as
        // "最小化不是从它现在的位置开始的".
        var from = default(DRect);
        if (!NativeMethods.IsIconic(hwnd)) from = WindowHelpers.GetVisibleRect(hwnd);
        // VISIBLE space from the cache, never the full rect: the copy's source is the
        // visible rectangle (measured), so a full-rect origin flies a copy that is
        // stretched by the 11px invisible border and snaps back at hand-over.
        if (!from.IsValid && _rects.TryGetVisible(hwnd, out var cached) && cached.IsValid) from = cached;
        if (!from.IsValid) from = rec.LastVisibleRect;
        if (!from.IsValid) from = WindowHelpers.GetRestoreRect(hwnd); // placement: last resort
        if (!from.IsValid) from = WindowHelpers.GetRect(hwnd);
        if (Log.Verbose)
            Log.Debug($"minimize from 0x{hwnd:X}: ({from.X:F0},{from.Y:F0} {from.W:F0}x{from.H:F0}) "
                      + $"valid={from.IsValid} iconic={NativeMethods.IsIconic(hwnd)} "
                      + $"zoomed={NativeMethods.IsZoomed(hwnd)} last=({rec.LastVisibleRect.X:F0},{rec.LastVisibleRect.Y:F0} "
                      + $"{rec.LastVisibleRect.W:F0}x{rec.LastVisibleRect.H:F0}) "
                      + $"placement=({WindowHelpers.GetRestoreRect(hwnd).W:F0}x{WindowHelpers.GetRestoreRect(hwnd).H:F0})");
        if (!from.IsValid || from.X < -20000 || from.Y < -20000)
        {
            if (_parkedHwnd == hwnd) UnparkCopy();
            Log.Info($"minimize skip 0x{hwnd:X} {rec.Tag}: no pre-minimize rect — native minimize");
            return;
        }
        rec.LastVisibleRect = from;

        // 5. Register the copy and paint frame zero on the window. Still no curtain:
        //    if either step fails the window has not been touched at all.
        //
        //    Register + prime cost 0.1ms combined (measured across processes), so there
        //    is nothing to pre-warm: the copy is on screen in the same composition as
        //    the window's disappearance.
        // A copy already parked behind this window IS the flight's copy: it is on screen,
        // at the right rectangle, fully opaque. Adopting it is what makes take-off free.
        var parked = _parkedHwnd == hwnd && _parkedThumb != IntPtr.Zero;
        var parkedRect = _parkedRect;
        IntPtr thumb;
        if (parked)
        {
            thumb = _parkedThumb;
            _parkedThumb = IntPtr.Zero;
            _parkedHwnd = IntPtr.Zero;
            _parkedRect = default;
        }
        else if (!TryRegisterThumbnail(hwnd, out thumb))
        {
            Log.Info($"minimize skip 0x{hwnd:X} {rec.Tag}: thumbnail register failed — native minimize");
            return;
        }
        var tReg = Environment.TickCount64;

        var spec = new AnimSpec
        {
            SourceHwnd = hwnd,
            From = from,
            // End on the ICON's footprint, but with the WINDOW's aspect ratio: mapping
            // 644x480 onto a 88x96 taskbar button squashes the live copy like a rubber
            // sheet. Fitting the window's own shape inside the button reads as "the
            // window shrank into its icon", which is what the eye expects.
            To = FitInside(iconRect, from.W / Math.Max(1.0, from.H)),
            DurationMs = DurationOf(s.MinimizeDurationMs),
            Curve = s.OpenCurveKind,
            Overshoot = 0.0,               // never bounce outward past the icon
            StartOpacity = 1.0,
            EndOpacity = 0.0,
            FadeInFraction = 0,
            FadeOutStartFraction = 1.0,    // opacity rides the same curve as geometry
        };

        // 6. Stop the native genie RIGHT HERE, on this thread, with a direct DWM write.
        //
        //    This is the whole "顿一下" fix. The click reaches the app before it reaches
        //    us, so by now Windows has already started its own minimize transition; every
        //    millisecond we spend (a sender-lane round trip, a DwmFlush, a full UIA walk)
        //    is a millisecond of genie the user sees, after which our copy snaps back to
        //    100% and collapses again. The pre-arm in OnClickDown normally gets here
        //    before the click is even processed; this line is the safety net for the
        //    paths that have no click to observe (keyboard, Win+D, a dock click that
        //    was not on the icon we know).
        WindowDimmer.SuppressTransitionsNow(hwnd);

        // 7. Take off. The copy is exactly on the window, so this is invisible, and it
        //    must happen BEFORE the window is hidden — the screen must never contain a
        //    frame with neither the window nor its copy.
        // the parked copy sits at the window's own rectangle; only re-prime when the
        // window moved since it was parked (a resize under the cursor)
        var alreadyPrimed = parked && RectDelta(parkedRect, from) <= 24;
        Flight flight;
        try { flight = PrimeFlight(thumb, spec, alreadyPrimed); }
        catch (Exception ex)
        {
            Log.Debug($"minimize skip 0x{hwnd:X} {rec.Tag}: prime failed ({ex.Message}) — native minimize");
            _engine.Unregister(thumb);
            // Step 6 already wrote DWMWA_TRANSITIONS_FORCEDISABLED. Nothing of ours is
            // flying now, so that suppression has no owner and would leave this window's
            // next restore as a hard cut. Hand it back on the lane (never sync on the
            // watcher) and clear the flag so the watchdog's meter stays honest.
            WindowDimmer.LiftTransitionsAsync(hwnd);
            rec.TransitionsSuppressed = false;
            rec.TransitionLiftDueMs = 0;
            return;
        }

        rec.Primed = true;
        rec.PrimedAtMs = Environment.TickCount64;
        rec.PrimeThumb = thumb;
        rec.OpenSpec = spec;
        rec.FlightKind = FlightMinimize;
        rec.FlightRelease = flight.End;
        rec.DimOk = false;
        rec.Animating = true;
        rec.AnimStartedMs = Environment.TickCount64;
        // immediate unregister (no dwell): the copy fades to zero ON the icon, so
        // nothing needs to keep covering the window — the dim itself stays while
        // the window is minimized, owned by the later MINIMIZEEND flight
        WireFlight(rec, thumb, spec, flight, dwellRemoval: false, onOwned: () =>
        {
            rec.Animating = false;
            rec.FlightKind = FlightNone;
            rec.OpenSpec = null;
            // the copy is gone and the window is iconic: now it is safe (and necessary)
            // to let DWM animate it again, so the next restore is not an instant pop
            WindowDimmer.LiftTransitionsAsync(hwnd);
            rec.TransitionsSuppressed = false;
            // Discharge the obligation the landing deferred. LiftTransitionsSoon used to
            // drop this lift when a newer flight owned the window; it now parks the
            // deadline instead, and THIS is the hand-over that redeems it. Clearing both
            // keeps one truth: either the landing lifted the flag, or this does.
            rec.TransitionLiftDueMs = 0;
            Log.Debug($"flight min 0x{hwnd:X}: transitions handed back after the collapse");
            Log.Info($"flight min 0x{hwnd:X} {spec.FramesPushed}f {spec.ActualMs:F0}ms"
                     + (spec.Stalls > 0 ? $" ({spec.Stalls} stalls absorbed)" : ""));
        });
        rec.Primed = false;
        rec.PrimeThumb = IntPtr.Zero;

        // the overlay was slot below the window while the copy was parked; raising it is
        // a z-order change (~1 frame) that must NOT delay the first animated frame, so it
        // happens after the animator is already running
        if (alreadyPrimed) _watcher.Host?.ShowForFlight(hwnd, true);

        // 8. NO CURTAIN — and this is a hard rule now, not a preference.
        //
        // The minimize used to "dim" the window (WS_EX_LAYERED + alpha 0) so the restore
        // half had something to hide behind. That write lands in ANOTHER PROCESS's window,
        // and for Chromium/Electron windows it destroys the renderer: Qoder and ZCode came
        // back as a solid grey rectangle and WorkBuddy as solid black, recoverable only by
        // restarting the app. A window that is created layered (the open path) survives it;
        // a RUNNING window that is switched to layered underneath its swapchain does not.
        //
        // It is also unnecessary here: by the time this handler runs the window is already
        // iconic, so DWM is not drawing it at all. The copy is the only thing on screen,
        // and the parked copy was already standing there before the click.
        //
        // Consequence: the restore direction no longer has a hidden window to grow a copy
        // over, so it plays WINDOWS' OWN restore animation instead (see the transition lift
        // below). That is a deliberate trade: a working application beats a prettier
        // restore.
        rec.DimOk = false;

        Log.Debug($"minimize anim 0x{hwnd:X} {rec.Tag} -> icon ({iconRect.CenterX:F0},{iconRect.CenterY:F0}) "
                  + $"lat={Environment.TickCount64 - enteredMs}ms "
                  + $"(pre={tIcon - enteredMs} icon={tAfterIcon - tIcon} reg={tReg - tAfterIcon} "
                  + $"prime={Environment.TickCount64 - tReg})");

        // refine to the precise UIA icon in the background. GATED: a mid-flight
        // retarget is a VISIBLE swerve of the copy — measured jumps of 126–3300px
        // (the projection can land on the wrong monitor's taskbar entirely) are
        // exactly the "dock 栏左右移动" the user sees. Only an EARLY (first 40%) and
        // SMALL (<96px) correction is flown; anything bigger or later just feeds the
        // icon cache, so every following flight takes off from the exact spot.
        // Identity: the walk can outlive THIS flight (fast minimize→restore) — a
        // restore's spec.To is the WINDOW rect, and steering it at the icon would fly
        // the copy back to the taskbar. Only the spec that took off with this task
        // may be retargeted.
        var minimizeSpec = spec;
        _ = Task.Run(() =>
        {
            if (!TaskbarLocator.TryGetByUiaPublic(hwnd, out var precise)) return;
            _watcher.Host!.BeginOnHost(() =>
            {
                rec.LastTaskbarIconRect = precise;
                if (!(rec.Animating && rec.OpenSpec != null)) return;
                if (!ReferenceEquals(rec.OpenSpec, minimizeSpec)) return; // a newer flight owns the window
                var spec = rec.OpenSpec;
                var progress = (Environment.TickCount64 - rec.AnimStartedMs)
                               / Math.Max(1.0, spec.DurationMs);
                var dx = precise.CenterX - spec.To.CenterX;
                var dy = precise.CenterY - spec.To.CenterY;
                var jump = Math.Sqrt(dx * dx + dy * dy);
                // very early (copy still huge, trajectory absorbed by the window it
                // covers): even a large drift correction flies — taskbar icons re-center
                // when apps launch/exit, and a 900px stale-cache landing reads as
                // "didn't go where it should". Past 20%: only small nudges (a big late
                // swerve of a small copy along the dock is the visible defect).
                var allowed = (progress < 0.2 && jump < 1200)
                              || (progress < 0.5 && jump < 96);
                if (!allowed)
                {
                    Log.Debug($"minimize anchor cached 0x{hwnd:X} -> ({precise.CenterX:F0},{precise.CenterY:F0}) "
                              + $"(mid-flight jump {jump:F0}px at {progress:P0} — not flown)");
                    return;
                }
                // Keep the WINDOW's aspect ratio. spec.To was seeded at take-off with
                // FitInside(iconRect, aspect) and the landing frame pushes spec.To
                // verbatim, so overwriting it with the bare button rect morphs the copy
                // from the window's shape into the button's near-square one during the
                // last third of the flight — the rubber-sheet this very method exists to
                // avoid. Position comes from the live element; shape stays the window's.
                spec.To = FitInside(precise, spec.From.W / Math.Max(1.0, spec.From.H));
                Log.Debug($"minimize retarget 0x{hwnd:X} -> icon ({precise.CenterX:F0},{precise.CenterY:F0})");
            });
        });
    }

    /// <summary>
    /// Fly-to-icon collapse from an ARBITRARY rectangle — the interruption path. The
    /// dim is already ours (the open flight owned it and it still sits at the invisible
    /// alpha), so no sender lane is involved: register a fresh copy exactly where the
    /// open copy was and fly it home. The result is a single continuous reversal instead
    /// of "snap back to 100%, then collapse".
    /// </summary>
    private bool StartMinimizeFrom(WindowRecord rec, DRect from, DRect iconRect,
        IntPtr adoptThumb = default, DVec carry = default, double adoptedOpacity = double.NaN)
    {
        var hwnd = rec.Hwnd;
        if (!from.IsValid || !iconRect.IsValid)
        {
            // cannot fly: a copy adopted from the interrupted flight has nobody left to
            // unregister it, so hand it back here
            if (adoptThumb != IntPtr.Zero) _engine.Unregister(adoptThumb);
            return false;
        }

        var thumb = adoptThumb;
        if (thumb == IntPtr.Zero && !TryRegisterThumbnail(hwnd, out thumb))
        {
            WindowDimmer.RestoreAsync(hwnd); // cannot animate — hand the window back
            return false;
        }

        // an adopted copy has been flying for a while, so this window's own genie may
        // already be gone; make sure it is (a direct 0.01ms DWM write, no lane)
        WindowDimmer.SuppressTransitionsNow(hwnd);
        // …and BOOK it. The attribute is write-only: rec.TransitionsSuppressed is the only
        // record that it is off, and the watchdog's leak check starts by reading it. This
        // handler used to write the attribute and never set the flag, so an interrupted
        // minimize left DWM's transition disabled with nobody owning it — the next restore
        // of that window was a hard cut, and the leak meter could not see it. The normal
        // minimize path (:2543-2550) already does both halves; this one now matches.
        rec.TransitionsSuppressed = true;

        var spec = new AnimSpec
        {
            SourceHwnd = hwnd,
            From = from,
            To = FitInside(iconRect, from.W / Math.Max(1.0, from.H)),
            DurationMs = DurationOf(_settings.MinimizeDurationMs),
            Curve = _settings.OpenCurveKind,
            Overshoot = 0.0,
            // Mirror of the restore path: an adopted copy continues from the opacity it is
            // actually AT. Hardcoding 1.0 pushed a copy that was 25% visible (a restore
            // interrupted 2% into its 8% fade-in) back to full in one frame — the same
            // one-frame jump, in the direction nobody had fixed.
            StartOpacity = double.IsNaN(adoptedOpacity)
                ? 1.0
                // NO FLOOR. A collapse fades out from 72% of the flight, so a reversal
                // late in it adopts a copy that is nearly invisible (p=0.95 → ~0.18). The
                // old 0.35 floor lifted it back to 0.35 in a single frame — a brightness
                // step right next to the taskbar icon, read as "闪一下". Continuing from
                // the opacity the copy actually has is the only continuous choice.
                : Math.Clamp(adoptedOpacity, 0.0, 1.0),
            EndOpacity = 0.0,
            FadeInFraction = 0,
            FadeOutStartFraction = 1.0,
            // reversal: continue from the copy's position AND speed (see AnimSpec.Spring)
            Spring = true,
            Velocity0 = carry.Clamped(40.0, 25.0),
        };
        rec.OpenSpec = spec;
        rec.Animating = true;
        rec.FlightKind = FlightMinimize;
        rec.FlightSeq = GestureSeq;   // which gesture this flight answers to
        rec.AnimStartedMs = Environment.TickCount64;
        rec.Desired = DesiredState.Minimized;
        rec.Minimized = true;
        rec.TransitionLiftDueMs = Environment.TickCount64 + (long)spec.DurationMs + 400;
        TakeOff(rec, thumb, spec, dwellRemoval: false, onOwned: () =>
        {
            rec.Animating = false;
            rec.FlightKind = FlightNone;
            rec.OpenSpec = null;
            // Same obligation chain as the normal minimize flight: the suppression
            // written above must be handed back by whoever finishes the flight.
            WindowDimmer.LiftTransitionsAsync(hwnd);
            rec.TransitionsSuppressed = false;
            rec.TransitionLiftDueMs = 0;
            rec.LiftDeferredByFlight = false;
            try { _watcher.Host?.ClearFreeze(hwnd); } catch (ObjectDisposedException) { }
            Log.Info($"flight min(interrupt) 0x{hwnd:X} {spec.FramesPushed}f {spec.ActualMs:F0}ms");
        });
        return true;
    }

    private void OnMinimizeEnd(IntPtr hwnd)
    {
        var s = _settings;
        // The user just asked for THIS window back. If it is carrying a stranded
        // invisible alpha (a dim nobody owns any more), this is the moment they would
        // otherwise stare at an empty rectangle and click again. Runs before any
        // bookkeeping so even a window we have no record of is handed back visible.
        WindowDimmer.RepairIfStranded(hwnd);
        if (!_records.TryGetValue(hwnd, out var rec)) return;
        // Our OWN restore reveal: confirmation only. Decided by the newest self request.
        if (ToggleModel.IsOwnRestore(rec.SelfRestoreReq, rec.SelfMinimizeReq))
        {
            rec.Minimized = false;
            Log.Debug($"minimize-end 0x{hwnd:X}: own restore confirmed (click#{rec.ClickCount} "
                      + $"restReq={rec.SelfRestoreReq} minReq={rec.SelfMinimizeReq})");
            return;
        }
        // A stray MINIMIZEEND while our own collapse is still flying must not undo it.
        if (ToggleModel.IsOwnMinimize(rec.SelfMinimizeReq, rec.SelfRestoreReq)
            && rec.Animating && rec.FlightKind == FlightMinimize)
        {
            Log.Debug($"minimize-end 0x{hwnd:X}: ignored — own minimize still flying");
            return;
        }
        rec.Minimized = false;
        if (rec.Desired == DesiredState.Unknown || rec.Desired == DesiredState.Minimized)
        {
            rec.Desired = DesiredState.Visible;
            rec.Epoch++; // external restore
        }

        // Restored inside the priming gap (see OnMinimizeStart step 5): the copy is a
        // static picture of a window that is coming back, so it has to go before
        // anything else decides what to fly.
        AbortPrimedCopy(rec);

        // a fast minimize→restore lands inside the minimize animation's flight:
        // cancel it or the restore-rect change gets swallowed by the !Animating
        // guard, leaving the window dimmed (invisible) until the watchdog fires.
        // A RESTORE flight already growing IS this same gesture's duplicate
        // MINIMIZEEND — restarting it mid-grow is a visible stutter; ignore it.
        DRect? reverseFrom = null;
        var adopted = IntPtr.Zero;
        var carry = DVec.Zero;
        var adoptedOpacity = double.NaN;
        if (rec.Animating)
        {
            // DEFENSIVE, not load-bearing: a real MINIMIZEEND arrives after the shell has
            // already un-iconic'd the window, and ContinueRestore refuses to fly over a
            // visible window — so in practice this branch ends in "native restore" below.
            // The animated interruption is the CLICK path (BeginRestoreInterrupt), which
            // owns the window before the shell can. Kept because the alternative (deleting
            // it) would leak an adopted copy if a path ever reaches here.
            if (rec.FlightKind == FlightRestore) return;
            // INTERRUPTION: the collapse is still in the air. Grow back from where the
            // copy actually is — starting over from the icon would teleport the copy
            // to the dock for one frame. The copy itself is ADOPTED where possible:
            // cancelling and re-registering leaves 10-40ms with no copy over an
            // already-dimmed window, which is the blink on rapid dock clicks.
            if (rec.FlightKind == FlightMinimize && rec.OpenSpec is { } collapsing
                && collapsing.PushedRect.IsValid)
            {
                reverseFrom = collapsing.PushedRect;
                carry = collapsing.LastVelocity; // do not stop dead before turning around
                // …and continue from the opacity it is actually showing, not the settings
                // value: see AnimSpec.LastOpacityBytes (one-frame jump = the flash)
                adoptedOpacity = collapsing.LastOpacityBytes / 255.0;
                adopted = _engine.Detach(rec.AnimId);
                rec.FlightRelease?.Invoke();
                rec.FlightRelease = null;
                Log.Debug($"restore interrupt 0x{hwnd:X} {rec.Tag}: reversing from "
                          + $"({reverseFrom.Value.CenterX:F0},{reverseFrom.Value.CenterY:F0}) "
                          + $"v=({carry.VX:F2},{carry.VY:F2})px/ms"
                          + (adopted != IntPtr.Zero ? " (copy adopted)" : ""));
            }
            else
            {
                _engine.Cancel(rec.AnimId);
            }
            rec.Animating = false;
            rec.OpenSpec = null; // every other cancel site clears it — keep RectCache honest
        }

        ContinueRestore(rec, reverseFrom, adopted, carry, 0, adoptedOpacity);
        PublishRoutes();
    }

    /// <summary>
    /// The tail of a restore that may have to WAIT for the minimize's dim to land.
    ///
    /// Since the minimize no longer waits for its own curtain before taking off, a very
    /// fast click can deliver MINIMIZEEND while the dim is still on its sender lane. The
    /// old code simply returned in that case — and the copy it had just adopted (the one
    /// still on screen, mid-collapse) was never given back to anyone: it stayed frozen in
    /// mid-air for the rest of the session. Waiting the few milliseconds out is both
    /// cheap and the only way that copy gets an owner again.
    /// </summary>
    private void ContinueRestore(WindowRecord rec, DRect? reverseFrom, IntPtr adopted,
        DVec carry, int attempt, double adoptedOpacity = double.NaN)
    {
        var s = _settings;
        var hwnd = rec.Hwnd;

        if (rec.Animating)
        {
            // a newer gesture owns the window now — our copy has no owner left
            if (adopted != IntPtr.Zero) _engine.Unregister(adopted);
            return;
        }

        if (attempt < 10 && rec.DimPending != 0)
        {
            PostOnHost(10, () => ContinueRestore(rec, reverseFrom, adopted, carry, attempt + 1, adoptedOpacity));
            return;
        }

        // The restore can only be animated while the window is ICONIC: DWM is not
        // compositing it then, so the copy is the only thing on screen. If it is NOT
        // iconic the window is already being drawn at its final rectangle, and flying a
        // copy over it would read as a second window growing next to the real one.
        // (This used to say "veiled" — that mechanism was deleted in 0.9.18; the test is
        // IsIconic below and nothing else. Do not go looking for a veil.)
        if (!s.Enabled || s.MinimizeRestoreMode != AppSettings.ModeWinmotion
            || !NativeMethods.IsIconic(hwnd))
        {
            if (adopted != IntPtr.Zero) _engine.Unregister(adopted);
            Log.Debug($"restore skip 0x{hwnd:X} {rec.Tag}: enabled={s.Enabled} "
                      + $"iconic={NativeMethods.IsIconic(hwnd)} — native restore");
            return;
        }

        // Take off from the icon immediately, aiming at the pre-minimize rect.
        // Waiting for the restored LOCATIONCHANGE used to deadlock here: during the
        // iconic→restored transition the rect cache deliberately skips iconic
        // windows, and the one event that mattered could arrive while the flag was
        // still set — measured as a dimmed, invisible window for 2 seconds until the
        // watchdog gave it back. If the app repositions itself while restoring, the
        // flight's live target-follow (OpenSpec.To) corrects the landing mid-air.
        StartRestoreAnimation(rec,
            rec.LastVisibleRect.IsValid ? rec.LastVisibleRect : rec.LastRect, reverseFrom, adopted, carry,
            adoptedOpacity);
    }

    /// <summary>
    /// The restore the user actually sees: the window is STILL ICONIC when this starts,
    /// and only comes back when the flight lands.
    ///
    /// That is what makes it a real animation rather than a copy flying over an already
    /// visible window. The click that triggered it never reached Explorer (see
    /// ClickTracker.ClickDown), so nothing else is racing us to turn the window on.
    /// </summary>
    private bool StartRestoreFromIcon(IntPtr hwnd, WindowRecord rec, DRect iconRect, DRect to)
    {
        if (_shuttingDown || !_settings.Enabled) return false;
        if (_settings.MinimizeRestoreMode != AppSettings.ModeWinmotion) return false;
        if (!NativeMethods.IsWindow(hwnd) || !NativeMethods.IsIconic(hwnd)) return false;
        if (rec.Animating || rec.Landing) return false;
        if (!iconRect.IsValid || !to.IsValid) return false;

        UnparkCopy(); // a parked copy would otherwise be revealed mid-flight
        if (!TryRegisterThumbnail(hwnd, out var thumb)) return false;

        // no DWM restore transition underneath the growing copy
        WindowDimmer.SuppressTransitionsNow(hwnd);
        rec.TransitionsSuppressed = true;

        var s = _settings;
        var spec = new AnimSpec
        {
            SourceHwnd = hwnd,
            // the collapse ends on the icon with the WINDOW's aspect ratio; growing from
            // that same rectangle is what makes the two halves meet without a size jump
            From = FitInside(iconRect, to.W / Math.Max(1.0, to.H)),
            To = to,
            DurationMs = DurationOf(s.MinimizeDurationMs),
            Curve = s.OpenCurveKind,
            Overshoot = Math.Clamp(s.Overshoot, 0, 0.35),
            StartOpacity = Math.Clamp(s.StartOpacity, 0.3, 1.0),
            EndOpacity = 1.0,
            FadeInFraction = 0.08,
            FadeOutStartFraction = 1.0,
        };
        rec.LastVisibleRect = to;
        rec.OpenSpec = spec;
        rec.Animating = true;
        rec.FlightKind = FlightRestore;
        rec.FlightSeq = GestureSeq;   // which gesture this flight answers to
        rec.AnimStartedMs = Environment.TickCount64;
        rec.ClaimFgAtStart = NativeMethods.GetForegroundWindow();
        rec.ClaimGestureAtStart = GestureSeq;
        rec.ClaimStartedByUser = true;
        rec.ClaimStartMs = Environment.TickCount64;
        rec.Desired = DesiredState.Visible;
        // The window is COMING BACK: "minimized" stops being the truth the moment this
        // flight takes off, not when the window is finally shown.
        //
        // It used to be cleared only by MINIMIZEEND — which cannot fire while the window
        // stays iconic for the whole flight (that is the design). So every dock-click
        // restore ran with a stale Minimized=true, the landing saw "a newer gesture owns
        // the window" and dropped its copy instead of restoring, and the user watched the
        // window grow to full size and then vanish. Measured: 46f/371ms flight, window
        // still iconic afterwards, no reveal line at all.
        rec.Minimized = false;
        TakeOff(rec, thumb, spec, dwellRemoval: true, onOwned: () =>
        {
            rec.Animating = false;
            rec.FlightKind = FlightNone;
            rec.OpenSpec = null;
            Log.Info($"flight restore 0x{hwnd:X} {spec.FramesPushed}f {spec.ActualMs:F0}ms"
                     + $" iconic={NativeMethods.IsIconic(hwnd)} vis={NativeMethods.IsWindowVisible(hwnd)}"
                     + $" dim={WindowDimmer.IsDimmed(hwnd)}"
                     + (spec.Stalls > 0 ? $" ({spec.Stalls} stalls absorbed)" : ""));
        });
        Log.Info($"restore anim 0x{hwnd:X} {rec.Tag} from icon "
                  + $"({iconRect.CenterX:F0},{iconRect.CenterY:F0}) -> ({to.X:F0},{to.Y:F0} {to.W:F0}x{to.H:F0})");
        return true;
    }

    /// <summary>Runs on the watcher thread (marshalled from RectCache).</summary>
    private void StartRestoreAnimation(WindowRecord rec, DRect to, DRect? reverseFrom = null,
        IntPtr adoptThumb = default, DVec carry = default, double adoptedOpacity = double.NaN,
        bool owned = false)
    {
        var s = _settings;
        var hwnd = rec.Hwnd;
        // "Hidden" has two legitimate shapes now: an interrupted collapse leaves the
        // window ICONIC (we own the click, so the shell has not restored it yet), and a
        // restore over a still-minimized window (see StartRestoreFromIcon) does the same.
        // The old test only accepted a veiled window, which silently dropped every
        // interruption back to the native animation.
        if (!to.IsValid || !NativeMethods.IsIconic(hwnd))
        {
            if (adoptThumb != IntPtr.Zero) _engine.Unregister(adoptThumb);
            return;
        }

        // grow from the icon itself — symmetric with the collapse it came from.
        // NEVER walk UIA here: this runs on the watcher thread, right where the window
        // must reappear. A 30-80ms tree walk on this path is a visible dead gap.
        // Geometry gets us on screen immediately; UIA only refines the anchor for the
        // NEXT minimize, off-thread.
        // The live element follows a dragged/re-centred taskbar; a remembered rectangle
        // does not (see OnMinimizeStart). Live first, remembered second, in-place last.
        var iconRect = TaskbarLocator.TryGetIconForWindow(hwnd, out var liveIcon)
            ? liveIcon
            : rec.LastTaskbarIconRect.IsValid
                ? rec.LastTaskbarIconRect
                // no known button: grow from the window's own footprint (a soft
                // materialise in place) instead of inventing an icon position
                : FitInside(to, to.W / Math.Max(1.0, to.H));

        if (!rec.LastTaskbarIconRect.IsValid)
        {
            _ = Task.Run(() =>
            {
                if (!TaskbarLocator.TryGetByUiaPublic(hwnd, out var precise)) return;
                rec.LastTaskbarIconRect = precise;
            });
        }
        var anchor = iconRect.Center;
        // an interrupted collapse grows back from where its copy actually is
        var startRect = reverseFrom is { IsValid: true } rev
            ? rev
            : FitInside(iconRect, to.W / Math.Max(1.0, to.H));
        if (reverseFrom.HasValue) anchor = startRect.Center;

        var thumb = adoptThumb;
        if (thumb == IntPtr.Zero && !TryRegisterThumbnail(hwnd, out thumb))
        {
            return;
        }

        // the window is being un-minimized right now: without this it plays DWM's own
        // restore transition UNDER our growing copy
        WindowDimmer.SuppressTransitionsNow(hwnd);
        rec.TransitionsSuppressed = true;

        var spec = new AnimSpec
        {
            SourceHwnd = hwnd,
            // start exactly on the icon's footprint, with the window's aspect ratio —
            // the mirror image of the collapse's endpoint, so the two halves of the
            // gesture meet at the same rectangle (no size jump when they cross)
            From = startRect,
            To = to,
            DurationMs = DurationOf(s.MinimizeDurationMs),
            Curve = s.OpenCurveKind,
            Overshoot = Math.Clamp(s.Overshoot, 0, 0.35),
            StartOpacity = double.IsNaN(adoptedOpacity)
                ? Math.Clamp(s.StartOpacity, 0.3, 1.0)
                // same rule as the minimize side: continue from the real opacity, never
                // snap it up to a floor (that is a one-frame brightness step)
                : Math.Clamp(adoptedOpacity, 0.0, 1.0),
            EndOpacity = 1.0,
            // An ADOPTED copy is already visible on screen. Fading it in re-primes the
            // thumbnail at opacity 0, so the copy vanishes for the first 8% of the flight
            // and fades back — a 2-4 frame blink at exactly the moment the user is
            // watching the reversal. A fresh copy gets the normal ramp.
            FadeInFraction = adoptThumb == IntPtr.Zero ? 0.08 : 0,
            FadeOutStartFraction = 1.0,
            // reversal of a collapse: keep the speed it already had
            Spring = reverseFrom is { IsValid: true },
            Velocity0 = carry.Clamped(40.0, 25.0),
        };
        rec.OpenSpec = spec;
        rec.Animating = true;
        rec.FlightKind = FlightRestore;
        rec.FlightSeq = GestureSeq;   // which gesture this flight answers to
        rec.AnimStartedMs = Environment.TickCount64;
        rec.RaiseGen++;
        rec.ClaimFgAtStart = NativeMethods.GetForegroundWindow();
        rec.ClaimGestureAtStart = GestureSeq;
        rec.ClaimStartedByUser = owned;
        rec.ClaimStartMs = Environment.TickCount64;
        rec.Desired = DesiredState.Visible;
        // same rule as StartRestoreFromIcon: this flight exists to bring the window back,
        // so "the user left it minimized" must not survive it — a stale flag makes the
        // landing throw its copy away and the rescue blind (see LandRestoreVisual)
        rec.Minimized = false;
        TakeOff(rec, thumb, spec, dwellRemoval: true, onOwned: () =>
        {
            rec.Animating = false;
            rec.FlightKind = FlightNone;
            rec.OpenSpec = null;
            Log.Info($"flight restore 0x{hwnd:X} {spec.FramesPushed}f {spec.ActualMs:F0}ms"
                     + $" iconic={NativeMethods.IsIconic(hwnd)} vis={NativeMethods.IsWindowVisible(hwnd)}"
                     + $" dim={WindowDimmer.IsDimmed(hwnd)}"
                     + (spec.Stalls > 0 ? $" ({spec.Stalls} stalls absorbed)" : ""));
            // two-phase hand-over lives in BeginLanding (opacity → style → alignment →
            // reveal). A cancel by a fresh minimize never reaches it, which is exactly
            // what keeps that gesture's dim intact.
        });
        Log.Info($"restore anim 0x{hwnd:X} {rec.Tag} from ({anchor.X:F0},{anchor.Y:F0})");
    }

    private void BindLaunch(WindowRecord rec, long createdMs)
    {
        rec.BoundLaunch = null;
        rec.LaunchPressSeq = 0;
        rec.LaunchLinked = false;
        rec.LaunchFgAtPress = IntPtr.Zero;
        rec.ClaimAnchorRect = default;
        rec.ClaimAnchorPoint = default;
        rec.ClaimAnchorTick = 0;
        rec.Origin = null;
        var ring = Volatile.Read(ref _launchRing);
        LaunchIntent? pick = null;
        for (var i = ring.Length - 1; i >= 0; i--)
        {
            var it = ring[i];
            if (it == null) continue;
            if (it.Tick64 > createdMs + 2) continue;      // a press AFTER this create cannot launch it
            if (createdMs - it.Tick64 > LaunchIntentMaxMs) continue;
            pick = it;
            break;
        }
        if (pick == null) return;
        rec.BoundLaunch = pick;
        rec.LaunchPressSeq = pick.LastPressSeq > 0 ? pick.LastPressSeq : pick.Seq;
        rec.LaunchFgAtPress = pick.ForegroundAtPress;
        rec.LaunchLinked = true;
        rec.Origin = pick.Point;
        rec.ClaimAnchorPoint = pick.Point;
        rec.ClaimAnchorTick = pick.Tick64;
        if (pick.OnTaskbar && pick.RouteRect.IsValid) rec.ClaimAnchorRect = pick.RouteRect;
        else
        {
            var (srcRect, _, _) = pick.Source;
            if (srcRect.IsValid) rec.ClaimAnchorRect = srcRect;
        }
        Log.Debug($"open intent 0x{rec.Hwnd:X}: accept source={pick.PressKind} pressAge={createdMs - pick.Tick64}ms "
                  + $"seq={pick.Seq} onTaskbar={pick.OnTaskbar} route={pick.RouteRect.IsValid}");
    }

    /// <summary>
    /// Where the flight starts, in order of EVIDENCE — the launch bound at CREATE,
    /// fresh recorded origin, configured fallback, window centre. Never reads the live
    /// press ring: a later click cannot change where this window came from.
    /// </summary>
    private DPoint ResolveAnchor(WindowRecord rec, DRect windowRect)
    {
        var s = _settings;
        AnchorRect = default;
        AnchorName = "";

        var it = rec.BoundLaunch;
        if (it != null)
        {
            var (srcRect, kind, name) = it.Source;
            if (it.OnTaskbar)
            {
                if (it.RouteRect.IsValid)
                {
                    AnchorRect = it.RouteRect;
                    AnchorName = it.RouteName;
                    AnchorSource = "taskbar-press";
                    return it.RouteRect.Center;
                }
                AnchorSource = "taskbar-press";
                return it.Point;
            }
            if (OriginOnSameMonitor(it.Point, windowRect))
            {
                if (kind == "desktop-item" && srcRect.IsValid)
                {
                    AnchorRect = srcRect;
                    AnchorName = name;
                    AnchorSource = "desktop-item";
                    return srcRect.Center;
                }
                if (it.PressKind == "desktop" || kind == "desktop-estimated")
                {
                    AnchorSource = "press-estimated";
                    return it.Point;
                }
                AnchorSource = "press";
                return it.Point;
            }
            // Cross-monitor launch: stay on the WINDOW's monitor instead of falling
            // back to another monitor's taskbar icon.
            AnchorSource = "press-clamped";
            return ClampToMonitor(it.Point, windowRect);
        }

        if (rec.Origin.HasValue && OriginOnSameMonitor(rec.Origin.Value, windowRect))
        {
            AnchorSource = "record";
            return rec.Origin.Value;
        }

        // No click evidence at all (keyboard / Win+E / API launch): the configured fallback.
        if (s.UnknownOriginFallback == "taskbar"
            && TaskbarLocator.TryGetIconForWindow(rec.Hwnd, out var icon))
        {
            AnchorSource = "icon-cache";
            Log.Info($"open 0x{rec.Hwnd:X}: anchor source=icon-cache (no launch evidence) at "
                     + $"({icon.CenterX:F0},{icon.CenterY:F0})");
            return icon.Center;
        }

        AnchorSource = "window-centre";
        return windowRect.Center;
    }

    private static DPoint ClampToMonitor(DPoint pt, DRect windowRect)
    {
        var mon = NativeMethods.MonitorFromPoint(
            new NativeMethods.POINT { X = (int)windowRect.CenterX, Y = (int)windowRect.CenterY },
            NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (mon == IntPtr.Zero) return pt;
        var mi = new NativeMethods.MONITORINFO
        {
            cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>(),
        };
        if (!NativeMethods.GetMonitorInfoW(mon, ref mi)) return pt;
        return new DPoint(
            Math.Clamp((int)pt.X, mi.rcMonitor.Left, mi.rcMonitor.Right - 1),
            Math.Clamp((int)pt.Y, mi.rcMonitor.Top, mi.rcMonitor.Bottom - 1));
    }

    /// <summary>
    /// Measures the desktop item under the press, off the hook thread. Only started when
    /// the press actually landed on the desktop (see OnPressStarted). Until it completes
    /// the intent's source is "press" and ResolveAnchor reports press-estimated at the
    /// press point — never icon-cache.
    /// </summary>
    private static void ProbeDesktopItem(LaunchIntent intent)
    {
        var listView = intent.DesktopListView;
        if (listView == IntPtr.Zero)
        {
            intent.SetSource(default, "desktop-estimated", string.Empty);
            return;
        }
        _ = Task.Run(() =>
        {
            try
            {
                if (TaskbarLocator.TryGetDesktopItemAt(listView, intent.Point, out var rect, out var name))
                {
                    intent.SetSource(rect, "desktop-item", name);
                    return;
                }
            }
            catch { /* UIA is best-effort */ }
            intent.SetSource(default, "desktop-estimated", string.Empty);
        });
    }

    private static bool PressIsOnDesktop(DPoint pt)
    {
        var h = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = (int)pt.X, Y = (int)pt.Y });
        if (h == IntPtr.Zero) return false;
        var root = NativeMethods.GetAncestor(h, NativeMethods.GA_ROOT);
        var cls = WindowHelpers.GetClassName(root != IntPtr.Zero ? root : h);
        if (cls.Length == 0) cls = WindowHelpers.GetClassName(h);
        return cls is "Progman" or "WorkerW" or "SHELLDLL_DefView" or "SysListView32";
    }

    /// <summary>A cloaked window (DWMWA_CLOAKED) is invisible to the user no matter
    /// what IsWindowVisible claims — UWP's ApplicationFrameHost shows its frame window
    /// while the content is still assembling, and treating that as "visible" used to
    /// cancel the dim and lose every Store-app animation.</summary>
    internal static bool IsCloaked(IntPtr hwnd)
        => NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out var c, 4) == 0 && c != 0;

    private static bool IsCandidate(IntPtr hwnd)
        => WindowFilter.IsTopLevel(hwnd)
           && !WindowFilter.IsIgnoredClass(hwnd)
           && WindowFilter.LooksLikeAppWindow(hwnd)
           && !WindowFilter.IsFullscreen(hwnd);

    /// <summary>
    /// May this window fly?
    ///
    /// <paramref name="heldByUs"/> is not a hint, it is the whole distinction between
    /// two questions this method used to answer with one set of rules — and that
    /// conflation is the bug behind “第一次打开没有动画”, measured on PhotoCraft
    /// on v0.9.38:
    ///
    ///   · the create dim landed BEFORE the first show (alpha 4, 438ms of cross-process
    ///     style write), so the window was invisible and there was no frame to protect;
    ///   · 132ms later the SHOW handler read a transient borderless-maximized frame as
    ///     "fullscreen" (the window was still settling: 2904x1824 borderless at t=877,
    ///     caption at t=1002, borderless again at t=1035, settled 2904x1728 at t=1053 —
    ///     four flips in 158ms), latched the record and spent another 281ms restoring.
    ///
    /// The user watched ~900ms of empty desktop, then the window simply appeared. The
    /// dim had won the race; this verdict threw the win away.
    ///
    /// So: every test BELOW the geometry line is a reading of the current instant, and
    /// an instant is only authoritative about a window the user can see. A window we
    /// are holding at alpha 4 can still be vetoed by facts that make a flight
    /// impossible (gone, minimized, no content) — never by where its borders happen to
    /// be during a resize it is still in the middle of.
    /// </summary>
    private bool IsOpenAnimatable(IntPtr hwnd, bool heldByUs, out string reason)
    {
        reason = "";
        if (!NativeMethods.IsWindow(hwnd) || !NativeMethods.IsWindowVisible(hwnd)) { reason = "not visible"; return false; }
        // No rectangle exists while iconic: every live read answers the -32000 sentinel,
        // so there is nowhere to fly to, no matter who holds the dim.
        if (NativeMethods.IsIconic(hwnd)) { reason = "iconic"; return false; }
        // Cloaked is about CONTENT readiness, not geometry — the frame exists but the
        // app has not assembled what goes in it. Flying now flies an empty rectangle.
        // The decloak hook is the only correct trigger, so this veto stands for everyone.
        if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out var cloaked, 4) == 0
            && cloaked != 0) { reason = $"cloaked={cloaked}"; return false; }

        // ---- geometry line: only a window that is actually on screen is described ----
        // Fullscreen is a hard veto for EVERYONE, including a dim we already hold:
        // letting heldByUs bypass it made the same game animate or not animate
        // depending on which side of the race the dim landed.
        if (WindowFilter.IsFullscreen(hwnd)) { reason = "fullscreen"; return false; }
        if (heldByUs) return true;
        var rect = WindowHelpers.GetRect(hwnd);
        if (!rect.IsValid || rect.W < 80 || rect.H < 60) { reason = "rect too small"; return false; }
        return true;
    }

    private void StartOpenAnimation(WindowRecord rec)
    {
        var s = _settings;
        var hwnd = rec.Hwnd;
        // this flight is the user focusing the window — pre-warm its taskbar-button
        // cache so a later minimize takes off/lands on the exact icon
        WarmTaskbarAnchor(hwnd);
        var to = rec.LastVisibleRect;
        if (!to.IsValid) to = WindowHelpers.GetVisibleRect(hwnd);
        if (!to.IsValid && _rects.TryGetVisible(hwnd, out var cached) && cached.IsValid) to = cached;
        // Last resort, and knowingly in the WRONG space (GetWindowRect, 11px/side too big
        // at 150%): four sources are empty, which means the window is unusual (cloaked,
        // being destroyed, or not composited at all). One flight that is a border too wide
        // beats no flight — the copy still lands where the window is, and the reveal
        // re-aligns it. Do not "fix" this by scaling; scaling cannot remove a border.
        if (!to.IsValid) to = WindowHelpers.GetRect(hwnd);
        if (!to.IsValid)
        {
            Log.Debug($"open skip 0x{hwnd:X}: no valid rect");
            WindowDimmer.RestoreAsync(hwnd);
            // the caller already switched DWM's transition off for this window; bailing
            // without lifting it costs the window its own minimize/restore animation for
            // the rest of the session (measured as "leaked suppression lifted" a second
            // later by the watchdog)
            WindowDimmer.LiftTransitionsAsync(hwnd);
            rec.TransitionsSuppressed = false;
            return;
        }
        rec.LastVisibleRect = to;

        // "从哪来": resolved from the real click when there is one, otherwise from the
        // user's configured fallback. A cross-monitor origin would be wrong, so the
        // resolver keeps the anchor on the window's own monitor.
        AnchorSource = "none";
        var anchor = ResolveAnchor(rec, to);

        // The click that opened this window landed on its taskbar button: record that
        // button for THIS hwnd, keyed with the snapshot generation it came from — never a
        // process-wide entry and never for a click that was on some other button.
        if (rec.BoundLaunch is { OnTaskbar: true } bl && bl.RouteRect.IsValid
            && (bl.RouteHwnd == IntPtr.Zero || bl.RouteHwnd == hwnd))
            TaskbarLocator.RememberLaunch(hwnd, bl.RouteRect, bl.SnapshotAtMs);

        if (!TryRegisterThumbnail(hwnd, out var thumb))
        {
            Log.Debug($"open skip 0x{hwnd:X}: thumbnail register failed");
            WindowDimmer.RestoreAsync(hwnd);
            WindowDimmer.LiftTransitionsAsync(hwnd);
            rec.TransitionsSuppressed = false;
            return;
        }

        // ------------------------------------------------------------------
        // WHERE IT COMES FROM — the dock icon itself.
        //
        // This used to be "the window at 42%, centred on the click point, lifted 8px
        // clear of the bar". Three things were wrong with it, and all three were
        // visible on a 1324x920 window:
        //   · 42% is 556px — six icons wide. A seed that big cannot sit on the bar, so
        //     it had to be lifted clear, and the lift is precisely what severed the
        //     visual link to the icon the user clicked: the copy appeared in mid-air,
        //     a whole window-height above the dock.
        //   · a seed that is already a third of the screen reads as "a window popped
        //     into existence", not as "my app grew out of what I clicked".
        //   · a 6% fade-in made even that appearance a ghost rather than an object.
        //
        // macOS grows the window out of the icon, and the icon is what the eye tracks.
        // It is also the only seed small enough to sit ON the bar without disturbing
        // its neighbours — so nothing needs lifting, and the flight has a real origin.
        // ------------------------------------------------------------------
        var startRect = ResolveOpenStartRect(to, anchor,
            anchorIsClick: AnchorSource is "taskbar-press" or "icon-cache" or "press"
                           or "desktop-item" or "press-estimated",
            measuredSource: AnchorRect);

        var spec = new AnimSpec
        {
            SourceHwnd = hwnd,
            // Grow out of the click point itself: the first frame is a small copy of the
            // window CENTERED on the icon that was clicked. (Scaling the target rect
            // around the anchor instead would start the flight a third of the way to the
            // window — the copy would appear in mid-air, detached from the click.)
            From = startRect,
            To = to,
            DurationMs = DurationOf(s.OpenDurationMs),
            Curve = s.OpenCurveKind,
            Overshoot = Math.Clamp(s.Overshoot, 0, 0.35),
            StartOpacity = Math.Clamp(s.StartOpacity, 0.3, 1.0),
            EndOpacity = 1.0,
            // No ramp: the seed sits exactly on the icon it came from, so a fade would
            // read as a ghost materialising on the dock instead of as the icon growing.
            // (The old 6% ramp existed because the old seed was 556px of nothing in
            // mid-air — it needed softening. A 74x52 copy on its own icon does not.)
            FadeInFraction = 0,
            // Hold the chosen opacity for the whole flight and resolve to fully opaque
            // only in the last 10%. With the old default (1.0 = fade in step with the
            // easing) the control was imperceptible: OutQuint reaches e≈0.97 within 40%
            // of the flight, so even 30% opacity was back to 100% almost immediately and
            // users rightly concluded the slider did nothing.
            FadeOutStartFraction = 1.0,
        };
        rec.OpenSpec = spec;

        // the launch card makes the flight visible from the first frame even while
        // the real window has not painted anything yet (cold start); it dissolves
        // itself at 65% of the flight, and immediately if the animation is cancelled.
        // Off by default: a card materialising at the click point is itself a small
        // flash, and with the dim now usually winning before first composition the
        // copy — not the card — is the first thing on screen anyway.
        var splash = s.CardEnabled ? SplashCard.TryCreate(anchor, hwnd, spec.DurationMs) : null;

        rec.EverAnimated = true;
        rec.Animating = true;
        rec.FlightKind = FlightOpen;
        rec.FlightSeq = GestureSeq;   // which gesture this flight answers to
        rec.AnimStartedMs = Environment.TickCount64;
        rec.RaiseGen++;
        rec.ClaimFgAtStart = rec.LaunchLinked && rec.LaunchFgAtPress != IntPtr.Zero
            ? rec.LaunchFgAtPress
            : NativeMethods.GetForegroundWindow();
        rec.ClaimGestureAtStart = rec.LaunchLinked ? rec.LaunchPressSeq : GestureSeq;
        rec.ClaimStartedByUser = rec.LaunchLinked || (rec.BoundLaunch != null && rec.BoundLaunch.Seq > 0 && rec.Origin.HasValue);
        rec.ClaimStartMs = Environment.TickCount64;
        rec.Desired = DesiredState.Visible;
        Interlocked.Increment(ref _openAnimated);
        TakeOff(rec, thumb, spec, dwellRemoval: true, onOwned: () =>
        {
            rec.Animating = false;
            rec.FlightKind = FlightNone;
            rec.OpenSpec = null;
            // frame count vs. ideal tells us whether DwmFlush is actually pacing us:
            // 24 frames for a 393ms flight at 60Hz. Hundreds means it is not blocking.
            // Info, not Debug: this one line is the field evidence for "this flight
            // looked steppy" — frames vs duration tells a smooth flight from a starved
            // one without asking the user to run with --verbose.
            Log.Info($"flight open 0x{hwnd:X} {spec.FramesPushed}f {spec.ActualMs:F0}ms "
                     + $"({spec.DurationMs:F0}ms planned"
                     + (spec.Stalls > 0 ? $", {spec.Stalls} stalls absorbed" : "") + ")");
            // the pixel hand-back is NOT here: BeginLanding owns it and runs it in the
            // right order (opacity → style → alignment → reveal). Doing a phase-1
            // restore from the completion as well used to race the hand-over.
        }, splash: splash, claimed: rec.ClaimStartedByUser);
        // Info, and carrying the effective parameters: this single line is the only way
        // to answer "I changed the settings and nothing happened" from field data —
        // curve, duration, seed scale, overshoot and opacity as the ANIMATOR got them,
        // not as the settings file claims.
        Log.Info($"open anim 0x{hwnd:X} {rec.Tag} curve={spec.Curve} dur={spec.DurationMs:F0}ms "
                 + $"seed={startRect.W:F0}x{startRect.H:F0} over={spec.Overshoot:F2} op={spec.StartOpacity:F2} "
                 + $"from ({startRect.X:F0},{startRect.Y:F0}) -> ({to.X:F0},{to.Y:F0} {to.W:F0}x{to.H:F0}) "
                 + $"anchor={AnchorSource}@({anchor.X:F0},{anchor.Y:F0})"
                 + (AnchorRect.IsValid ? $" src={AnchorRect.W:F0}x{AnchorRect.H:F0}" : " src=estimated")
                 + (AnchorName.Length > 0 ? $" name='{AnchorName}'" : ""));
    }

    /// <summary>
    /// Every window WinMotion opens for itself — the settings page, and anything added
    /// later — is animated by this method instead of by the watcher.
    ///
    /// The watcher cannot do it: SetWinEventHook is installed with WINEVENT_SKIPOWNPROCESS
    /// (a window animator that animates its own event pump is a feedback loop), and a
    /// WinForms window is already visible inside CreateWindowEx, so the take-over budget
    /// is gone before any external observer could react. The result was the app whose
    /// own settings page appeared instantly while every other window flew in — the
    /// "它自己竟然没有动画" report.
    ///
    /// Same machinery as any other open flight (thumbnail copy on the overlay, dim
    /// through the ledger, two-phase hand-over at the landing), only the origin is
    /// passed in explicitly: it is where the user clicked the tray icon.
    ///
    /// Returns false when the copy cannot be registered at all; the caller then falls
    /// back to a plain fade so the page is never frozen mid-show.
    /// </summary>
    public bool AnimateOwnWindow(IntPtr hwnd, DPoint origin)
    {
        if (_shuttingDown || !_settings.Enabled) return false;
        var host = _watcher.Host;
        if (host == null || !NativeMethods.IsWindow(hwnd)) return false;
        // registered on the CALLING thread so this method can answer synchronously;
        // DWM thumbnail handles are process-wide, not thread-affine
        if (!TryRegisterThumbnail(hwnd, out var thumb)) return false;
        host.BeginOnHost(() => AnimateOwnWindowCore(hwnd, origin, thumb));
        return true;
    }

    private void AnimateOwnWindowCore(IntPtr hwnd, DPoint origin, IntPtr thumb)
    {
        WindowRecord? rec = null;
        try
        {
            var s = _settings;
            if (_shuttingDown || !s.Enabled || !NativeMethods.IsWindow(hwnd))
            {
                _engine.Unregister(thumb);
                return;
            }
            var to = WindowHelpers.GetVisibleRect(hwnd);
            if (!to.IsValid || to.W < 80 || to.H < 60)
            {
                _engine.Unregister(thumb);
                return;
            }

            var startRect = ResolveOpenStartRect(to, origin, anchorIsClick: true);

            rec = GetOrAddRecord(hwnd);
            rec.LastVisibleRect = to;
            rec.Tag = $"[{WindowHelpers.GetProcessName(hwnd)}|{WindowHelpers.GetClassName(hwnd)}]";

            var spec = new AnimSpec
            {
                SourceHwnd = hwnd,
                From = startRect,
                To = to,
                DurationMs = DurationOf(s.OpenDurationMs),
                Curve = s.OpenCurveKind,
                Overshoot = Math.Clamp(s.Overshoot, 0, 0.35),
                StartOpacity = Math.Clamp(s.StartOpacity, 0.3, 1.0),
                EndOpacity = 1.0,
                FadeInFraction = 0,
                FadeOutStartFraction = 1.0,
            };

            rec.OpenSpec = spec;
            rec.EverAnimated = true;
            rec.Animating = true;
            rec.FlightKind = FlightOpen;
            rec.FlightSeq = GestureSeq;   // which gesture this flight answers to
            rec.AnimStartedMs = Environment.TickCount64;
            rec.RaiseGen++;
            rec.ClaimFgAtStart = NativeMethods.GetForegroundWindow();
            rec.ClaimGestureAtStart = GestureSeq;
            rec.ClaimStartedByUser = true;
            rec.ClaimStartMs = Environment.TickCount64;
            rec.ClaimAnchorPoint = origin;
            rec.ClaimAnchorTick = Environment.TickCount64;

            Interlocked.Increment(ref rec.DimPending);
            WindowDimmer.HideAsyncOnScreen(hwnd, ok =>
            {
                // Decrement ON THE LANE, before any marshal. BeginOnHost silently drops the
                // call once the host is disposed; a decrement living inside it would then be
                // lost and DimPending would stay > 0 forever — which quietly exempts this
                // record from every leak check that tests `DimPending == 0`. TryDimAfterCreate
                // is written this way for the same reason.
                Interlocked.Decrement(ref rec.DimPending);
                _watcher.Host?.BeginOnHost(() =>
            {
                if (!ok)
                {
                    Log.Debug("self animation: dim refused — native show");
                    _engine.Unregister(thumb);
                    rec.Animating = false;
                    rec.FlightKind = FlightNone;
                    rec.OpenSpec = null;
                    return;
                }
                if (_shuttingDown)
                {
                    _engine.Unregister(thumb);
                    WindowDimmer.RestoreAsync(hwnd);
                    return;
                }
                rec.DimOk = true;
                rec.TransitionsSuppressed = true;
                TakeOff(rec, thumb, spec, dwellRemoval: true, onOwned: () =>
                {
                    rec.Animating = false;
                    rec.FlightKind = FlightNone;
                    rec.OpenSpec = null;
                    // Defensive: this window exists to be looked at. If anything put it
                    // away during the flight (a stray minimize, a shell quirk), bring it
                    // back — "点设置，页面没出现" is the one failure this path must not
                    // have. SW_SHOWNOACTIVATE: raising it is the caller's job.
                    if (NativeMethods.IsIconic(hwnd))
                    {
                        Log.Debug("self animation: window ended up iconic — restoring");
                        _ = NativeMethods.ShowWindowAsync(hwnd, NativeMethods.SW_SHOWNOACTIVATE);
                    }
                    Log.Info($"flight self 0x{hwnd:X} {spec.FramesPushed}f {spec.ActualMs:F0}ms "
                             + $"({spec.DurationMs:F0}ms planned)");
                });
                Log.Info($"self anim 0x{hwnd:X} curve={spec.Curve} dur={spec.DurationMs:F0}ms "
                         + $"seed={startRect.W:F0}x{startRect.H:F0} from "
                         + $"({startRect.X:F0},{startRect.Y:F0})");
                });
            });
        }
        catch (Exception ex)
        {
            Log.Error($"self animation failed: {ex.Message}");
            _engine.Unregister(thumb);
            if (rec != null)
            {
                rec.Animating = false;
                rec.FlightKind = FlightNone;
                rec.OpenSpec = null;
            }
            WindowDimmer.RestoreAsync(hwnd);
        }
    }

    /// <summary>
    /// Marks a flight as in flight: shows the overlay (thumbnails do not render onto a
    /// hidden destination) and re-asserts its topmost z-order, throttled — a full
    /// desktop SetWindowPos per flight is pure hot-path overhead when the overlay is
    /// already up and nobody has covered it.
    /// </summary>
    private void BeginFlight(IntPtr target, bool claimed)
    {
        Interlocked.Increment(ref _flights);
        // any flight raises the overlay above everything — a parked copy would then be
        // sitting ON TOP of its window instead of behind it
        UnparkCopy();
        var host = _watcher.Host;
        if (host == null) return;
        // Place the layer in the target's band: claimed above fg/taskbar, background
        // below the foreground. UNCONDITIONAL placement each flight (a queued hide from
        // a previous flight could otherwise land after this show).
        host.ShowForFlight(target, claimed);
    }

    /// <summary>
    /// Releases a flight. The overlay is hidden the moment the LAST copy leaves the
    /// screen: a hidden window cannot be turned into a full-screen "(not responding)"
    /// ghost by a stalled watcher, and DWM stops compositing a full-desktop surface
    /// while nothing animates.
    /// </summary>
    private void EndFlight()
    {
        var n = Interlocked.Decrement(ref _flights);
        if (n <= 0)
        {
            // a stray double-release must never wedge the counter negative forever —
            // that would pin the full-screen overlay above every window until exit
            if (n < 0) Interlocked.Exchange(ref _flights, 0);
            // PARK, do not hide: a hide costs DWM a 16ms surface allocation on the next
            // flight, and that allocation lands exactly where the user is watching
            try { _watcher.Host?.ParkIdle(); }
            catch (ObjectDisposedException) { } // exit raced a dwell tick: nothing left to park
            catch (InvalidOperationException) { }
            // RE-ARM THE PRE-PARK for whatever is foreground now.
            //
            // BeginFlight() unparked the copy and OnForeground() is the only other place
            // that re-parks. So after a flight the window in front had NO copy standing
            // behind it until the user happened to click something else — and the next
            // minimize could only start one composition AFTER the window vanished, which
            // is the single frame of desktop showing through: "有时候闪一下". Parking here
            // makes the pre-park unconditional instead of a side effect of a foreground
            // change that may never come.
            var fg = _currentFg;
            if (fg != IntPtr.Zero) _watcher.Host?.BeginOnHost(() => ApplyPark(fg));
        }
    }

    /// <summary>Exactly-once release for one flight's overlay accounting. Three
    /// completion styles meet here - immediate (minimize), delayed-cover (the 150ms
    /// landing dwell) and exception (the engine swallows callback throws, so the
    /// balance has to be restored by us). Centralised because the copy-pasted
    /// local-function version had its claim order inverted once already.</summary>
    internal sealed class Flight
    {
        private readonly Action _release;
        private int _state; // 0 live, 1 scheduled, 2 done
        public Flight(Action release) => _release = release;
        public void MarkScheduled() => Interlocked.Exchange(ref _state, 1);
        public void End() { if (Interlocked.Exchange(ref _state, 2) != 2) _release(); }
        public void EndIfLive() { if (Interlocked.CompareExchange(ref _state, 2, 0) == 0) _release(); }
        /// <summary>True once this flight's overlay accounting was released. A delayed
        /// guard must check it BEFORE trusting a thumbnail handle: DWM recycles handle
        /// values, and unregistering a recycled one kills a newer flight's copy.</summary>
        public bool IsDone => Volatile.Read(ref _state) == 2;
    }

    /// <summary>
    /// Shared flight take-off: paints frame zero on this thread (before the animator
    /// can ever wake), starts the flight, and wires the exactly-once overlay release
    /// around the completion. The three flows differ only in what happens while the
    /// completion still owns the record (<paramref name="onOwned"/>) and in how the
    /// covering copy leaves: minimize unregisters immediately (the copy already faded
    /// to zero on the icon — nothing needs covering), open/restore keep it for a
    /// 150ms dwell so the two-phase hand-over swaps the window's state UNDER the copy.
    /// Centralised because the copy-pasted local-function version had its claim order
    /// inverted once already in an earlier inline copy, which ate the scheduled
    /// state and pinned the overlay visible).
    /// </summary>
    private void TakeOff(WindowRecord rec, IntPtr thumb, AnimSpec spec, bool dwellRemoval,
        Action? onOwned = null, SplashHandle? splash = null, bool claimed = true)
    {
        var flight = PrimeFlight(thumb, spec, false, claimed);
        WireFlight(rec, thumb, spec, flight, dwellRemoval, onOwned, splash);
    }

    /// <summary>
    /// Puts the overlay up and paints frame zero — without starting the animator.
    ///
    /// A flight's first frame is a copy of the window drawn ON the window, i.e. pixels
    /// the user is already looking at. Doing this BEFORE the window is hidden is what
    /// makes the minimize path flash-free: the screen never contains a frame with
    /// neither the window nor its copy (see OnMinimizeStart). The returned
    /// <see cref="Flight"/> owns the overlay accounting and must be wired with
    /// <see cref="WireFlight"/> or released directly.
    /// </summary>
    private Flight PrimeFlight(IntPtr thumb, AnimSpec spec, bool alreadyOnScreen = false, bool claimed = true)
    {
        if (alreadyOnScreen)
        {
            // the copy is already composited exactly where the flight starts: no show, no
            // property write, nothing that could cost a composition
            Interlocked.Increment(ref _flights);
            spec.PushedRect = spec.From;
            return new Flight(EndFlight);
        }
        var t0 = Environment.TickCount64;
        BeginFlight(spec.SourceHwnd, claimed);
        var t1 = Environment.TickCount64;
        try { _engine.Prime(thumb, spec); }
        catch { EndFlight(); throw; } // a Prime throw would strand the flight counter
        var t2 = Environment.TickCount64;
        if (Log.Verbose && (t1 - t0 > 3 || t2 - t1 > 3))
            Log.Debug($"prime cost: show={t1 - t0}ms props={t2 - t1}ms");
        return new Flight(EndFlight);
    }

    /// <summary>Starts the animator for a copy that is already on screen.</summary>
    private void WireFlight(WindowRecord rec, IntPtr thumb, AnimSpec spec, Flight flight,
        bool dwellRemoval, Action? onOwned, SplashHandle? splash = null)
    {
        // an adopter (interruption hand-over) releases this when it takes the copy over
        rec.FlightRelease = flight.End;
        long animId = 0;
        animId = _engine.Play(thumb, spec, natural =>
        {
            var owned = false;
            try
            {
                // watcher thread — natural completion OR cancel (window died / hid).
                // Record bookkeeping is only touched if this is still the animation
                // that owns the window; a superseded completion must not clear a
                // newer flight.
                if (rec.AnimId == animId)
                {
                    owned = true;
                    onOwned?.Invoke();
                }
                splash?.Dissolve();

                if (!dwellRemoval)
                {
                    // minimize: the copy already faded to zero ON the icon and the dim
                    // stays with the minimized window — there is nothing to reveal
                    _engine.Unregister(thumb);
                    flight.End();
                    return;
                }

                // natural == false means Cancel(): a newer gesture (minimize / restore /
                // a fresh show) took the window over. It owns the dim now; restoring
                // anything here would make a window visible mid-ITS-animation.
                if (!natural || !owned || _shuttingDown || !_settings.Enabled)
                {
                    _engine.Unregister(thumb);
                    flight.End();
                    return;
                }

                // Claim the release BEFORE scheduling anything: from here on the
                // hand-over owns the flight and the finally must not double-release.
                flight.MarkScheduled();
                BeginLanding(rec, thumb, spec, flight);
            }
            finally { flight.EndIfLive(); }
        });
        rec.AnimId = animId;
    }

    /// <summary>
    /// Puts away a copy that was primed but never started. Called from every gesture
    /// that can arrive inside the priming gap (see <see cref="WindowRecord.Primed"/>);
    /// idempotent, and it releases the overlay accounting so the overlay still hides
    /// itself when nothing else is flying.
    /// </summary>
    private void AbortPrimedCopy(WindowRecord rec)
    {
        if (!rec.Primed) return;
        var thumb = rec.PrimeThumb;
        rec.Primed = false;
        rec.PrimeThumb = IntPtr.Zero;
        if (thumb != IntPtr.Zero) _engine.Unregister(thumb);
        var release = rec.FlightRelease;
        rec.FlightRelease = null;
        release?.Invoke();
        rec.OpenSpec = null;
        if (rec.FlightKind == FlightMinimize) rec.FlightKind = FlightNone;
    }

    /// <summary>
    /// Landing hand-over. The copy keeps covering the window until the window is a
    /// completely normal window again, and only then is the copy removed:
    ///
    ///   1. phase 1 restores opacity (alpha only, style still ours),
    ///   2. phase 2 removes the layered style and lifts the transition suppression —
    ///      this is the step that makes DWM rebuild the window's surface, so it MUST
    ///      happen behind the copy, not after it leaves (the old order revealed first
    ///      and rebuilt in plain sight = the "打开完之后闪一下"),
    ///   3. the copy is re-aimed at the window's CURRENT visible rect so the pixels
    ///      line up frame-perfect at the reveal (apps resize during the landing),
    ///   4. only then is the thumbnail unregistered.
    ///
    /// Every step waits for the sender lane to report success; a stalled lane (frozen
    /// target app) leaves the copy up instead of revealing a window that is still at
    /// alpha 4 — that was a real one-frame black-out on busy machines.
    /// </summary>
    private void BeginLanding(WindowRecord rec, IntPtr thumb, AnimSpec spec, Flight flight)
    {
        // two composition periods: enough for DWM to present the exact landing frame
        // and the restored surface before anything is revealed
        var coverUntil = Environment.TickCount64
                         + (long)Math.Clamp(AnimationEngine.CompositionPeriodMs * 2.0, 20, 60);

        // Absolute safety net: every step below waits for a sender-lane callback, and a
        // lane wedged inside a frozen owner would otherwise keep the full-screen overlay
        // up for the rest of the session. Ending twice is a no-op by design (Flight is
        // exactly-once), and unregistering a copy that is already gone just fails.
        var lg = ++rec.LandingGen;
        rec.RaiseGen++;
        spec.LandingGen = lg;
        rec.LandingThumb = thumb;
        rec.LandingSpec = spec;
        rec.LandingRelease = flight.End;
        PostOnHost(4000, () => LandingRescue(rec, thumb, flight, 0, lg));

        rec.Landing = true;
        LandRestoreVisual(rec, thumb, spec, flight, 0, coverUntil);
    }

    /// <summary>
    /// Holds the frozen cover for a fixed, window-class-based budget, then reveals only
    /// when the window is non-iconic, visible and its live rectangle is aligned with the
    /// covered rectangle. Screen-pixel sampling is gone (it read the cover itself). At
    /// the 280ms ceiling the cover is KEPT and ownership moves to LandingRescue — the
    /// old code cleared the freeze at 280ms even while the window was still iconic.
    /// </summary>
    private void WaitForFirstPaint(WindowRecord rec, IntPtr thumb, AnimSpec spec, Flight flight,
        int gen, int lg, OverlayHost host, long startMs)
    {
        if (rec.LandingGen != lg) return;
        if (LandingSuperseded(rec, flight, gen, "landing reveal")) return;
        if (CancelLandingForMinimize(rec, thumb, flight, gen)) return;
        var hwnd = rec.Hwnd;
        if (rec.HiddenByApp || !NativeMethods.IsWindow(hwnd))
        {
            CleanupLanding(rec, thumb, flight, lg, rec.HiddenByApp ? "app hid window" : "window gone");
            return;
        }
        var elapsed = Environment.TickCount64 - startMs;
        var hold = FirstPaint.HoldMsFor(hwnd);
        if (elapsed < hold)
        {
            var delay = (int)Math.Clamp(hold - elapsed, 4, FirstPaint.PollMs);
            PostOnHost(delay, () => WaitForFirstPaint(rec, thumb, spec, flight, gen, lg, host, startMs));
            return;
        }
        if (NativeMethods.IsIconic(hwnd) || !NativeMethods.IsWindowVisible(hwnd))
        {
            if (elapsed < FirstPaint.MaxHoldMs)
            {
                // our own restore has not taken yet: keep the cover, only re-show (never
                // arm a second raise chain from here)
                ShowGuarded(hwnd, NativeMethods.SW_RESTORE);
                var delay = (int)Math.Clamp(FirstPaint.MaxHoldMs - elapsed, 4, FirstPaint.PollMs);
                PostOnHost(delay, () => WaitForFirstPaint(rec, thumb, spec, flight, gen, lg, host, startMs));
                return;
            }
            Log.Info($"landing 0x{hwnd:X}: still hidden after {elapsed}ms — keeping cover, handing to rescue");
            LandingRescue(rec, thumb, flight, 0, lg);
            return;
        }
        // Visible: align the frozen picture to the window's LIVE rectangle before reveal.
        var live = WindowHelpers.GetVisibleRect(hwnd);
        if (live.IsValid && live.IsOnScreen)
        {
            var delta = spec.PushedRect.IsValid ? RectDelta(live, spec.PushedRect) : 0.0;
            if (delta > 1.0 && elapsed < FirstPaint.MaxHoldMs + 160)
            {
                // Align the cover to the live rectangle, give the aligned picture one
                // composition to present, then re-check.
                host.AlignFreeze(hwnd, live);
                spec.PushedRect = live;
                PostOnHost(FrameWaitMs(), () => WaitForFirstPaint(rec, thumb, spec, flight, gen, lg, host, startMs));
                return;
            }
        }
        host.ClearFreeze(hwnd);
        if (rec.LandingSpec == spec)
        {
            rec.LandingThumb = IntPtr.Zero;
            rec.LandingSpec = null;
            rec.LandingRelease = null;
        }
        rec.Landing = false;
        flight.End();
        Log.Info($"landing 0x{hwnd:X}: revealed after {elapsed}ms (fixed hold {hold}ms, ceiling {FirstPaint.MaxHoldMs}ms, "
                 + $"{spec.PushedRect.W:F0}x{spec.PushedRect.H:F0}) dir=restore source=fixed-hold");
        RevealFrontAfterCover(rec, "restore-landing");
        PublishRoutes();
    }

    /// <summary>Clears every piece of landing ownership on an exit path.</summary>
    private void CleanupLanding(WindowRecord rec, IntPtr thumb, Flight flight, int lg, string why)
    {
        if (lg >= 0 && rec.LandingGen != lg) return;
        Interlocked.Increment(ref _openCancelled);
        var hwnd = rec.Hwnd;
        try { _watcher.Host?.ClearFreeze(hwnd); } catch (ObjectDisposedException) { }
        if (rec.LandingSpec != null) { rec.LandingThumb = IntPtr.Zero; rec.LandingSpec = null; rec.LandingRelease = null; }
        rec.Landing = false;
        if (thumb != IntPtr.Zero && _engine.IsRegistered(thumb)) _engine.Unregister(thumb);
        if (!flight.IsDone) flight.End();
        if (!rec.Animating && rec.TransitionsSuppressed)
        {
            WindowDimmer.LiftTransitionsAsync(hwnd);
            rec.TransitionsSuppressed = false;
            rec.TransitionLiftDueMs = 0;
        }
        Log.Debug($"landing 0x{hwnd:X}: cleaned up ({why})");
    }

    /// <summary>
    /// The landing's last line of defence. Survival is addressed by the landing
    /// generation/flag and the cover state — never by the thumbnail handle: the frozen
    /// branch unregisters that handle before WaitForFirstPaint, so the old check
    /// `!IsRegistered(thumb)` returned immediately and the 4s rescue was dead.
    /// </summary>
    private void LandingRescue(WindowRecord rec, IntPtr thumb, Flight flight, int attempt, int lg = -1)
    {
        if (lg >= 0 && (rec.LandingGen != lg || !rec.Landing)) return;
        if (lg < 0 && (flight.IsDone || !_engine.IsRegistered(thumb))) return;
        if (_shuttingDown || !NativeMethods.IsWindow(rec.Hwnd))
        {
            CleanupLanding(rec, thumb, flight, lg, "rescue: window gone");
            return;
        }
        attempt++;
        if (rec.Minimized || rec.Animating)
        {
            Log.Debug($"landing 0x{rec.Hwnd:X}: rescue yields to a newer gesture "
                      + $"(minimized={rec.Minimized} animating={rec.Animating})");
            CleanupLanding(rec, thumb, flight, lg, "rescue: superseded");
            return;
        }
        var fast = attempt <= 8;
        if (fast || attempt <= 16 || (attempt & 15) == 0)
            Log.Info($"landing 0x{rec.Hwnd:X}: hand-over did not finish — restoring the window (attempt {attempt})");

        EnsureOnScreen(rec.Hwnd);
        var outcome = WindowDimmer.ForceRestoreAndVerify(rec.Hwnd);
        if (outcome != WindowDimmer.RestoreOutcome.Restored)
        {
            if (attempt == 8)
                Log.Error($"landing 0x{rec.Hwnd:X}: restore unconfirmed after 8 fast attempts ({outcome}) — copy kept, retrying slowly");
            if (attempt == RescueWarnAttempts)
            {
                Interlocked.Increment(ref _landingRescueStuck);
                Log.Error($"landing 0x{rec.Hwnd:X}: still unconfirmed after {attempt} attempts ({outcome}) — "
                          + "the copy stays up as a still frame and the retry drops to 5s; the window will not take a restore");
            }
            var delay = fast ? 150 : attempt >= RescueWarnAttempts ? 5000 : 1000;
            PostOnHost(delay, () => LandingRescue(rec, thumb, flight, attempt, lg));
            return;
        }
        Log.Info($"landing 0x{rec.Hwnd:X}: rescue confirmed visible after {attempt} attempt(s) — raising");
        var host = _watcher.Host;
        try { host?.ClearFreeze(rec.Hwnd); } catch (ObjectDisposedException) { }
        var live = WindowHelpers.GetVisibleRect(rec.Hwnd);
        if (live.IsValid && live.IsOnScreen && rec.LandingSpec != null) rec.LandingSpec.PushedRect = live;
        RaiseToFront(rec.Hwnd, rec.RaiseGen, "landing-rescue");
        rec.LandingThumb = IntPtr.Zero;
        rec.LandingSpec = null;
        rec.LandingRelease = null;
        rec.Landing = false;
        if (thumb != IntPtr.Zero && _engine.IsRegistered(thumb)) _engine.Unregister(thumb);
        if (!flight.IsDone) flight.End();
        if (rec.TransitionsSuppressed)
        {
            var gen = rec.Gen;
            LiftTransitionsSoon(rec, gen, 160);
        }
        PublishRoutes();
    }

    /// <summary>
    /// Landing, cloak flavour: one step, because a cloak is atomic.
    ///
    /// The veil comes off while the copy is still standing on the window's own rectangle
    /// (the flight's exact landing frame). From that composition on, DWM draws the real
    /// window again — underneath a copy that is pixel-identical to it — and the copy is
    /// removed a beat later. There is no window between "hidden" and "visible", so there
    /// is nothing to flash. The old two-phase hand-over existed only because
    /// WS_EX_LAYERED had to be unwound in two cross-process writes.
    /// </summary>
    /// <summary>
    /// True when a DELAYED landing step no longer owns the window and must do nothing.
    ///
    /// Every step below is posted 1–350ms into the future. Nothing checked whether the
    /// window it was armed for was still the same window, so a step could land inside a
    /// completely different gesture: measured as a minimized window popping back up 3.6s
    /// after the user put it away (a stale ShowWindow + SetWindowPos(HWND_TOP)), which is
    /// also how the window they had just opened ended up underneath the one they had just
    /// left. The generation is bumped by DESTROY and by a recycled-hwnd reset, so a
    /// mismatch means exactly "this record is no longer your window".
    /// </summary>
    /// <summary>
    /// The user asked for the window to go away while it was still being handed over.
    ///
    /// Nothing has been revealed at this point (the window is still iconic — that is the
    /// whole design of the owned restore), so honouring the request costs nothing: drop
    /// the copy and the picture and leave the window minimized. Letting the reveal run
    /// instead is what made a click evaporate — the honour-minimize found the window
    /// "already iconic" and did nothing, and 2ms later this landing's SW_RESTORE brought
    /// it back, so the five-click scan ended in the wrong state.
    ///
    /// `rec.Minimized` is set by the honour path in FinishStaleSwallow precisely because
    /// IsIconic cannot answer here: ShowWindowAsync(SW_MINIMIZE) has not reached the owner
    /// yet when the landing's timer fires.
    /// </summary>
    private bool CancelLandingForMinimize(WindowRecord rec, IntPtr thumb, Flight flight, int gen)
    {
        if (!rec.Minimized || rec.Gen != gen) return false;
        Log.Debug($"landing 0x{rec.Hwnd:X}: minimize during the hand-over — reveal dropped, "
                  + "the window stays where the user put it");
        rec.LandingGen++;
        _engine.Unregister(thumb);
        try { _watcher.Host?.ClearFreeze(rec.Hwnd); } catch (ObjectDisposedException) { }
        rec.LandingThumb = IntPtr.Zero;
        rec.LandingSpec = null;
        rec.LandingRelease = null;
        rec.Landing = false;
        if (!flight.IsDone) flight.End();
        return true;
    }

    private bool LandingSuperseded(WindowRecord rec, Flight flight, int gen, string what)
    {
        if (flight.IsDone) return true;
        if (rec.Gen == gen) return false;
        Log.Debug($"landing 0x{rec.Hwnd:X}: {what} dropped — the record now belongs to "
                  + $"another window (gen {gen}->{rec.Gen})");
        // The record, its Landing flag and its freeze slot all belong to the NEW window
        // now; only this flight's overlay accounting is ours to release.
        flight.End();
        return true;
    }

    /// <summary>
    /// Lifts the DWM transition suppression a moment after a reveal, and survives the
    /// flight ending first.
    ///
    /// The suppression must outlive the reveal by one composition (DWM queues the restore
    /// transition while the window is still hidden; lifting it in the same frame lets it
    /// play UNDER the copy). But the reveal itself ends the flight 20–60ms later, and the
    /// old gate was "flight already done → drop this step" — so on the ORDINARY path the
    /// lift never ran: the window kept DWMWA_TRANSITIONS_FORCEDISABLED for 0.4–1s, i.e.
    /// the first manual minimize after an animation was a hard cut. Ownership is a
    /// generation question, not a flight question: if the record still belongs to this
    /// window and nothing newer is flying, the flag is ours to hand back.
    /// </summary>
    private void LiftTransitionsSoon(WindowRecord rec, int gen, int delayMs)
    {
        var hwnd = rec.Hwnd;
        // Publish the deadline BEFORE posting: the 1s watchdog sweep must not lift inside
        // this window, or "who handed the flag back" becomes unanswerable (see
        // WindowRecord.TransitionLiftDueMs). The deadline also covers the case where this
        // callback is dropped entirely — it simply expires and the watchdog takes over.
        rec.TransitionLiftDueMs = Environment.TickCount64 + delayMs;
        // The landing is the owner now, so the debt is a landing debt: if the sweep ends up
        // executing it, that IS the regression this meter exists to catch.
        rec.LiftDeferredByFlight = false;
        PostOnHost(delayMs, () =>
        {
            if (_shuttingDown || rec.Gen != gen) return;
            // `rec.Landing` is deliberately NOT part of this test. Landing is true for the
            // whole hand-over — including the 160ms this lift waits out — so gating on it
            // was a second way to lose the lift (the first was the flight-done check).
            // What matters is whether a NEWER gesture has taken the window: that sets
            // Animating, and it resets the flag itself when it suppresses again.
            if (rec.Animating)
            {
                // Do NOT drop the lift. The attribute is still switched off, and the new
                // flight will suppress it again when IT lands — but only if it lands.
                // Dropping the obligation here is how the 600ms scan produced two
                // restores in a row with no `transition suppression lifted` line at all:
                // the deadline had already passed, so the watchdog would have fired, but
                // it was gated on this same record and this branch had just walked away
                // from it. Move the deadline to NOW and let the sweep rule.
                rec.TransitionLiftDueMs = Environment.TickCount64;
                // Deferred on purpose, not forgotten: the sweep doing it is correct.
                rec.LiftDeferredByFlight = true;
                return;
            }
            if (!rec.TransitionsSuppressed) { rec.TransitionLiftDueMs = 0; return; }
            WindowDimmer.LiftTransitionsAsync(hwnd);
            // single owner: RestoreCore armed a 400ms deferred lift for this same hwnd;
            // leaving it queued means the same attribute is written twice after the window
            // is already on screen.
            WindowDimmer.ForgetPendingTransitionRestore(hwnd);
            rec.TransitionsSuppressed = false;
            rec.TransitionLiftDueMs = 0;
            Log.Debug($"landing 0x{hwnd:X}: transition suppression lifted {delayMs}ms after the reveal");
        });
    }

    private void LandRestoreVisual(WindowRecord rec, IntPtr thumb, AnimSpec spec, Flight flight,
        int attempt, long coverUntil)
    {
        var hwnd = rec.Hwnd;
        var gen = rec.Gen;
        _watcher.Host!.BeginOnHost(() =>
        {
            if (rec.LandingGen != spec.LandingGen) return; // a newer click reversed the hand-over
            if (!NativeMethods.IsWindow(hwnd))
            {
                CleanupLanding(rec, thumb, flight, spec.LandingGen, "window gone");
                return;
            }
            if (rec.Minimized || rec.Animating)
            {
                Log.Debug($"landing 0x{hwnd:X}: a newer gesture owns the window "
                          + $"(minimized={rec.Minimized} animating={rec.Animating}) — landing dropped");
                CleanupLanding(rec, thumb, flight, spec.LandingGen, "newer gesture");
                return;
            }
            // A dim still sitting on the window would freeze a dark picture. Hand it back
            // first, before the capture.
            if (WindowDimmer.IsDimmed(hwnd))
            {
                if (attempt < 3)
                {
                    WindowDimmer.RestoreAsync(hwnd, _ => _watcher.Host!.BeginOnHost(
                        () => LandRestoreVisual(rec, thumb, spec, flight, attempt + 1, coverUntil)));
                    return;
                }
                Log.Debug($"landing 0x{hwnd:X}: dim survived {attempt} hand-backs — handing over to the rescue lane");
                LandingRescue(rec, thumb, flight, attempt, spec.LandingGen);
                return;
            }
            // The window stayed iconic for the whole flight (we owned the click). Turn it
            // on NOW, while the copy stands on its exact rectangle, UNDER a frozen cover
            // captured asynchronously (no whole-window BitBlt on the watcher thread).
            if (NativeMethods.IsIconic(hwnd))
            {
                var host = _watcher.Host!;
                var lg = spec.LandingGen;
                host.FreezeAtAsync(hwnd, spec.PushedRect, froze =>
                {
                    if (LandingSuperseded(rec, flight, gen, "frozen reveal")) return;
                    if (CancelLandingForMinimize(rec, thumb, flight, gen)) return;
                    if (!froze)
                    {
                        FinishRestoreReveal(rec, thumb, spec, flight, gen, coverUntil);
                        return;
                    }
                    PostOnHost(FrameWaitMs(), () =>
                    {
                        if (LandingSuperseded(rec, flight, gen, "frozen reveal")) return;
                        if (CancelLandingForMinimize(rec, thumb, flight, gen)) return;
                        _engine.Unregister(thumb);
                        ShowGuardedAndRaise(hwnd, NativeMethods.SW_RESTORE, rec.RaiseGen);
                        LiftTransitionsSoon(rec, gen, 160);
                        WaitForFirstPaint(rec, thumb, spec, flight, gen, lg, host, Environment.TickCount64);
                        Log.Debug($"landing 0x{hwnd:X}: window restored under a frozen frame "
                                  + $"({spec.PushedRect.W:F0}x{spec.PushedRect.H:F0})");
                    });
                });
                return;
            }
            FinishRestoreReveal(rec, thumb, spec, flight, gen, coverUntil);
        });
    }

    private void FinishRestoreReveal(WindowRecord rec, IntPtr thumb, AnimSpec spec, Flight flight,
        int gen, long coverUntil)
    {
        var hwnd = rec.Hwnd;
        if (CancelLandingForMinimize(rec, thumb, flight, gen)) return;
        ShowGuardedAndRaise(hwnd, NativeMethods.SW_RESTORE, rec.RaiseGen);
        LiftTransitionsSoon(rec, gen, 160);
        var wait = (int)Math.Max(0, coverUntil - Environment.TickCount64);
        if (wait > 0) PostOnHost(wait, () =>
        {
            if (LandingSuperseded(rec, flight, gen, "reveal")) return;
            RevealWhenStable(rec, thumb, spec, flight, 0);
        });
        else RevealWhenStable(rec, thumb, spec, flight, 0);
    }

    /// <summary>
    /// Removes the copy only when it is pixel-aligned with the window. Apps finalise
    /// their size during the landing (browsers restore their bounds, editors finish
    /// layout); revealing a copy that sits on the OLD rect is the visible "跳一下".
    /// Re-aim, wait one composition, re-check; bounded so a window that keeps moving
    /// still gets revealed.
    /// </summary>
    private void RevealWhenStable(WindowRecord rec, IntPtr thumb, AnimSpec spec, Flight flight, int attempt)
    {
        var hwnd = rec.Hwnd;
        var gen = rec.Gen;
        if (rec.LandingGen != spec.LandingGen) return; // reversed by a newer click
        if (_shuttingDown || !NativeMethods.IsWindow(hwnd))
        {
            CleanupLanding(rec, thumb, flight, spec.LandingGen, "reveal: window gone");
            return;
        }
        if (rec.HiddenByApp || rec.Minimized)
        {
            CleanupLanding(rec, thumb, flight, spec.LandingGen,
                rec.Minimized ? "reveal: minimized by user" : "reveal: hidden by app");
            return;
        }
        if (!NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd))
        {
            if (attempt >= 6)
            {
                if (NativeMethods.IsHungAppWindow(hwnd) && attempt < 20)
                {
                    ShowGuardedAndRaise(hwnd, NativeMethods.SW_RESTORE, rec.RaiseGen);
                    PostOnHost(150, () =>
                    {
                        if (LandingSuperseded(rec, flight, gen, "reveal hung retry")) return;
                        RevealWhenStable(rec, thumb, spec, flight, attempt + 1);
                    });
                    return;
                }
                Log.Error($"reveal 0x{hwnd:X}: still not visible after 6 restores — handing over to the rescue");
                LandingRescue(rec, thumb, flight, 8, spec.LandingGen);
                return;
            }
            var iconic = NativeMethods.IsIconic(hwnd);
            Log.Debug($"reveal 0x{hwnd:X}: still off-screen after our own restore "
                      + $"(iconic={iconic} vis={NativeMethods.IsWindowVisible(hwnd)}) — retry {attempt + 1}");
            ShowGuardedAndRaise(hwnd, iconic ? NativeMethods.SW_RESTORE : NativeMethods.SW_SHOW, rec.RaiseGen);
            PostOnHost(32, () =>
            {
                if (LandingSuperseded(rec, flight, gen, "reveal retry")) return;
                RevealWhenStable(rec, thumb, spec, flight, attempt + 1);
            });
            return;
        }
        // a newer flight registered its own copy — never keep steering ours
        if (rec.Animating)
        {
            CleanupLanding(rec, thumb, flight, spec.LandingGen, "reveal: newer flight");
            return;
        }

        var host = _watcher.Host!;
        // The dim is still on the window: freeze the last copy frame BEFORE removing
        // WS_EX_LAYERED (rebuilding the surface can show white/black for a composition),
        // and hold until RestoreAsync COMPLETED + two composition periods.
        if (WindowDimmer.IsDimmed(hwnd))
        {
            if (attempt >= 12)
            {
                Log.Info($"landing 0x{hwnd:X}: dim would not come off after {attempt} attempts — handing over to the rescue");
                LandingRescue(rec, thumb, flight, 0, spec.LandingGen);
                return;
            }
            host.FreezeAtAsync(hwnd, spec.PushedRect, _ =>
            {
                WindowDimmer.RestoreAsync(hwnd, ok => host.BeginOnHost(() =>
                {
                    if (!ok)
                    {
                        Log.Debug($"landing 0x{hwnd:X}: dim restore refused (attempt {attempt + 1}) — staying covered");
                        PostOnHost(90, () => RevealWhenStable(rec, thumb, spec, flight, attempt + 1));
                        return;
                    }
                    spec.CoverUntilMs = Environment.TickCount64
                        + (long)Math.Clamp(AnimationEngine.CompositionPeriodMs * 2.0, 20, 60);
                    var wait = (int)Math.Max(0, spec.CoverUntilMs - Environment.TickCount64);
                    PostOnHost(wait, () =>
                    {
                        if (LandingSuperseded(rec, flight, gen, "dim handed back")) return;
                        RevealWhenStable(rec, thumb, spec, flight, attempt + 1);
                    });
                }));
            });
            return;
        }

        var live = WindowHelpers.GetVisibleRect(hwnd);
        var pushed = spec.PushedRect;
        if (live.IsValid && !pushed.IsValid && attempt < 4)
        {
            _engine.AlignForReveal(thumb, live);
            if (host.HasFreeze(hwnd)) host.AlignFreeze(hwnd, live);
            spec.PushedRect = live;
            PostOnHost((int)Math.Clamp(AnimationEngine.CompositionPeriodMs, 8, 40),
                () => RevealWhenStable(rec, thumb, spec, flight, attempt + 1));
            return;
        }
        var delta = live.IsValid && pushed.IsValid ? RectDelta(live, pushed) : 0.0;
        if (delta > 1.0 && attempt < 2)
        {
            Log.Debug($"reveal 0x{hwnd:X}: window moved {delta:F1}px during the landing — realigning "
                      + $"(live {live.X:F0},{live.Y:F0} {live.W:F0}x{live.H:F0} "
                      + $"vs pushed {pushed.X:F0},{pushed.Y:F0} {pushed.W:F0}x{pushed.H:F0} "
                      + $"vs target {spec.To.X:F0},{spec.To.Y:F0} {spec.To.W:F0}x{spec.To.H:F0})");
            _engine.AlignForReveal(thumb, live);
            if (host.HasFreeze(hwnd)) host.AlignFreeze(hwnd, live);
            spec.PushedRect = live;
            var wait = (int)Math.Clamp(AnimationEngine.CompositionPeriodMs, 8, 40);
            PostOnHost(wait, () => RevealWhenStable(rec, thumb, spec, flight, attempt + 1));
            return;
        }
        if (delta > 1.0)
        {
            _engine.AlignForReveal(thumb, live);
            if (host.HasFreeze(hwnd)) host.AlignFreeze(hwnd, live);
            spec.PushedRect = live;
            Log.Debug($"reveal 0x{hwnd:X}: still {delta:F1}px off after {attempt} realigns — aligned once more");
            PostOnHost(FrameWaitMs(), () =>
            {
                if (flight.IsDone) return;
                FinishReveal(rec, thumb, spec, flight, live, delta, "open-landing-aligned");
            });
            return;
        }
        Log.Debug(live.IsValid
            ? $"reveal 0x{hwnd:X}: copy is on the window ({delta:F1}px) "
              + $"live={live.X:F0},{live.Y:F0} {live.W:F0}x{live.H:F0} "
              + $"pushed={pushed.X:F0},{pushed.Y:F0} {pushed.W:F0}x{pushed.H:F0}"
            : $"reveal 0x{hwnd:X}: window rect unavailable — revealing the last aligned frame");
        FinishReveal(rec, thumb, spec, flight, live, delta, "open-landing");
    }

    private void FinishReveal(WindowRecord rec, IntPtr thumb, AnimSpec spec, Flight flight,
        DRect live, double delta, string source)
    {
        var hwnd = rec.Hwnd;
        var host = _watcher.Host;
        var hadFreeze = host != null && host.HasFreeze(hwnd);
        if (hadFreeze)
        {
            host!.AlignFreeze(hwnd, live.IsValid && live.IsOnScreen ? live : spec.PushedRect);
            host.ClearFreeze(hwnd);
        }
        if (rec.LandingSpec == spec)
        {
            rec.LandingSpec = null;
            rec.LandingThumb = IntPtr.Zero;
            rec.LandingRelease = null;
        }
        rec.Landing = false;
        _engine.Unregister(thumb);
        if (!flight.IsDone) flight.End();
        Interlocked.Increment(ref _openLanded);
        Log.Info($"landing 0x{hwnd:X}: revealed ({source}, delta={delta:F1}px, freeze={hadFreeze})");
        // Activation comes AFTER landing=false, ClearFreeze and flight.End — the cover
        // is gone and the hand-over owns nothing any more.
        RevealFrontAfterCover(rec, "open-landing");
        PublishRoutes();
    }

    private void RevealFrontAfterCover(WindowRecord rec, string source)
    {
        var hwnd = rec.Hwnd;
        if (!NativeMethods.IsWindow(hwnd)) return;
        var claim = EvaluateClaim(rec);
        if (!ClaimEvaluator.MayRaise(claim))
        {
            LogClaim(rec, claim, source);
            if (claim != Claim.AlreadyForeground) QuietPlaceBelowForeground(hwnd, claim);
            return;
        }
        NativeMethods.SetWindowPos(hwnd, TargetTopMost(hwnd), 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        if (claim == Claim.Claimed && NativeMethods.GetForegroundWindow() != hwnd)
        {
            LogClaim(rec, claim, source);
            TryActivate(hwnd, rec.RaiseGen, source);
        }
    }

    /// <summary>
    /// Puts <paramref name="hwnd"/> in front. Two calls because they answer different
    /// questions: SetWindowPos(HWND_TOP) changes the z-order and is never refused, while
    /// SetForegroundWindow asks for keyboard focus and frequently is. Only doing the
    /// second is why a restored window could come back underneath everything.
    /// </summary>
    /// <summary>
    /// Last-resort "this window must be visible": only from failure paths, where the
    /// alternative is a window the user cannot see. Deliberately does NOT take the
    /// foreground — a rescue races whatever the user moved on to, and stealing their
    /// keyboard is a second bug on top of the first.
    /// </summary>
    private static bool IsTopmost(IntPtr hwnd)
        => hwnd != IntPtr.Zero
           && (NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE) & NativeMethods.WS_EX_TOPMOST) != 0;

    private static IntPtr TargetTopMost(IntPtr hwnd)
        => IsTopmost(hwnd) ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_TOP;

    private static bool IsOtherAppWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd)) return false;
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == (uint)Environment.ProcessId) return false;
        var cls = WindowHelpers.GetClassName(hwnd);
        if (cls.Length == 0) return false;
        if (WindowFilter.IsIgnoredClass(hwnd)) return false;
        if (cls is "Progman" or "WorkerW" or "SHELLDLL_DefView" or "SysListView32") return false;
        return true;
    }

    private Claim EvaluateClaim(WindowRecord rec)
    {
        var fg = NativeMethods.GetForegroundWindow();
        var latestGesture = GestureSeq;
        var latestPressSeq = Volatile.Read(ref _pressSeq);
        var latestPressTarget = Volatile.Read(ref _pressTarget);
        var px = Volatile.Read(ref _lastPressX);
        var py = Volatile.Read(ref _lastPressY);
        var pressTick = Volatile.Read(ref _lastPressMs);

        var onTarget = false;
        if (latestPressSeq <= rec.ClaimGestureAtStart) onTarget = true;
        else if (latestPressTarget == rec.Hwnd) onTarget = true;
        else if (rec.ClaimAnchorRect.IsValid && rec.ClaimAnchorRect.Contains(new DPoint(px, py), 2)) onTarget = true;
        else if (rec.ClaimAnchorPoint != default
                 && Math.Abs(rec.ClaimAnchorPoint.X - px) <= 4
                 && Math.Abs(rec.ClaimAnchorPoint.Y - py) <= 4
                 && Math.Abs(pressTick - rec.ClaimAnchorTick) <= (long)NativeMethods.GetDoubleClickTime())
            onTarget = true;

        var other = fg != rec.Hwnd && IsOtherAppWindow(fg);
        return ClaimEvaluator.Evaluate(rec.Hwnd, fg, rec.ClaimFgAtStart, rec.ClaimStartedByUser,
            rec.ClaimGestureAtStart, latestGesture, onTarget, other);
    }

    private void LogClaim(WindowRecord rec, Claim claim, string source)
    {
        var fg = NativeMethods.GetForegroundWindow();
        Log.Info($"claim 0x{rec.Hwnd:X} source={source} reason={ClaimEvaluator.Reason(claim)} "
                 + $"currentFg=0x{fg:X} fgAtStart=0x{rec.ClaimFgAtStart:X} "
                 + $"gestureAtStart={rec.ClaimGestureAtStart} latestGesture={GestureSeq} "
                 + $"latestPressTarget=0x{Volatile.Read(ref _pressTarget):X} "
                 + $"startedByUser={rec.ClaimStartedByUser} "
                 + $"elapsed={Math.Max(0, Environment.TickCount64 - rec.ClaimStartMs)}ms");
    }

    /// <summary>Put the window directly under the current foreground without activating
    /// it. Guarded against inserting a normal-band window into the topmost band.</summary>
    private void QuietPlaceBelowForeground(IntPtr hwnd, Claim claim)
    {
        var fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == hwnd) return;
        Log.Info($"raise 0x{hwnd:X}: quiet ({ClaimEvaluator.Reason(claim)}) below fg 0x{fg:X}");
        if (IsTopmost(fg) && !IsTopmost(hwnd))
        {
            // HWND_TOP = top of the normal band, still BELOW every topmost window.
            NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOP, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            return;
        }
        NativeMethods.SetWindowPos(hwnd, fg, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    /// <summary>The user clicked this window's taskbar button: bring it to the front and
    /// take the foreground (Reconcile's visible-background branch).</summary>
    private void ActivateUserIntent(IntPtr hwnd, WindowRecord rec)
    {
        if (!NativeMethods.IsWindow(hwnd)) return;
        rec.RaiseGen++;
        var token = rec.RaiseGen;
        NativeMethods.SetWindowPos(hwnd, TargetTopMost(hwnd), 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        TryActivate(hwnd, token, "reconcile-visible");
    }

    /// <summary>Last-resort "this window must be visible", never stealing focus.</summary>
    private void EnsureOnScreen(IntPtr hwnd)
    {
        if (!NativeMethods.IsWindow(hwnd)) return;
        if (NativeMethods.IsIconic(hwnd) || !NativeMethods.IsWindowVisible(hwnd))
            ShowGuarded(hwnd, NativeMethods.SW_SHOWNOACTIVATE);
        if (_records.TryGetValue(hwnd, out var rec) && ClaimEvaluator.MayRaise(EvaluateClaim(rec)))
            NativeMethods.SetWindowPos(hwnd, TargetTopMost(hwnd), 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        else
            QuietPlaceBelowForeground(hwnd, _records.TryGetValue(hwnd, out var r2) ? EvaluateClaim(r2) : Claim.Background);
    }

    private void RaiseToFront(IntPtr hwnd, long token, string source = "raise")
    {
        if (!NativeMethods.IsWindow(hwnd)) return;
        WindowRecord? rec = _records.TryGetValue(hwnd, out var r) ? r : null;
        if (rec != null && token != 0 && rec.RaiseGen != token)
        {
            Log.Debug($"raise 0x{hwnd:X}: stale token {token} (current {rec.RaiseGen}) — ignored");
            return;
        }
        var claim = rec != null ? EvaluateClaim(rec) : Claim.Background;
        if (!ClaimEvaluator.MayRaise(claim))
        {
            if (rec != null) LogClaim(rec, claim, source);
            QuietPlaceBelowForeground(hwnd, claim);
            return;
        }
        // Z-order first (never refused), keyboard second (may be refused, then verified).
        NativeMethods.SetWindowPos(hwnd, TargetTopMost(hwnd), 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        if (claim == Claim.Claimed && NativeMethods.GetForegroundWindow() != hwnd)
        {
            if (rec != null) LogClaim(rec, claim, source);
            TryActivate(hwnd, token, source);
        }
    }

    /// <summary>
    /// Takes the foreground and VERIFIES it. Attaches the current thread to the
    /// foreground and target threads (deduplicated), checks SetForegroundWindow's return,
    /// re-checks the real foreground after one or two composition periods, and falls back
    /// once to SwitchToThisWindow. Never changes the system foreground-lock timeout.
    /// </summary>
    private bool TryActivate(IntPtr hwnd, long token, string source)
    {
        if (!NativeMethods.IsWindow(hwnd)) return false;
        if (token != 0 && _records.TryGetValue(hwnd, out var owner) && owner.RaiseGen != token)
            return false;
        if (!NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd)) return false;
        var fgBefore = NativeMethods.GetForegroundWindow();
        if (fgBefore == hwnd) return true;
        var mine = (uint)NativeMethods.GetCurrentThreadId();
        var fgThread = fgBefore != IntPtr.Zero ? NativeMethods.GetWindowThreadProcessId(fgBefore, out _) : 0;
        var tgtThread = NativeMethods.GetWindowThreadProcessId(hwnd, out _);
        var attachFg = fgThread != 0 && fgThread != mine
                       && NativeMethods.AttachThreadInput(mine, fgThread, true);
        var attachTgt = tgtThread != 0 && tgtThread != mine && tgtThread != fgThread
                        && NativeMethods.AttachThreadInput(mine, tgtThread, true);
        bool setFg;
        try
        {
            setFg = NativeMethods.SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attachTgt) NativeMethods.AttachThreadInput(mine, tgtThread, false);
            if (attachFg) NativeMethods.AttachThreadInput(mine, fgThread, false);
        }
        var fgAfter = NativeMethods.GetForegroundWindow();
        Log.Info($"activate 0x{hwnd:X} source={source} token={token} fgBefore=0x{fgBefore:X} "
                 + $"fgAfter=0x{fgAfter:X} setFg={setFg} attachFg={attachFg}(t={fgThread}) "
                 + $"attachTgt={attachTgt}(t={tgtThread}) iconic={NativeMethods.IsIconic(hwnd)} "
                 + $"visible={NativeMethods.IsWindowVisible(hwnd)} topmost={IsTopmost(hwnd)}");
        if (fgAfter == hwnd) return true;
        var delay = Math.Clamp((int)(AnimationEngine.CompositionPeriodMs * 2), 16, 48);
        PostOnHost(delay, () =>
        {
            if (!NativeMethods.IsWindow(hwnd)) return;
            if (token != 0 && _records.TryGetValue(hwnd, out var r) && r.RaiseGen != token) return;
            if (_records.TryGetValue(hwnd, out var rec2)
                && !ClaimEvaluator.MayActivate(EvaluateClaim(rec2))) return;
            if (NativeMethods.GetForegroundWindow() == hwnd) return;
            NativeMethods.SwitchToThisWindow(hwnd, true);
            var fgFallback = NativeMethods.GetForegroundWindow();
            Log.Info($"activate 0x{hwnd:X} source={source} fallback=switchToThisWindow "
                     + $"fgBefore=0x{fgAfter:X} fgAfter=0x{fgFallback:X} ok={fgFallback == hwnd}");
        });
        return false;
    }

    /// <summary>One composition, clamped: the smallest wait that guarantees DWM has had a
    /// chance to present the frame we just asked for. 60Hz → ~17ms, 144Hz → ~7ms.</summary>
    private static int FrameWaitMs()
        => (int)Math.Clamp(AnimationEngine.CompositionPeriodMs, 8, 40);

    private static double RectDelta(DRect a, DRect b)
        => Math.Max(
            Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y)),
            Math.Max(Math.Abs(a.W - b.W), Math.Abs(a.H - b.H)));

    /// <summary>
    /// The rectangle an open flight starts from — "从哪来到哪去" made concrete.
    ///
    /// A launch that came from a taskbar button starts as that button: the seed is the
    /// button's own footprint, inset a few pixels so it cannot bleed onto the icons
    /// either side, fitted to the window's aspect so the copy never looks like a rubber
    /// sheet being stretched into shape. Growing FROM the icon is the whole point; a
    /// seed that merely happens to be near it is what the old 42%-and-lift produced.
    ///
    /// Without a button (keyboard launch, Win+E, a fallback anchor) the seed is a small
    /// rect at the anchor. Small on purpose: a large seed with no object under it is
    /// exactly the "a window appeared from nowhere" reading this replaces.
    /// </summary>
    internal static DRect ResolveOpenStartRect(DRect to, DPoint anchor, bool anchorIsClick = false,
        DRect measuredSource = default)
    {
        // A measured rectangle of the thing the user clicked wins over every heuristic:
        // it is the actual footprint of that icon/tile, at this DPI, in this view mode.
        // Only the aspect is adapted, so the growing copy never looks like a rubber sheet.
        if (measuredSource.IsValid)
            return FitInside(measuredSource, to.H > 1.0 ? to.W / to.H : 1.4);
        if (TaskbarLocator.TryGetButtonAt(anchor, out var btn) && btn.Rect.IsValid)
            return SeedFromButton(btn.Rect, to);
        // No button known yet (the snapshot is still warming up on the first launch of
        // the session). Still start at ICON size on the bar: a launch from the taskbar
        // that begins as a third of the screen is the "sometimes it grows out of the
        // icon, sometimes it pops out of nowhere" inconsistency, and it is worse than
        // not knowing the exact button — the eye only needs the seed to be icon-sized
        // and on the bar.
        if (TaskbarLocator.TryGetBarRectForPoint(anchor, out _))
        {
            const double iconW = 76.0, iconH = 84.0;
            return FitInside(new DRect(anchor.X - iconW / 2, anchor.Y - iconH / 2, iconW, iconH),
                to.H > 1.0 ? to.W / to.H : 1.4);
        }
        // A CLICK WE ACTUALLY OBSERVED is the physical origin of this launch, wherever it
        // happened: a desktop icon, a Start-menu tile, a jump-list entry. We have no
        // button rectangle to measure there, but we do not need one — the pointer was on
        // the thing the user launched, and an icon-sized seed centred on that point is
        // exactly "it grew out of what I clicked".
        //
        // This case used to fall through to the window centre. That is why launching
        // Notepad from the desktop grew out of the middle of Notepad's own window: the
        // press was recorded at (1197,1310), the window sat at 320,276 2142x1202, and
        // the seed was placed at the window's centre (1391,877) — 456px away from the
        // icon, which on screen reads as "no animation at all, the window just appeared".
        if (anchorIsClick)
            return SeedAtPoint(anchor, to);
        // No origin at all. Do NOT manufacture one out of a fraction of the window:
        // 42% of a 2096px window is a 880px rectangle, and 260px was still big enough to
        // read as "a window appeared in the middle of the screen". An icon-sized seed at
        // the window's centre is the smallest honest thing we can draw: it reads as a
        // scale-in, and if the origin was merely unknown the eye never sees a false
        // "from there".
        var aspect = to.H > 1.0 ? to.W / to.H : 1.4;
        const double fw = 76.0, fh = 84.0;
        return FitInside(new DRect(to.CenterX - fw / 2, to.CenterY - fh / 2, fw, fh), aspect);
    }

    /// <summary>An icon-sized seed centred on a point we know the user clicked, kept
    /// inside that monitor: a desktop icon can sit 10px from the screen edge, and half a
    /// seed off-screen has no first frame to see.</summary>
    internal static DRect SeedAtPoint(DPoint anchor, DRect to)
    {
        var aspect = to.H > 1.0 ? to.W / to.H : 1.4;
        const double fw = 76.0, fh = 84.0;
        var seed = FitInside(new DRect(anchor.X - fw / 2, anchor.Y - fh / 2, fw, fh), aspect);
        var mon = NativeMethods.MonitorFromPoint(
            new NativeMethods.POINT { X = (int)anchor.X, Y = (int)anchor.Y },
            NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (mon == IntPtr.Zero) return seed;
        var mi = new NativeMethods.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfoW(mon, ref mi)) return seed;
        var left = mi.rcMonitor.Left;
        var top = mi.rcMonitor.Top;
        var right = mi.rcMonitor.Right;
        var bottom = mi.rcMonitor.Bottom;
        var x = Math.Clamp(seed.X, left, Math.Max(left, right - seed.W));
        var y = Math.Clamp(seed.Y, top, Math.Max(top, bottom - seed.H));
        return new DRect(x, y, seed.W, seed.H);
    }

    /// <summary>
    /// The seed for a launch that came from a taskbar button: the button's own footprint,
    /// inset so it cannot bleed onto its neighbours, fitted to the window's aspect and
    /// centred on the button. Pure, so <see cref="SelfTest"/> can hold the contract
    /// ("the thing that grows is the icon you clicked") without a live taskbar.
    /// </summary>
    internal static DRect SeedFromButton(DRect button, DRect to)
    {
        var aspect = to.H > 1.0 ? to.W / to.H : 1.4;
        const double inset = 6.0;
        var inner = new DRect(
            button.X + inset, button.Y + inset,
            Math.Max(8.0, button.W - inset * 2),
            Math.Max(8.0, button.H - inset * 2));
        return FitInside(inner, aspect);
    }

    /// <summary>Largest rect of the given aspect ratio that fits inside
    /// <paramref name="box"/>, centred on it. Keeps a collapsing window looking like a
    /// window instead of a rubber sheet stretched onto a square taskbar button.</summary>
    internal static DRect FitInside(DRect box, double aspect)
    {
        if (!box.IsValid || aspect <= 0) return box;
        var w = box.W;
        var h = w / aspect;
        if (h > box.H)
        {
            h = box.H;
            w = h * aspect;
        }
        return DRect.CenteredAt(box.Center, w, h);
    }

    /// <summary>Runs <paramref name="action"/> on the watcher thread after a delay.
    /// Short-lived task, no timer object, and it no-ops when the host is gone.</summary>
    private void PostOnHost(int delayMs, Action action)
    {
        var host = _watcher.Host;
        if (host == null) return;
        _ = Task.Delay(delayMs).ContinueWith(_ => host.BeginOnHost(action), TaskScheduler.Default);
    }

    private static bool OriginOnSameMonitor(DPoint pt, DRect windowRect)
    {
        var ptMon = NativeMethods.MonitorFromPoint(
            new NativeMethods.POINT { X = (int)pt.X, Y = (int)pt.Y }, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var centerMon = NativeMethods.MonitorFromPoint(
            new NativeMethods.POINT { X = (int)windowRect.CenterX, Y = (int)windowRect.CenterY },
            NativeMethods.MONITOR_DEFAULTTONEAREST);
        return ptMon != IntPtr.Zero && ptMon == centerMon;
    }

    // ------------------------------------------------------------------ helpers

    private WindowRecord GetOrAddRecord(IntPtr hwnd)
        => _records.GetOrAdd(hwnd, static h => new WindowRecord
        {
            Hwnd = h,
            CreatedMs = Environment.TickCount64,
            LastRect = WindowHelpers.GetRect(h),
        });

    /// <summary>
    /// Records both rectangles: the full window rect (hit-testing / fullscreen logic)
    /// and the visible frame (everything the animation draws — the DWM thumbnail is a
    /// picture of the visible frame, measured 2142x1178 for a 2162x1188 window).
    /// </summary>
    private static void RememberRect(WindowRecord rec, IntPtr hwnd)
    {
        // Never record the iconic sentinel — it is the one rect that must not be
        // remembered, and every live query returns it while the window is minimized.
        if (NativeMethods.IsIconic(hwnd)) return;
        var full = WindowHelpers.GetRect(hwnd);
        if (full.IsOnScreen) rec.LastRect = full;
        var visible = WindowHelpers.GetVisibleRect(hwnd);
        if (visible.IsOnScreen) rec.LastVisibleRect = visible;
    }

    /// <summary>Per-hwnd throttle for watchdog restore/repost decisions. A restore
    /// deferred by a frozen owner used to be re-posted EVERY watchdog tick — 2175
    /// reposts for one WPS helper window class across sessions, each a cross-process
    /// round trip (and, before RestoreCore's hung pre-check, two ledger writes).
    /// 5s between attempts loses nothing: the write lands within one tick of the
    /// owner thawing either way.</summary>
    private readonly ConcurrentDictionary<IntPtr, long> _repostMs = new();
    private long _lastStrandedSweepMs;

    private bool RepostThrottled(IntPtr hwnd)
    {
        var now = Environment.TickCount64;
        if (_repostMs.TryGetValue(hwnd, out var last))
        {
            if (now - last < 5000) return false;
            _repostMs[hwnd] = now;
            return true;
        }
        _repostMs[hwnd] = now;
        return true;
    }

    private bool TryRegisterThumbnail(IntPtr hwnd, out IntPtr thumb)
        => TryRegisterThumbnailOn(_watcher.Host!, hwnd, out thumb);

    private bool TryRegisterThumbnailOn(OverlayHost host, IntPtr hwnd, out IntPtr thumb)
    {
        if (NativeMethods.DwmRegisterThumbnail(host.Handle, hwnd, out thumb) != 0)
        {
            thumb = IntPtr.Zero;
            return false;
        }
        _engine.Track(thumb);
        return true;
    }

    /// <summary>Warm the taskbar-button cache for this window in the background.
    /// Doing it on FOREGROUND/SHOW — not at minimize time — is what makes the FIRST
    /// minimize land exactly on the real icon: the UIA walk costs 30-80ms, which a
    /// minimize cannot wait for, and the geometric projection is measured 500-900px
    /// off on a centered taskbar. A window the user focused is a window they may
    /// minimize; one walk per 10s per window is the entire cost.</summary>
    private readonly ConcurrentDictionary<IntPtr, long> _uiaWarmedMs = new();

    private void WarmTaskbarAnchor(IntPtr hwnd)
    {
        if (_shuttingDown || !WindowFilter.IsTopLevel(hwnd) || WindowFilter.IsIgnoredClass(hwnd)) return;
        var now = Environment.TickCount64;
        if (_uiaWarmedMs.TryGetValue(hwnd, out var last) && now - last < 2_000) return;
        WarmTaskbarAnchorNow(hwnd);
    }

    /// <summary>One UIA walk for this window, ignoring the throttle. Background only:
    /// a walk costs 30-80ms and nothing may block the watcher</summary>
    private void WarmTaskbarAnchorNow(IntPtr hwnd)
    {
        if (_shuttingDown || !WindowFilter.IsTopLevel(hwnd) || WindowFilter.IsIgnoredClass(hwnd)) return;
        _uiaWarmedMs[hwnd] = Environment.TickCount64;
        // Snapshot first: most foreground windows are already paired there, and a UIA
        // walk on the single STA worker is 30-80ms that no one needs to spend.
        if (TaskbarLocator.TryGetSnapshotRect(hwnd, out var snapRect) && snapRect.IsValid)
        {
            if (_records.TryGetValue(hwnd, out var warmRec)) warmRec.LastTaskbarIconRect = snapRect;
            return;
        }
        _ = Task.Run(() =>
        {
            try
            {
                if (!TaskbarLocator.TryGetByUiaPublic(hwnd, out var rect) || !rect.IsValid) return;
                // ALSO into the record: warming only the shared cache left the first
                // minimize of a freshly tracked window with no anchor at all, and that
                // gesture fell back to the native animation ("有的窗口就是没动画")
                if (_records.TryGetValue(hwnd, out var rec)) rec.LastTaskbarIconRect = rect;
            }
            catch { /* a dead hwnd mid-walk must not log an error */ }
        });
    }

    /// <summary>
    /// Resolve the taskbar button for every window that is ALREADY open, once, shortly
    /// after start-up.
    ///
    /// Those windows have never been foregrounded, so nothing has resolved their button
    /// yet — their first minimize used to fall back to the native animation while every
    /// window opened afterwards flew correctly, which reads as "有的窗口没有动画" and is
    /// pure ordering, not a failed take-over. One tree walk covers all of them; it runs
    /// on a background thread 2s after start so it cannot delay the first flight.
    /// </summary>
    /// <summary>
    /// Keeps TaskbarLocator's button table current.
    ///
    /// This replaces four separate mechanisms that all tried to guess a button's rectangle
    /// before it was needed (per-window warm-ups, launch-click learning, hover probes, a
    /// startup sweep). They disagreed with each other and each had a hole — the hover probe
    /// needed the pointer to rest, the warm-up skipped minimized windows, the learned click
    /// was stale after the taskbar re-centred (which Windows 11 does on every app open).
    /// One table, rebuilt on a background thread, is the only source of truth the click
    /// hook consults, so a gesture can never miss for want of an anchor.
    /// </summary>
    private long _snapshotKickMs;
    /// <summary>A refresh was requested inside the throttle window and still needs a
    /// settle pass (see KickTaskbarSnapshot).</summary>
    private int _snapshotDirty;

    private void ApplyTaskbarSnapshot(TaskbarLocator.Button[] snap)
    {
        foreach (var b in snap)
        {
            if (b.Hwnd == IntPtr.Zero) continue;
            if (_records.TryGetValue(b.Hwnd, out var rec)) rec.LastTaskbarIconRect = b.Rect;
        }
        _watcher.Host?.BeginOnHost(PublishRoutes);
    }

    /// <summary>
    /// Windows 11 re-centres the taskbar on every window open/close. Kick = one pass
    /// IMMEDIATELY (no fixed 180ms delay) plus one settle pass ~300ms later; a busy UIA
    /// worker (-1) is retried after 25ms instead of dropping a whole 300ms cycle.
    /// Callers only kick for layout-relevant windows.
    /// </summary>
    private void KickTaskbarSnapshot()
    {
        Interlocked.Exchange(ref _snapshotDirty, 1);
        var now = Environment.TickCount64;
        if (now - _snapshotKickMs < 200) return;
        _snapshotKickMs = now;
        _ = Task.Run(async () =>
        {
            try
            {
                for (var pass = 0; pass < 2 && !_shuttingDown; pass++)
                {
                    if (pass == 1) await Task.Delay(300).ConfigureAwait(false);
                    else Interlocked.Exchange(ref _snapshotDirty, 0);
                    var paired = TaskbarLocator.RefreshSnapshot();
                    if (paired < 0)
                    {
                        await Task.Delay(25).ConfigureAwait(false);
                        if (_shuttingDown) return;
                        paired = TaskbarLocator.RefreshSnapshot();
                    }
                    if (paired >= 0) ApplyTaskbarSnapshot(TaskbarLocator.Snapshot());
                    if (pass == 1) break;
                }
            }
            catch { /* a taskbar walk may fail; the periodic loop retries */ }
            finally
            {
                Interlocked.Exchange(ref _snapshotDirty, 0);
            }
        });
    }

    private void StartTaskbarSnapshotLoop()
    {
        _ = Task.Run(async () =>
        {
            await Task.Yield();
            while (!_shuttingDown)
            {
                var started = Environment.TickCount64;
                try
                {
                    var paired = TaskbarLocator.RefreshSnapshot();
                    if (paired < 0)
                    {
                        // UIA worker busy for another caller: retry quickly instead of
                        // leaving a full 300ms hole in routing freshness.
                        await Task.Delay(25).ConfigureAwait(false);
                        paired = TaskbarLocator.RefreshSnapshot();
                    }
                    if (paired >= 0)
                    {
                        var snap = TaskbarLocator.Snapshot();
                        ApplyTaskbarSnapshot(snap);
                        if (Log.Verbose)
                            Log.Debug($"taskbar snapshot: {snap.Length} button(s), {paired} paired, uia={Uia.LastPassMs}ms");
                    }
                }
                catch (Exception ex) { Log.Debug($"taskbar snapshot loop: {ex.Message}"); }
                var elapsed = Environment.TickCount64 - started;
                var delay = (int)Math.Clamp(250 - elapsed, 40, 250);
                try { await Task.Delay(delay).ConfigureAwait(false); } catch { return; }
            }
        });
    }

    private void RunWatchdog()
    {
        // housekeeping FIRST, regardless of the enabled flag: the deferred transition
        // lifts and dead-ledger cleanup must keep running while disabled too — a window
        // recovered from disk or restored during a disable would otherwise carry
        // DWMWA_TRANSITIONS_FORCEDISABLED until the user re-enables animations
        WindowDimmer.CleanupDead();
        WindowDimmer.SweepPendingTransitions();
        // The mouse hook can be taken away by the OS without a word (a callback that
        // overran LowLevelHooksTimeout is removed silently). The guardian only reacts to a
        // WEDGED WATCHER, and this failure leaves the watcher perfectly healthy — the hook
        // just stops delivering. Symptom: clicks stop producing animations until the app is
        // restarted. One cheap probe per second, which is also when the watchdog ticks.
        if (!_watcher.Clicks.VerifyAlive())
        {
            Log.Info("click tracker: hook missing at watchdog tick — re-arming");
            _watcher.Clicks.RecoverIfMissing();
        }
        // Every 5s: only the windows WE have handled. A blanket EnumWindows sweep also
        // "repairs" other applications' own layered windows (the IME candidate window,
        // WeCom's document host, VS Code's 1px mouse hider all sit at a near-zero alpha
        // by design), and making those opaque is a worse bug than the one it fixes.
        if (Environment.TickCount64 - _lastStrandedSweepMs > 5000)
        {
            _lastStrandedSweepMs = Environment.TickCount64;
            foreach (var rec in _records.Values)
            {
                if (rec.Minimized || rec.Animating || rec.Primed) continue;
                if (WindowDimmer.IsDimmed(rec.Hwnd)) continue;
                WindowDimmer.RepairIfStranded(rec.Hwnd);
            }
        }

        // Dims WITHOUT a record: crash-recovery restores (RecoverFromDisk materialises
        // ledger entries but never creates records) and probe leftovers. A restore that
        // was deferred by a busy owner at recovery time used to sit in the ledger for
        // the WHOLE session — the per-record leak check below can never see it, and
        // when the owner thawed a second later nobody retried (the smoke test's WPS
        // window rode dark through two verify runs this way). Same conditions, same
        // rescue escalation, just sourced from the ledger instead of the records.
        // Runs regardless of the enabled flag: a dim held while disabled is an orphan
        // by definition (the disable path already restored everything it owned).
        var now = Environment.TickCount64;
        foreach (var hwnd in WindowDimmer.DimmedKeys)
        {
            if (_records.ContainsKey(hwnd)) continue; // the record loop owns these
            if (!NativeMethods.IsWindow(hwnd)) continue;
            if (WindowDimmer.IsHideInProgress(hwnd)) continue; // a write owns the window
            if (!WindowDimmer.IsDimmed(hwnd)) continue; // mid-dwell: Finalize owns it
            if (now - WindowDimmer.DimmedAt(hwnd) <= WatchdogDimLeakMs) continue;
            if (!RepostThrottled(hwnd)) continue;
            Log.Debug($"watchdog restore unrecorded dim 0x{hwnd:X} "
                      + $"(dimmed {now - WindowDimmer.DimmedAt(hwnd)}ms ago)");
            if (CrossProc.IsStalledFor(hwnd)) WindowDimmer.RescueRestore(hwnd);
            else WindowDimmer.RestoreAsync(hwnd);
        }

        if (!_settings.Enabled) return;

        foreach (var rec in _records.Values)
        {
            var hwnd = rec.Hwnd;
            if (!NativeMethods.IsWindow(hwnd)) continue;

            // stuck animation
            if (rec.Animating && now - rec.AnimStartedMs > WatchdogAnimStuckMs)
            {
                // RESTORE FIRST, CANCEL SECOND. Cancel's completion unregisters the copy,
                // so cancelling before the dim is proven back leaves the window at alpha 0
                // with nothing covering it — the black-hole this branch exists to avoid.
                // While the restore cannot be confirmed the copy stays up: it is a static
                // picture of the window, i.e. what a wedged owner looks like anyway.
                //
                // WHERE the restore runs is the part that matters: ForceRestoreAndVerify
                // does an unbounded cross-process SetWindowLong, and this is the watcher
                // thread — CrossProc's whole lane farm exists to keep that call off it.
                // Only a wedged lane justifies the synchronous verdict. A healthy lane gets
                // the ordinary async restore, and the verdict moves to the next tick where
                // it can be made from a cheap local read instead of a blocking write.
                if (!CrossProc.IsStalledFor(hwnd))
                {
                    if (WindowDimmer.IsDimmed(hwnd))
                    {
                        if (RepostThrottled(hwnd))
                        {
                            Log.Debug($"watchdog 0x{hwnd:X}: stuck animation — restore posted, verdict next tick");
                            WindowDimmer.RestoreAsync(hwnd);
                        }
                        continue;
                    }
                    Log.Debug($"watchdog cancel anim 0x{hwnd:X} {rec.Tag}");
                    _engine.Cancel(rec.AnimId);
                    rec.Animating = false;
                    rec.OpenSpec = null;
                    continue;
                }
                var outcome = WindowDimmer.ForceRestoreAndVerify(hwnd);
                if (outcome != WindowDimmer.RestoreOutcome.Restored)
                {
                    if (RepostThrottled(hwnd))
                        Log.Error($"watchdog 0x{hwnd:X}: stuck animation, restore {outcome} — copy kept, retrying");
                    continue;
                }
                Log.Debug($"watchdog cancel anim 0x{hwnd:X} {rec.Tag}");
                _engine.Cancel(rec.AnimId);
                rec.Animating = false;
                rec.OpenSpec = null;
                continue;
            }

            // a copy primed for a minimize whose curtain never landed (lane wedged in a
            // frozen owner, window restored mid-gap without an event): it is a static
            // picture of the window, so it must not outlive the gesture
            if (rec.Primed && now - rec.PrimedAtMs > WatchdogAnimStuckMs)
            {
                Log.Debug($"watchdog abort primed copy 0x{hwnd:X} {rec.Tag}");
                AbortPrimedCopy(rec);
            }

            // Minimized is our own bookkeeping, and MINIMIZEEND can be lost (window
            // destroyed while minimized, app hung, queue overflow). A stale flag would
            // exempt the window from the leak check below forever — and a dimmed window
            // that is not actually iconic is invisible to the user right now.
            if (rec.Minimized && !NativeMethods.IsIconic(hwnd))
            {
                rec.Minimized = false;
                Log.Debug($"watchdog cleared stale Minimized 0x{hwnd:X} {rec.Tag}");
            }

            // A takeover dim whose write is wedged inside a frozen owner: the
            // DimPending exemption below would hide this window from the leak check
            // forever, and a write that was accepted by the owner thread but never
            // pumped can leave it dark with nobody watching. The lane-stall observer
            // is the only signal — rescue goes around the wedged lane entirely.
            if (rec.DimPending > 0 && CrossProc.IsStalledFor(hwnd) && RepostThrottled(hwnd))
            {
                Log.Debug($"watchdog rescue 0x{hwnd:X} {rec.Tag}: dim write stalled on its lane");
                WindowDimmer.RescueRestore(hwnd);
            }

            // A DWM transition suppression we set and never lifted kills this window's
            // own maximize/restore animation for the rest of its life. The attribute is
            // write-only, so this flag is the only evidence we have — lift it as soon as
            // the window is not ours any more (WPS's "自由窗口 → 全屏没有动画").
            //
            // NOT while a landing is running: the landing holds the flag up ON PURPOSE
            // for ~160ms after the reveal, and lifting it there lets DWM play the
            // restore transition underneath a copy that is still covering the window.
            // Landing is the evidence that somebody is still responsible for the lift.
            if (rec.TransitionsSuppressed && !rec.Animating && !rec.Landing && rec.DimPending == 0
                && !WindowDimmer.IsDimmed(hwnd) && RepostThrottled(hwnd)
                && now >= rec.TransitionLiftDueMs)   // a landing owns it until its own deadline
            {
                WindowDimmer.LiftTransitionsAsync(hwnd);
                rec.TransitionsSuppressed = false;
                rec.TransitionLiftDueMs = 0;
                // Only a LANDING that failed to hand back counts. A pre-arm deadline that
                // had to wait for a flight to finish is the designed path (see LiftPreArm),
                // and counting it turned this meter into noise on healthy scans.
                if (rec.LiftDeferredByFlight) rec.LiftDeferredByFlight = false;
                else
                {
                    Interlocked.Increment(ref _transitionsLiftedByWatchdog);
                    Log.Debug($"watchdog transitions 0x{hwnd:X} {rec.Tag}: leaked suppression lifted");
                }
            }

            // dim leaks: a dimmed window that is ON SCREEN with nothing in flight and
            // no minimize to restore from is a bug — undo it fast. A dim on a window
            // that has never been shown is NOT a leak: the window is invisible anyway,
            // and holding it is precisely what lets a slow starter animate when it
            // finally shows (see WatchdogNeverShownHoldMs).
            var onScreen = NativeMethods.IsWindowVisible(hwnd)
                           && !NativeMethods.IsIconic(hwnd)
                           && !IsCloaked(hwnd);
            var dimAge = now - WindowDimmer.DimmedAt(hwnd);
            var holdLimit = rec.PendingDecloak
                ? 15_000
                : onScreen ? WatchdogDimLeakMs : WatchdogNeverShownHoldMs;

            // There is exactly ONE restore path now (RestoreCore: alpha + style + read-back
            // in one lane job), so the old "phase 1 landed, phase 2 did not" branch is
            // gone — it could never fire once RestoreCore became atomic, and a condition
            // that is always false is worse than no condition: it reads like a safety net
            // that does not exist.
            // `!rec.Landing` matters: a slow landing still owns its restore and is already
            // retrying it on the lane. Letting the watchdog fire a second restore there
            // creates two writers for one hand-over — the state this file spends its
            // comments eliminating. A wedged landing has its own ceiling (LandingRescue
            // 4s + RevealWhenStable attempt >= 12).
            if (!rec.Animating && !rec.Minimized && !rec.Landing && rec.DimPending == 0
                && WindowDimmer.IsDimmed(hwnd)
                && dimAge > holdLimit)
            {
                if (!RepostThrottled(hwnd)) continue;
                Log.Debug($"watchdog restore dim 0x{hwnd:X} {rec.Tag} "
                          + $"(dimmed {dimAge}ms ago, onScreen={onScreen})");
                // a restore posted to a wedged lane never runs — go around it
                if (CrossProc.IsStalledFor(hwnd)) WindowDimmer.RescueRestore(hwnd);
                else WindowDimmer.RestoreAsync(hwnd);
            }
        }

        foreach (var (hwnd, rec) in _records)
        {
            if (!NativeMethods.IsWindow(hwnd)) _records.TryRemove(hwnd, out _);
        }
        PublishRoutes();

        // prune stale throttle entries: nothing to remember for windows that are no
        // longer dimmed (a re-dim starts a fresh 5s window, which is correct)
        foreach (var (hwnd, t) in _repostMs)
            if (now - t > 60_000 && !WindowDimmer.IsDimmed(hwnd))
                _repostMs.TryRemove(hwnd, out _);
        foreach (var (hwnd, t) in _uiaWarmedMs)
            if (now - t > 60_000 && !NativeMethods.IsWindow(hwnd))
                _uiaWarmedMs.TryRemove(hwnd, out _);
    }

    // ---------------------------------------------------- native animation toggle

    /// <summary>
    /// Compatibility only: v0.6 and earlier flipped the system-wide MinAnimate flag while
    /// in fly-to-icon mode, and a crash could leave our value behind. Restore() gives the
    /// lease's original back and is a no-op when no lease exists — we never take the flag
    /// any more (see OnWatcherReady).
    /// </summary>
    private string BuildSummary(string reasons)
        => $"open summary: animated={_openAnimated} open-landed={_openLanded} open-cancelled={_openCancelled} "
           + $"native-no-pre-dim={_nativeNoPreDim} native-pending-dim={_nativePendingDim} "
           + $"late-dim-after-show={_nativeLateDim} iconic-native={_iconicNative} "
           + $"transitions-lifted-by-watchdog={_transitionsLiftedByWatchdog} "
           + $"landing-rescue-stuck={_landingRescueStuck} "
           + $"native-dim-undone-visible={WindowDimmer.VisibleUndone} "
           + $"dim-ledger-failed={WindowDimmer.LedgerFailures} "
           + $"rearm-count={_watcher.Clicks.RearmCount} stale-routing-native={_staleRoutingNative} "
           + $"reasons[{reasons}]";

    /// <summary>Writes a plain-text diagnostic summary (summary fields + recent log path)
    /// so field evidence does not require waiting for a clean exit.</summary>
    public string ExportDiagnostics()
    {
        var reasons = _nativeSkipByReason.Count == 0
            ? "none"
            : string.Join(", ", _nativeSkipByReason
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => $"{kv.Key}={kv.Value}"));
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinMotion");
        var path = Path.Combine(dir, "diagnostics.txt");
        var text = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}"
                   + $"{BuildSummary(reasons)}{Environment.NewLine}"
                   + $"watcher-faulted={_watcher.IsFaulted} hooks={_watcher.HooksInstalled}/4 clickHook={_watcher.ClickHookReady} "
                   + $"uia-last-pass={Uia.LastPassMs}ms uia-passes={Uia.TotalPasses}{Environment.NewLine}"
                   + $"log={Log.FilePath}{Environment.NewLine}";
        try
        {
            Directory.CreateDirectory(dir);
            AtomicFile.WriteAllText(path, text);
        }
        catch (Exception ex) { Log.Debug($"export diagnostics failed: {ex.Message}"); }
        Log.Info($"diagnostics exported to {path}");
        return path;
    }

    private void RestoreNativeMinimizeAnimation() => NativeAnimation.Restore();

    /// <summary>Toggle from the tray / settings (UI thread).</summary>
    public void SetEnabled(bool enabled)
    {
        var s = _settings;
        s.Enabled = enabled;

        _watcher.Host!.BeginOnHost(() =>
        {
            if (!enabled)
            {
                CleanupAllFlights("disabled");
                foreach (var rec in _records.Values) rec.Desired = DesiredState.Unknown;
                _routes = Array.Empty<RouteRow>();
                WindowDimmer.RestoreAllAsync();
                // restore deferred transition lifts immediately: while disabled nothing
                // covers these windows, and the +400ms sweep is no reason to wait
                WindowDimmer.FlushPendingTransitionsAsync();
                // cleans up a leftover lease from ≤v0.6; off-thread (registry + file I/O)
                _ = Task.Run(RestoreNativeMinimizeAnimation);
            }
            else
            {
                // first click after enabling must already have a fresh routing table
                PublishRoutes();
            }
        });
    }

    /// <summary>Unified disable/exit cleanup: unregister every landing copy, release
    /// every flight, clear covers and lift suppression — no leaked landing state.</summary>
    private void CleanupAllFlights(string reason)
    {
        _parkWanted = IntPtr.Zero;
        try { UnparkCopy(); } catch { /* host may be gone at exit */ }
        foreach (var rec in _records.Values)
        {
            if (rec.LandingSpec != null || rec.Landing || rec.LandingThumb != IntPtr.Zero || rec.LandingRelease != null)
            {
                var lt = rec.LandingThumb;
                var lr = rec.LandingRelease;
                rec.LandingGen++;
                rec.Landing = false;
                rec.LandingThumb = IntPtr.Zero;
                rec.LandingSpec = null;
                rec.LandingRelease = null;
                if (lt != IntPtr.Zero && _engine.IsRegistered(lt)) _engine.Unregister(lt);
                try { lr?.Invoke(); } catch { /* release is idempotent */ }
            }
            AbortPrimedCopy(rec);
            if (rec.Animating)
            {
                _engine.Cancel(rec.AnimId);
                rec.Animating = false;
                rec.FlightKind = FlightNone;
                rec.OpenSpec = null;
            }
            if (rec.TransitionsSuppressed)
            {
                try { WindowDimmer.LiftTransitionsAsync(rec.Hwnd); } catch { }
                rec.TransitionsSuppressed = false;
                rec.TransitionLiftDueMs = 0;
            }
            if (rec.DimChain.IsActive)
            {
                CompleteDimChain(rec, DimChainState.Refused, reason);
            }
        }
        _engine.CancelAll();
        // any flight whose completion was lost is cleared here; ParkIdle is idempotent
        Interlocked.Exchange(ref _flights, 0);
        try
        {
            _watcher.Host?.ClearAllFreezes();
            _watcher.ParkHost?.ClearAllFreezes();
        }
        catch (ObjectDisposedException) { }
        Log.Info($"flights cleaned ({reason})");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // Order matters. The old order (cancel animations → restore all → stop the
        // watcher LAST) left the watcher thread live while we cleaned up: a SHOW event
        // arriving mid-teardown dimmed a fresh window after RestoreAll, and an engine
        // already disposed could never fire its completion — the window stayed at
        // alpha 4 until the next WinMotion start. Shut the event source down first;
        // only then tear the rest down and give every window back.
        _shuttingDown = true;

        // 0. the dim's visibility sweep is a watcher-thread timer; its message loop is
        //    about to stop, and a stopped pump must not leave a timer behind
        lock (_awaitGate)
        {
            _awaitingShow.Clear();
            _showWatch?.Stop();
            _showWatch?.Dispose();
            _showWatch = null;
        }

        // 1. stop the event source and its message loop (watchdog, dwell timers and
        //    completion pumps die with it — no new dim can be created after this)
        _watcher.Dispose();

        // 2. stop the frame loop and cancel whatever it was rendering (completions
        //    fire here on THIS thread — the watcher is gone, so its thread-confined
        //    invariants no longer have a second reader)
        _engine.CancelAll();
        _engine.Dispose();

        // 2b. the same unified landing/flight cleanup the disable path uses: landing
        // copies and releases must not leak at exit either.
        CleanupAllFlights("exit");

        // 3. hand every window back, styles AND transition suppressions — posted to
        //    the sender lanes: a hung target app must not be able to stall our exit.
        //    Writes that cannot land in time stay in the on-disk ledger, and the next
        //    start's RecoverFromDisk finishes them (that is what the ledger is for).
        foreach (var rec in _records.Values)
        {
            AbortPrimedCopy(rec);
            rec.Animating = false;
            rec.OpenSpec = null;
        }
        WindowDimmer.RestoreAllAsync();
        // Busy-owner retry: a restore deferred by IsHungAppWindow (a busy — not dead —
        // owner) used to survive exit in the ledger and leave the window dark until
        // the next WinMotion start (the smoke test's Qt window). A short bounded
        // repost closes most of that risk window; a genuinely frozen owner still
        // lands in the ledger for the next start's RecoverFromDisk, by design.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (WindowDimmer.HasDimmed && sw.ElapsedMilliseconds < 2500)
        {
            Thread.Sleep(250);
            WindowDimmer.RestoreAllAsync();
        }
        WindowDimmer.FlushPendingTransitionsAsync();
        RestoreNativeMinimizeAnimation();
        WindowDimmer.FlushWrites(1000);

        // 4. the rest
        _rects.Dispose();
        _watchdog?.Stop();
        _watchdog?.Dispose();
        IsRunning = false;
        // One line that answers the pure-first trade for the whole session. Read it as:
        // animated = first shows that had an owned pre-show dim; the three native counts
        // are the deliberate fall-backs. late-dim-after-show is the only number that
        // represents a frame the user could have seen twice, and it must be 0.
        //
        // `reasons[...]` is the part that makes this line actionable: it names WHY each
        // fall-back happened, so "第一次打开还是没有动画" can be answered from the log
        // alone. In particular `native-no-pre-dim:fullscreen` must stay 0 — a non-zero
        // there means a verdict cancelled a take-over the dim had already won.
        var reasons = _nativeSkipByReason.Count == 0
            ? "none"
            : string.Join(", ", _nativeSkipByReason
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => $"{kv.Key}={kv.Value}"));
        var summary = BuildSummary(reasons);
        Log.Info(summary);
        Log.Info("orchestrator disposed");
    }
}
