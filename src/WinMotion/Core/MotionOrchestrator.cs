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
    private static int FreezeHoldMs
        => (int)Math.Clamp(AnimationEngine.CompositionPeriodMs * 3, 48, 96);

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

    public void Start()
    {
        if (IsRunning) return;

        _watcher.Handlers.ObjectCreate += OnObjectCreate;
        _watcher.Handlers.ObjectShow += OnObjectShow;
        _watcher.Handlers.ObjectHide += OnObjectHide;
        _watcher.Handlers.ObjectDestroy += OnObjectDestroy;
        _watcher.Handlers.Ready += OnWatcherReady;

        _watcher.Start();
        IsRunning = true;
        Log.Info("orchestrator started");
    }

    private void OnWatcherReady()
    {
        // watcher thread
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
        StartTaskbarSnapshotLoop();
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
            // keep this sweep alive for the session
            foreach (var (h, since) in _awaitingShow.ToList())
                if (now - since > 30_000) _awaitingShow.Remove(h);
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
        if (NativeMethods.IsWindowVisible(hwnd))
        {
            // Keep a record so the SHOW that follows can still take the window over —
            // GetOrAddRecord never touches an existing record, so a flight that is
            // already in the air is left completely alone. That includes the identity
            // stamp: a background dim task in flight for this window compares against
            // CreatedMs, and resetting it here would make that task tear the dim out
            // from under the flying copy (it cannot see the record's Animating flag
            // through the identity mismatch).
            var late = GetOrAddRecord(hwnd);
            if (!late.Animating) late.CreatedMs = Environment.TickCount64;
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
        rec.CreatedMs = Environment.TickCount64;
        rec.Origin = TryResolveOrigin(out var origin) ? origin : null;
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
        // a stale Minimized=true here suppresses the open flight's pixel hand-back
        // (the completion trusts the flag over IsIconic) — the new window would ride
        // dark for ~2s until the watchdog un-sticks it
        rec.Minimized = false;
        rec.PendingDecloak = false;
        RememberRect(rec, hwnd);
        rec.Tag = $"[{WindowHelpers.GetProcessName(hwnd)}|{WindowHelpers.GetClassName(hwnd)}]";

        // Hide BEFORE first composition so nothing ever pops on screen — but NEVER on
        // this thread. SetWindowLongPtr to a window whose owner is still inside
        // CreateWindowEx can block for tens of milliseconds before refusing (measured:
        // tonight's verify run — one refused attempt delayed the NEXT window's SHOW
        // event by 31ms, which is exactly the queue backlog that flashes windows on a
        // busy machine). The background task makes its first attempt within a
        // millisecond; this thread returns immediately and stays ready for SHOW.
        ScheduleDimAfterCreate(hwnd, rec.CreatedMs);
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
        => TryDimAfterCreate(hwnd, createdMs, 0);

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

    private void TryDimAfterCreate(IntPtr hwnd, long createdMs, int attempt)
    {
        // The runway is measured in SECONDS, not in attempts.
        //
        // A cold start is exactly the case this exists for, and it is exactly the case
        // where the first writes are refused: while the owner is inside CreateWindowEx
        // (Photoshop / Steam / Electron loading their bundle) the cross-process style
        // write is dropped, and it succeeds only once that call returns — which can be
        // 2–8 seconds later, still usually before ShowWindow.
        //
        // The old 260ms cap gave up long before that, so the window showed with no dim,
        // pure-first ruled "native", and a large app NEVER got an animation while a small
        // one always did ("有些应用有动画，有些没有"). The cap was there to stop helper
        // windows from burning lanes; the backoff below does that instead, and it does it
        // without a deadline. A refused attempt costs 30–390ms of ITS lane, so attempts —
        // not milliseconds — are the unit of damage: the tail waits 2s, which is ~9
        // attempts in 8 seconds instead of 64 in one.
        if (attempt >= DimRetryDelaysMs.Length || Environment.TickCount64 - createdMs > DimRetryRunwayMs) return;
        if (_shuttingDown || !_settings.Enabled) return;
        // identity: if the window died and the hwnd value was recycled, the record's
        // CreatedMs changed — stop rather than dim somebody else's window
        if (!_records.TryGetValue(hwnd, out var live) || live.CreatedMs != createdMs) return;
        if (NativeMethods.IsWindowVisible(hwnd) && !IsCloaked(hwnd)) return; // SHOW's decision now
        if (WindowDimmer.IsDimmed(hwnd)) return;

        // Counted BEFORE the post, not when the lane starts.
        //
        // There is a gap between CrossProc.Post returning and HideCore adding itself to
        // HideInProgress — the SHOW handler's `pending` test read both of those and
        // therefore answered "nothing is coming" for a write that was already queued. It
        // then latched the window native; the dim landed a moment later on a visible
        // window and was undone, which is the "appear → vanish → appear" flash that
        // pure-first exists to prevent. Measured on cold starts, where the gap is widest.
        // The lane invokes the continuation exactly once (CrossProc.LaneLoop), so this
        // balance is guaranteed.
        Interlocked.Increment(ref live.DimPending);
        // The FIRST attempt jumps the queue (urgent: attempt == 0 below): a window gets
        // exactly one chance to be dark before its first composition, and eleven helper
        // windows retrying behind it must not consume it. Retries go through the normal
        // queue.
        WindowDimmer.HideAsyncPreShow(hwnd, ok =>
        {
            Interlocked.Decrement(ref live.DimPending);
            // shutdown rescue runs ON THE LANE, before any marshal: BeginOnHost swallows
            // ObjectDisposedException after the host dies, and the rescue living only
            // inside the swallowed action left post-shutdown dims ownerless
            if (ok && (_shuttingDown || !_settings.Enabled))
            {
                WindowDimmer.RestoreAsync(hwnd);
                WindowDimmer.LiftTransitionsAsync(hwnd);
                return;
            }
            if (!ok)
            {
                // refused (owner still inside CreateWindowEx / hung / not dimmable):
                // retry with BACKOFF, not at a 1ms cadence.
                //
                // A refused attempt is not cheap: SetWindowLong is a synchronous
                // inter-thread message, so a window that will never accept layering
                // (UWP frames, helper windows) burns 30-95ms of ITS LANE per attempt
                // and then returns "refused" again. Measured on one Notepad cold start:
                // 30+ lane jobs and roughly 1.5s of lane occupancy inside 450ms, all of
                // it retries of 4-5 windows that were never going to be dimmed. The
                // visible cost was the OTHER end of the queue: the undo of a late dim
                // reported "restore not confirmed" a full second after the dim landed,
                // i.e. an invisible window for a second — the "卡一下" itself.
                //
                // The delays below still catch the intended case (the owner leaves
                // CreateWindowEx a few ms after CREATE) while leaving the lanes free
                // for the one window that matters.
                var delay = DimRetryDelaysMs[Math.Min(attempt, DimRetryDelaysMs.Length - 1)];
                _ = Task.Run(async () =>
                {
                    await Task.Delay(delay).ConfigureAwait(false);
                    TryDimAfterCreate(hwnd, createdMs, attempt + 1);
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
                    return;
                }
                if (NativeMethods.IsWindowVisible(hwnd) && !IsCloaked(hwnd))
                {
                    // a flight already in the air owns this dim — its completion performs
                    // the two-phase hand-over
                    if (live.Animating) return;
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
                // and the real one's SHOW is lost in the burst). Without this watch the
                // window sat at alpha 0 until the 1.5s leak check — measured 1,828ms of
                // "nothing happens when I click the app", then it appeared with no
                // animation. The dim therefore owns the detection of its own reveal.
                ArmShowWatch(hwnd);
            });
        }, urgent: attempt == 0);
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

    private void OnObjectShow(IntPtr hwnd, int eventTime)
    {
        KickTaskbarSnapshot();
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
        var pending = rec.DimPending > 0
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
                    // and nothing is coming — so close the state machine HERE. Leaving
                    // EverShown/TakeoverCancelled false kept the window looking "never
                    // shown" for the rest of its life: the next SHOW re-entered the same
                    // race, and the failure never reached `open summary`.
                    rec.TakeoverCancelled = true;
                    rec.EverShown = true;
                    rec.LastSkip = "native-no-pre-dim";
                    NativeSkip("native-no-pre-dim", hwnd, "dim undone before show");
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
        Log.Info($"open native 0x{hwnd:X} [{reason}] {detail}");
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
        rec.PendingDecloak = false;
        if (rec.Animating || rec.EverShown || rec.TakeoverCancelled) return;
        if (!WindowDimmer.IsReady(hwnd)) return; // write not confirmed — honest native show
        rec.EverShown = true;
        rec.DimOk = true;
            rec.TransitionsSuppressed = true;
        RememberRect(rec, hwnd);
        Log.Debug($"show 0x{hwnd:X}: decloaked — flying deferred animation");
        StartOpenAnimation(rec);
    }

    private void OnObjectHide(IntPtr hwnd)
    {
        KickTaskbarSnapshot();
        ReleaseCaptureSurface(hwnd);
        if (!_records.TryGetValue(hwnd, out var rec)) return;

        // A HIDE is also how Windows reports a window going iconic. For a minimize
        // gesture that is the moment the primed copy exists FOR — tearing it down here
        // is what made every minimize fall back to "copy up, gone, native collapse"
        // (measured: the HIDE reaches us between the prime and the curtain landing).
        if (!rec.Minimized) AbortPrimedCopy(rec);

        // A HIDE is ALSO what "the window went iconic" looks like on the wire. Cancelling
        // blindly here killed our own collapse mid-air: the copy disappeared and the
        // window was already invisible, so the user saw nothing for a beat — one of the
        // "偶发跳闪" sources. Only a hide that is NOT our minimize cancels the flight.
        var ownMinimize = rec.FlightKind == FlightMinimize
                          && (rec.Minimized || NativeMethods.IsIconic(hwnd));
        if (rec.Animating && !ownMinimize)
        {
            _engine.Cancel(rec.AnimId); // completion restores the window style
            rec.Animating = false;
            rec.OpenSpec = null;
        }
        if (rec.DimPending == 0) WindowDimmer.RestoreAsync(hwnd);
    }

    private void OnObjectDestroy(IntPtr hwnd)
    {
        KickTaskbarSnapshot();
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
        if (rec.Animating)
        {
            _engine.Cancel(rec.AnimId);
            rec.Animating = false;
            rec.OpenSpec = null;
        }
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
                if (_records.TryGetValue(hwnd, out var live) && live.Animating) return;  // a flight adopted it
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
    }

    // ------------------------------------------------------------- animations

    /// <summary>
    /// The window whose DWM transition we have already switched off, and when.
    ///
    /// Written from the mouse-hook thread, read from the watcher and from the
    /// auto-disarm. Only ever one window: a pre-arm is valid for the gesture that is
    /// about to happen, not for the session.
    /// </summary>
    private volatile IntPtr _preArmHwnd;
    private long _preArmMs;

    /// <summary>When the last taskbar press happened, across ALL windows — the cadence
    /// the user is clicking at is a property of the session, not of one icon.</summary>
    private long _lastPressMs;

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
    private volatile IntPtr _lastOwnedGestureHwnd;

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

    /// <summary>What the CURRENT left press would do if it ends as a click rather than a
    /// drag. Hook thread only: written on press, read and cleared on release.</summary>
    private enum PendingGesture { None, Restore, Interrupt, Collapse }

    private PendingGesture _pendingGesture;
    private IntPtr _pendingHwnd;
    private DRect _pendingButton;

    /// <summary>
    /// One left press, kept as a CONSUMABLE launch intent instead of a bare coordinate.
    ///
    /// A coordinate carries no evidence. "2.5s ago the user clicked at (x,y)" cannot tell
    /// "this window is the app that press started" from "the user clicked a paragraph and
    /// something else opened" — and a cold start slower than the timeout simply lost its
    /// origin, which is why raising the timeout was never the fix.
    ///
    /// An intent carries what actually links a press to a window:
    ///   · press time + a monotonic sequence (a newer press invalidates this one);
    ///   · whether it landed on the taskbar;
    ///   · the MEASURED rectangle of the thing under the pointer (taskbar button, or a
    ///     desktop item looked up off the hook thread), not a guessed size;
    ///   · one-shot consumption — one press may animate one window, not three.
    /// The window's own creation time then decides whether the press could have opened it
    /// at all. That is evidence a timeout can never provide.
    /// </summary>
    private sealed class LaunchIntent
    {
        public required DPoint Point;
        public required int Tick;
        public required bool OnTaskbar;
        public required long Seq;
        public int Consumed;

        private readonly object _gate = new();
        private DRect _source;
        private string _kind = "press";
        private string _name = "";

        public void SetSource(DRect rect, string kind, string name)
        {
            lock (_gate) { _source = rect; _kind = kind; _name = name; }
        }

        public (DRect Rect, string Kind, string Name) Source
        {
            get { lock (_gate) return (_source, _kind, _name); }
        }
    }

    private volatile LaunchIntent? _launch;
    private long _launchSeq;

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

    private bool OnPressStarted(DPoint pt)
    {
        if (_shuttingDown) return false;
        var s = _settings;
        if (!s.Enabled) return false;

        // A capture session owns every press, wherever it lands: the selection rectangle
        // is the user's gesture, not ours. Checked before ANY state is touched — the
        // gesture sequence, the launch intent and the desktop probe all used to run
        // first, which is why a press that started a snip could still consume the launch
        // anchor for the next app and hand the down back at the wrong point.
        if (Environment.TickCount64 < Volatile.Read(ref _captureActiveUntilMs))
        {
            Log.Debug($"press ({pt.X:F0},{pt.Y:F0}): capture session active — native");
            return false;
        }

        // OWNING a taskbar click (swallowing it, and animating minimize/restore) is a
        // different question from RECORDING where it landed. The record feeds the OPEN
        // animation, which exists in both modes — and gating it on the minimize mode meant
        // that in the default (official) mode every launched window grew out of its own
        // centre ("从屏幕中间长出来，不是从图标展开"), while the identical click behaved
        // correctly the moment minimize animations were switched on. Evidence collection
        // must not depend on a preference about a different animation.
        var ownsClicks = s.MinimizeRestoreMode == AppSettings.ModeWinmotion;

        // Counted for EVERY press, including ones we never own: "the user has moved on"
        // is exactly what a press somewhere else means, and a landing that was armed
        // before it must not raise its window over the new foreground.
        Interlocked.Increment(ref _gestureSeq);

        // FIRST, before any lookup can fail: this press is the origin of whatever window
        // appears next. Recording it only after TryGetButtonAt succeeded meant a press two
        // pixels off the snapshot — or one made while the snapshot was stale — left NO
        // origin at all, and the launch fell through to "grow out of the window centre".
        var intent = new LaunchIntent
        {
            Point = pt,
            Tick = Environment.TickCount,
            OnTaskbar = TaskbarLocator.IsOnTaskbar(pt),
            Seq = Interlocked.Increment(ref _launchSeq),
        };
        _launch = intent;
        // Not on the taskbar: this may be a desktop icon or a Start-menu tile. Its
        // rectangle is only obtainable through UIA (tens of ms), so it is measured on a
        // background task while the app is still starting. Until it lands — or if it
        // never does — the seed is the press point and is reported as an ESTIMATE.
        if (!intent.OnTaskbar) ProbeDesktopItem(intent);

        // a new press always replaces whatever the previous one intended
        _pendingGesture = PendingGesture.None;
        _pendingHwnd = IntPtr.Zero;

        // The origin is recorded; the click itself is Explorer's.
        if (!ownsClicks) return false;

        // Shift/Ctrl+click on a taskbar button means "new instance" / "run as admin". Those
        // are Explorer's gestures, not ours, and there is nothing to animate.
        if (NativeMethods.AnyModifierDown()) return false;

        // A screen-capture tool owns the whole drag. Its marquee can start anywhere —
        // including on the taskbar, which is where you start when you want to grab the
        // taskbar — and a press we swallowed there never reaches it: the selection is
        // empty, or the tool sits waiting for a press that will never come. Reading two
        // cached strings costs nothing on the hook thread (they are published by
        // OnForeground); looking anything up here would not be allowed.
        if (IsCaptureTool(_foregroundProcess, _foregroundClass))
        {
            Log.Debug($"press ({pt.X:F0},{pt.Y:F0}): '{_foregroundProcess}' is a capture tool — not owning it");
            return false;
        }
        if (!TaskbarLocator.TryGetButtonAt(pt, out var btn))
        {
            Log.Debug($"press ({pt.X:F0},{pt.Y:F0}): not over a taskbar button");
            return false;
        }
        // The cache said "a button is here"; the screen may disagree. A full-screen overlay
        // (snip, screenshot tool, video HUD) sits over the taskbar with WS_EX_NOACTIVATE,
        // so neither the cached foreground nor the class table notices it, and swallowing
        // this press is what corrupts the user's selection rectangle. Ask win32k.
        if (!IsPressReallyOnTaskbar(pt))
        {
            Log.Debug($"press ({pt.X:F0},{pt.Y:F0}): live root under the pointer is not the "
                      + "taskbar — native (something is covering it)");
            return false;
        }
        if (btn.Hwnd == IntPtr.Zero)
        {
            Log.Debug($"press ({pt.X:F0},{pt.Y:F0}): button '{btn.Name}' has no identified window — native");
            return false;
        }
        if (!_records.TryGetValue(btn.Hwnd, out var rec))
        {
            Log.Debug($"press 0x{btn.Hwnd:X}: no window record for this button — native");
            return false;
        }
        rec.LastTaskbarIconRect = btn.Rect;
        // The cadence of THIS gesture (press to press). Captured here, not at takeoff:
        // the restore starts at release, 60ms later, and that hold is not the cadence.
        //
        // Measured across the WHOLE session, not per window: a user alternating two icons
        // at 500ms is clicking at 500ms, and measuring per window made every first press
        // on a window look like "no cadence at all" — those ran the full 363ms flight and
        // were then collided with by their own second press (measured: 2 of 6 presses in
        // an AAB smoke run produced no state change).
        var pressNow = Environment.TickCount64;
        rec.GestureGapMs = _lastPressMs == 0 ? 0 : pressNow - _lastPressMs;
        rec.LastGestureMs = pressNow;
        _lastPressMs = pressNow;

        // Landing hand-over: Animating is already false, but the window is NOT settled —
        // the copy may still be standing and the transition lift is still owed. Measured
        // at 500ms, presses in this window were handed to the shell three times in a row
        // and only the last one produced a `minimize-start`; the other two were given away
        // and performed by nobody. Owning it here is the only way to have exactly ONE
        // actor, and it costs nothing when the shell would have acted: the gesture we run
        // is the same one the shell would have run.
        //
        // Collapse, never Interrupt. Interrupt means "bring it back" (FinishStaleSwallow
        // maps it to a restore); a press on a window that has just landed asks for the
        // opposite. Tying this to the wrong direction put the window back on screen and
        // inverted every following gesture — measured at 400ms before the direction was
        // tied to intent rather than to the current icon state.
        //
        // A drag is unaffected: the tracker hands the whole gesture to the shell as soon
        // as the pointer passes the drag threshold (OnPressHandedOff → HandOffToShell).
        //
        // Note the IsIconic condition. The hand-over deliberately keeps the window iconic
        // until the reveal, so a press here can find it in either state, and the two mean
        // opposite things:
        //   visible → the window has arrived; the press asks for it to go away (minimize),
        //             and owning it is what removes the shell from the loop.
        //   iconic  → the reveal has not happened yet. Swallowing it as a minimize is a
        //             NO-OP (HonourSwallowedMinimize returns immediately on an iconic
        //             window), so the click evaporates and the scan ends in the wrong
        //             state — measured as `E2E-FAIL: the window is not back on screen` on
        //             the 1000ms scan, 1 run in 3. Let the shell have this one.
        // ONE actor, both shapes.
        //
        // "Not revealed yet" used to be handed to the shell, on the theory that the shell
        // holds the current state at that one moment. It does not: we swallowed the click
        // that restored this window, so the taskbar button still calls it MINIMIZED. Over
        // 100 measured clicks at a 500ms cadence, 33 presses landed here — 18 made the
        // shell restore it again (a no-op, so the click did nothing) and 15 made it
        // minimize, i.e. the window appeared for 24ms and vanished. Neither is a decision;
        // both are the shell guessing about a state we changed behind its back.
        //
        // The intent is the same in both shapes — the window is arriving and the user
        // clicked it again, so put it back down — and we are the only party that knows it.
        // Landing hand-over: Animating is already false, but the window is NOT settled.
        //
        // "Not revealed yet" used to be handed to the shell, on the theory that the shell
        // holds the current state at that one moment. It does not: we swallowed the click
        // that restored this window, so the taskbar button still calls it MINIMIZED. Over
        // 100 measured clicks at a 500ms cadence, 33 presses landed here — 18 made the
        // shell restore it again (a no-op) and 15 made it minimize, i.e. the window
        // appeared for 24ms and vanished. Either way the click had no effect of its own,
        // which is exactly how "even presses return to the start" broke.
        //
        // The intent is the same in both shapes — the window is arriving and the user
        // clicked it again, so put it back down — and we are the only party that knows it.
        // Owning the press routes it through FinishStaleSwallow, which sets
        // rec.Minimized: that flag is what LandRestoreVisual/RevealWhenStable consult to
        // drop the copy and stop the reveal, so the landing really is cancelled rather
        // than raced. HonourSwallowedMinimize then no-ops when the window is still
        // iconic, which is the correct outcome for this click.
        if (!rec.Animating && rec.Landing)
        {
            _pendingHwnd = btn.Hwnd;
            _lastOwnedGestureHwnd = btn.Hwnd;
            _pendingButton = btn.Rect;
            _pendingGesture = PendingGesture.Collapse;
            Log.Debug($"press 0x{btn.Hwnd:X}: landing hand-over "
                      + $"(iconic={NativeMethods.IsIconic(btn.Hwnd)}) — owning the click as a collapse");
            return true;
        }

        if (rec.Animating)
        {
            if (rec.OpenSpec is not { PushedRect.IsValid: true })
            {
                Log.Debug($"press 0x{btn.Hwnd:X}: animating but no landing frame — native");
                return false;
            }
            if (rec.FlightKind == FlightMinimize) _pendingGesture = PendingGesture.Interrupt;
            else if (rec.FlightKind == FlightRestore) _pendingGesture = PendingGesture.Collapse;
            else
            {
                Log.Debug($"press 0x{btn.Hwnd:X}: animating ({rec.FlightKind}) — native");
                return false;
            }
        }
        else if (NativeMethods.IsIconic(btn.Hwnd))
        {
            // The window may have been open BEFORE WinMotion started: no SHOW event, no
            // foreground visit, so no recorded rectangle. Three sources, freshest first,
            // and they are the same three the minimize path uses — a window that can be
            // minimized by us can be restored by us.
            // IsOnScreen, not IsValid: a cached rect that is the -32000 sentinel passes
            // IsValid and would fly the copy to nowhere (measured: -32000,-32000 314x50,
            // then a 32618px "realign" and no animation at all).
            if (!rec.LastVisibleRect.IsOnScreen
                && _rects.TryGetVisible(btn.Hwnd, out var cached) && cached.IsOnScreen)
                rec.LastVisibleRect = cached;
            if (!rec.LastVisibleRect.IsOnScreen)
            {
                var placed = WindowHelpers.GetRestoreRect(btn.Hwnd);
                if (placed.IsOnScreen) rec.LastVisibleRect = placed;
            }
            if (!rec.LastVisibleRect.IsOnScreen)
            {
                Log.Debug($"press 0x{btn.Hwnd:X}: iconic but no restore rect — native");
                return false;
            }
            _pendingGesture = PendingGesture.Restore;
        }
        else
        {
            // visible and idle: this is a minimize. Kill the native genie now, before the
            // shell processes the press, and let the click through — MINIMIZESTART owns
            // the rest. NOT owned: minimising is Explorer's own action, and swallowing it
            // would mean implementing the minimize ourselves for no benefit.
            //
            // PRE-ARM THE COPY TOO, not just the transition. These two are a pair and
            // only the second one existed: PreArm switches DWM's own transition off, so
            // the window will vanish in a single frame the moment Explorer gets the
            // click — and the copy that is supposed to replace it was only registered
            // AFTER MINIMIZESTART arrived. Measured on the 600ms case (pass-through,
            // then SC_MINIMIZE 83ms later, then `minimize anim lat=16ms`): 16ms of
            // empty screen between the window and its copy, which is exactly the "闪"
            // the user reports. A parked copy is already registered and already drawn on
            // the window, so that path measures lat=0ms.
            //
            // The park has to be requested HERE because nothing else will: the restore
            // flight that just landed cleared it (OnRectChanged unparkes the copy of a
            // window that moves, and a restore moves it 1300px), and a hand that is
            // already resting on the button produces no further mouse-move to re-park it.
            _parkWanted = btn.Hwnd;
            var parkHost = _watcher.Host;
            if (parkHost != null) parkHost.BeginOnHost(() => ApplyPark(btn.Hwnd));
            else ApplyPark(btn.Hwnd);
            Log.Debug($"press 0x{btn.Hwnd:X}: visible and idle — pre-arm the minimize, click passes through");
            PreArm(btn.Hwnd);
            return false;
        }

        _pendingHwnd = btn.Hwnd;
        _lastOwnedGestureHwnd = btn.Hwnd;
        _pendingButton = btn.Rect;
        Log.Debug($"press 0x{btn.Hwnd:X}: owning {_pendingGesture} — decided on release");
        return true;
    }

    /// <summary>
    /// Hook thread: the press turned into a drag, and the tracker handed the whole gesture
    /// to Explorer. Forget the candidate, so no animation starts and nothing is left owed.
    /// </summary>
    private void OnPressHandedOff()
    {
        _pendingGesture = PendingGesture.None;
        _pendingHwnd = IntPtr.Zero;
        // DWM's transition was suppressed on the way in; a drag is not an animation, so the
        // window keeps whatever state it has and the suppression is lifted for next time.
        //
        // NOT LiftPreArm in-line: that ends in DwmSetWindowAttribute, an RPC into dwm.exe,
        // and this runs on the hook thread — the session's serial mouse queue. A DWM stall
        // longer than LowLevelHooksTimeout makes Windows silently drop the global hook, and
        // the symptom is "every click stops working" with nothing in the log.
        var pre = _preArmHwnd;
        if (pre == IntPtr.Zero) return;
        var host = _watcher.Host;
        if (host != null) host.BeginOnHost(() => LiftPreArm(pre));
        else LiftPreArm(pre);
    }

    /// <summary>
    /// Hook thread, on the release of a press we own. Explorer never saw the press, so this
    /// is the only place the gesture can happen.
    /// </summary>
    private void OnPressReleased(DPoint pt)
    {
        var gesture = _pendingGesture;
        _pendingGesture = PendingGesture.None;
        var hwnd = _pendingHwnd;
        _pendingHwnd = IntPtr.Zero;
        if (gesture == PendingGesture.None || hwnd == IntPtr.Zero) return;
        if (!NativeMethods.IsWindow(hwnd))
        {
            Log.Debug($"release 0x{hwnd:X}: window is gone — {gesture} dropped");
            return;
        }
        // released outside the button: the user changed their mind. Nothing has happened
        // yet, so "nothing" is a complete answer — there is no half-gesture to clean up,
        // because Explorer never saw the press.
        //
        // It is still worth a line: a swallowed press that produces NO other log looks
        // exactly like a bug from the outside, and "the click did nothing" was reported
        // against exactly this branch. The tolerance is 8px (the shell's own drag
        // threshold is 4), so this fires only for a deliberate drag-away.
        if (!_pendingButton.Contains(pt, 8))
        {
            Log.Debug($"release 0x{hwnd:X}: released {Math.Abs(pt.X - _pendingButton.CenterX):F0}px "
                      + $"outside the button — {gesture} cancelled");
            return;
        }
        if (!_records.TryGetValue(hwnd, out var rec)) return;

        // …and the same live check on the way out. The overlay can appear BETWEEN press and
        // release (Win+Shift+S fired by a macro, a screenshot tool polling the hotkey), and
        // the press was legitimately ours a moment ago. Running a minimize/restore on a
        // taskbar button that is currently covered would move a window the user is not
        // even looking at — and the snip would still be waiting for its release.
        if (!IsPressReallyOnTaskbar(pt))
        {
            Log.Debug($"release 0x{hwnd:X}: the taskbar is covered now — {gesture} dropped");
            return;
        }

        switch (gesture)
        {
            case PendingGesture.Restore:
                if (NativeMethods.IsIconic(hwnd) && rec.LastVisibleRect.IsValid)
                {
                    // The bool is the whole point. OwnClickForRestore refuses on a modifier
                    // key or a lost rectangle, and this hook has ALREADY swallowed the
                    // press — ignoring the result left the click consumed by nobody. Same
                    // evaporation the stale exits were fixed for, one branch deeper.
                    if (OwnClickForRestore(hwnd, rec, _pendingButton)) return;
                    FinishStaleSwallow(hwnd, rec, PendingGesture.Restore, "restore refused");
                }
                else
                {
                    // The ONE stale exit that must do nothing. The press asked for a
                    // restore and the window is already where the user wanted it — usually
                    // because our own flight finished between press and release. The first
                    // cut of this fix "honoured the debt" by toggling the button, which
                    // shows a window that appears and vanishes under a single click:
                    // measured at 450ms it cost the whole scan its final state
                    // (E2E-FAIL: "the window is not back on screen"). A debt is owed to
                    // the user's INTENT, and here the intent is already satisfied.
                    Log.Debug($"release 0x{hwnd:X}: restore gesture is satisfied "
                              + $"(iconic={NativeMethods.IsIconic(hwnd)} rect={rec.LastVisibleRect.IsValid}) — nothing to do");
                }
                return;
            case PendingGesture.Interrupt:
                if (rec.Animating && rec.FlightKind == FlightMinimize && OwnClickForInterrupt(hwnd, rec)) return;
                FinishStaleSwallow(hwnd, rec, PendingGesture.Interrupt, "interrupt");
                return;
            case PendingGesture.Collapse:
                if (rec.Animating && rec.FlightKind == FlightRestore && OwnClickForCollapse(hwnd, rec)) return;
                FinishStaleSwallow(hwnd, rec, PendingGesture.Collapse, "collapse");
                return;
        }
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
    private void FinishStaleSwallow(IntPtr hwnd, WindowRecord rec, PendingGesture gesture, string what)
    {
        var host = _watcher.Host;
        if (host == null || !NativeMethods.IsWindow(hwnd)) return;
        // IsIconic is a win32k lookup with no message sent to the target — safe here.
        var iconic = NativeMethods.IsIconic(hwnd);
        // The direction is the gesture's INTENT, never the state alone:
        //   Collapse  — the press interrupted a RESTORE, so the user asked for the window
        //               to go away. Finishing it with a restore is the exact opposite and
        //               it showed up immediately: measured at 400ms, `collapse gesture is
        //               stale (iconic=True) — honouring … with a native restore` put the
        //               window back on screen and inverted the rest of the sequence.
        //   Interrupt — the press interrupted a MINIMIZE, so the user asked for the
        //               window to come back.
        //   Restore   — the press asked for the window. If it got there on its own the
        //               request is already satisfied, and on a toggle button the click
        //               then means "put it away".
        var restore = gesture switch
        {
            PendingGesture.Collapse => false,
            PendingGesture.Interrupt => true,
            _ => iconic,
        };
        Log.Debug($"release 0x{hwnd:X}: {what} gesture is stale "
                  + $"(iconic={iconic} rect={rec.LastVisibleRect.IsValid}) "
                  + $"— honouring the swallowed click with a native {(restore ? "restore" : "minimize")}");
        // ONE closure on the watcher thread. This method runs on the HOOK thread — the
        // session's serial mouse queue — and it was writing rec.TransitionsSuppressed /
        // TransitionLiftDueMs / LiftDeferredByFlight directly, i.e. watcher-owned state
        // mutated from the one thread that must stay pure memory. It also issued the DWM
        // lift from there: DwmSetWindowAttribute is an RPC into dwm.exe, and a stall over
        // LowLevelHooksTimeout makes Windows silently drop the global mouse hook.
        var genAtPress = rec.Gen;
        host.BeginOnHost(() =>
        {
            if (_shuttingDown || rec.Gen != genAtPress || !NativeMethods.IsWindow(hwnd)) return;
            // A NEWER flight may have taken the window between the release and this queue
            // hop. Running a native ShowWindow now would fight it — the flight moves a
            // copy while this call snaps the real window, which is the "动画飞走了、窗口
            // 还留在原地" report, and it clears the transition suppression the flight still
            // owes. Re-apply the click's INTENT against the live flight instead, exactly
            // as a mid-flight click does; a flight already going that way has the intent
            // satisfied, so there is nothing to add.
            if (rec.Animating)
            {
                if (restore)
                {
                    if (rec.FlightKind == FlightMinimize) { BeginRestoreInterrupt(hwnd, rec); return; }
                }
                else if (rec.FlightKind == FlightRestore) { BeginRestoreInterrupt(hwnd, rec); return; }
                Log.Debug($"release 0x{hwnd:X}: {what} stale — a live {rec.FlightKind} flight "
                          + "already answers this click");
                return;
            }
            // Whatever runs next is NATIVE: no copy, no flight, so the window must be free
            // to play its own transition. Keeping a suppression we no longer need is what
            // the watchdog reports as `transitions lifted by watchdog`, and a suppressed
            // transition on the NEXT gesture is a hard cut the user feels as a dropped click.
            rec.TransitionsSuppressed = false;
            rec.TransitionLiftDueMs = 0;
            rec.LiftDeferredByFlight = false;
            if (!WindowDimmer.IsDimmed(hwnd)) WindowDimmer.LiftTransitionsNow(hwnd);
            // A minimize honour must ALSO take the window away from a landing that is
            // still handing it over.
            //
            // Measured at 450ms: press during a restore flight → Collapse; the release
            // arrives after the flight ended, so the collapse is "stale" and is honoured
            // natively — and 55ms later that flight's own landing ran SW_RESTORE and
            // uncovered the window. The click to put it away did nothing and the five-click
            // scan ended in the wrong state (`E2E-FAIL: the window is not back on screen`).
            // rec.Minimized is what LandRestoreVisual consults for "a newer gesture owns
            // this window"; IsIconic cannot answer it here because ShowWindowAsync below
            // has not reached the owner yet.
            if (!restore) rec.Minimized = true;
            if (restore) HonourSwallowedRestore(hwnd, $"stale {what}");
            else HonourSwallowedMinimize(hwnd, $"stale {what}");
        });
    }

    /// <summary>Hook thread: swallow a click that would restore a window we are animating.</summary>
    private bool OwnClickForInterrupt(IntPtr hwnd, WindowRecord rec)
    {
        if (NativeMethods.AnyModifierDown()) return false;
        if (_watcher.Host == null) return false;
        _watcher.Host.BeginOnHost(() => BeginRestoreInterrupt(hwnd, rec));
        ArmRestoreWatchdog(hwnd, rec);
        return true;
    }

    /// <summary>Hook thread: swallow a click that would restore a minimized window.</summary>
    private bool OwnClickForRestore(IntPtr hwnd, WindowRecord rec, DRect icon)
    {
        if (NativeMethods.AnyModifierDown()) return false;
        if (_watcher.Host == null) return false;
        var to = rec.LastVisibleRect;
        if (!to.IsValid) return false;   // nothing trustworthy to fly to: let the shell do it
        _watcher.Host.BeginOnHost(() =>
        {
            // Distinguish "refused" from "somebody is already doing it".
            //
            // The closure runs one or more queue hops after the press, and another gesture
            // can have started a flight for this window in between (double click, or a
            // press queued behind a landing). StartRestoreFromIcon then refuses because
            // rec.Animating is true — and the unconditional fallback below forced a native
            // SW_RESTORE, so the real window appeared UNDER a copy that was still growing:
            // the exact double image this whole path exists to avoid, and the reason a
            // rapid second click read as "炸开一下". A flight already answers the gesture;
            // only a refusal with nothing flying needs the native fallback.
            if (rec.Animating)
            {
                // Coming back while it is still going away is a reversal, not a restore —
                // the same gesture OwnClickForInterrupt runs. Anything else (a restore
                // already in flight) has the intent satisfied.
                if (rec.FlightKind == FlightMinimize) BeginRestoreInterrupt(hwnd, rec);
                else Log.Debug($"restore-from-icon 0x{hwnd:X}: a flight already answers this click "
                               + $"({rec.FlightKind}) — not forcing a native restore");
                return;
            }
            if (StartRestoreFromIcon(hwnd, rec, icon, to)) return;
            Log.Debug($"restore-from-icon refused 0x{hwnd:X} — restoring natively");
            NativeMethods.ShowWindowAsync(hwnd, NativeMethods.SW_RESTORE);
            RaiseToFront(hwnd, GestureSeq);   // honours the click that was swallowed just now
        });
        ArmRestoreWatchdog(hwnd, rec);
        return true;
    }

    /// <summary>
    /// Guards a swallowed click: if nothing has brought the window back, bring it back.
    ///
    /// The critical rule is that it must NEVER fire while a restore flight is still
    /// flying. The window is DELIBERATELY iconic for the whole flight (that is the design
    /// — see StartRestoreFromIcon), so "still iconic" alone is not evidence of failure.
    /// A flat 420ms net was shorter than a macOS-preset flight (480ms) and shorter than a
    /// stretched or stall-absorbed one, so it fired on the normal path: the real window
    /// popped to full size underneath a copy that was still growing. That is literally the
    /// double-image it was supposed to prevent.
    /// </summary>
    /// <summary>Hook thread: swallow a click that interrupts a growing copy.</summary>
    private bool OwnClickForCollapse(IntPtr hwnd, WindowRecord rec)
    {
        if (NativeMethods.AnyModifierDown()) return false;
        var host = _watcher.Host;
        if (host == null) return false;
        // No watchdog: the window is iconic already and stays iconic if this succeeds —
        // a failure simply leaves it minimized, which is what the user asked for.
        host.BeginOnHost(() => BeginMinimizeInterrupt(hwnd, rec));
        return true;
    }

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
    private static void HonourSwallowedRestore(IntPtr hwnd, string why)
    {
        if (!NativeMethods.IsWindow(hwnd)) return;
        Log.Debug($"interrupt 0x{hwnd:X}: {why} — honouring the swallowed click with a native restore");
        ShowGuarded(hwnd, NativeMethods.SW_RESTORE);
        NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOP, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        ForceForeground(hwnd);
    }

    /// <summary>Mirror of <see cref="HonourSwallowedRestore"/> for the collapse direction:
    /// the click asked for the window to go away, so it must go away.</summary>
    private static void HonourSwallowedMinimize(IntPtr hwnd, string why)
    {
        if (!NativeMethods.IsWindow(hwnd)) return;
        if (NativeMethods.IsIconic(hwnd)) return;      // already where the user wanted it
        Log.Debug($"interrupt 0x{hwnd:X}: {why} — honouring the swallowed click with a native minimize");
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
    private void ShowGuardedAndRaise(IntPtr hwnd, int cmd, long seq)
    {
        if (!NativeMethods.IsWindow(hwnd)) return;
        if (cmd is not (NativeMethods.SW_RESTORE or NativeMethods.SW_SHOW))
        {
            ShowGuarded(hwnd, cmd);
            return;
        }
        ShowGuarded(hwnd, cmd);
        // A queued (hung) restore has not taken yet; raising now would re-order the
        // minimized snapshot. Poll instead. A synchronous restore is already effective.
        if (NativeMethods.IsIconic(hwnd) || !NativeMethods.IsWindowVisible(hwnd))
            ArmRaiseWhenRestored(hwnd, seq, 40);
        else RaiseToFront(hwnd, seq);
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
    private void ArmRaiseWhenRestored(IntPtr hwnd, long seq, int attempts)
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
            if (NativeMethods.IsIconic(hwnd) || !NativeMethods.IsWindowVisible(hwnd))
            {
                ArmRaiseWhenRestored(hwnd, seq, attempts - 1);
                return;
            }
            RaiseToFront(hwnd, seq);
        });
    }

    private void BeginMinimizeInterrupt(IntPtr hwnd, WindowRecord rec)
    {
        if (_shuttingDown || !_settings.Enabled) { HonourSwallowedMinimize(hwnd, "disabled"); return; }
        if (rec.FlightKind != FlightRestore || rec.OpenSpec is not { } growing)
        {
            HonourSwallowedMinimize(hwnd, "the restore had already finished");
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
            ? double.NaN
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
        WindowDimmer.LiftTransitionsAsync(hwnd);
        rec.TransitionsSuppressed = false;
        StartMinimizeFrom(rec, from, icon, adopted, carry, fromOpacity);
    }

    /// <summary>
    /// True while a pass-through press on this window is waiting for the shell to act.
    /// The pre-arm and the resulting MINIMIZESTART are ~80ms apart; any rescue that looks
    /// at "iconic and nothing flying" inside that gap is looking at a gesture in progress,
    /// not at a failure. Read from a background thread, so it only trusts the volatile
    /// handle and a plain long read (aligned, x64-atomic) — no locks here on purpose.
    /// </summary>
    private bool IsPreArmed(IntPtr hwnd)
        => _preArmHwnd == hwnd && Environment.TickCount64 - _preArmMs < 1200;

    private void ArmRestoreWatchdog(IntPtr hwnd, WindowRecord rec, int attempt = 0)
    {
        var wait = attempt == 0 ? 620 : 320;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(wait).ConfigureAwait(false);
                if (!NativeMethods.IsIconic(hwnd)) return;          // already back
                // A LIVE gesture outranks every bookkeeping flag: as long as something is
                // still flying (or handing over), iconic is the design, not a failure.
                // This check deliberately comes FIRST — with the flag checked first, a
                // stale Minimized=true made the rescue a no-op in exactly the situation it
                // exists for (a swallowed click whose flight died), and the window stayed
                // down with no way back but a second click.
                if (rec.Animating || rec.Landing)
                {
                    if (attempt >= 12) return;                       // give up quietly at ~4s
                    ArmRestoreWatchdog(hwnd, rec, attempt + 1);
                    return;
                }
                // The user's LAST gesture may have been a minimize (they clicked again while
                // the copy was growing). Iconic is then the correct end state, not a failure
                // — restoring here would yank a window open that they just put away.
                if (rec.Minimized) return;

                // …and there is a gap this check used to miss: a pass-through press is
                // pre-armed ~80ms BEFORE the shell's MINIMIZESTART arrives, so for those
                // milliseconds iconic=true, rec.Minimized=false, nothing is flying. The
                // watchdog then "rescued" a window the user had just put away. Measured on
                // the 600ms scan: press 35.734 → this restore 35.816 → minimize-start
                // 35.819, i.e. it fought the click and flipped the whole sequence's parity.
                if (IsPreArmed(hwnd)) return;
                Log.Debug($"restore watchdog 0x{hwnd:X}: still iconic and nothing is flying — restoring");
                // NOT a bare ShowWindowAsync: this is the one rescue for "the click was
                // swallowed and the window never came back", and it used to queue the
                // restore and then call ForceForeground on a still-iconic window — which
                // the OS refuses, leaving the window minimized. Measured live as a
                // rescue that restored nothing. Go through the
                // watcher so the show, the raise and the queue are one ordered action.
                var host = _watcher.Host;
                if (host != null) host.BeginOnHost(() => ShowGuardedAndRaise(hwnd, NativeMethods.SW_RESTORE, GestureSeq));
                else ShowGuardedAndRaise(hwnd, NativeMethods.SW_RESTORE, GestureSeq);
            }
            catch { /* the window died: nothing to restore */ }
        });
    }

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
        StartRestoreAnimation(rec, to, from, adopted, carry,
            collapsing.LastOpacityBytes / 255.0);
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

        var dpi = NativeMethods.GetDpiForWindow(hwnd);
        if (dpi == 0) dpi = 96;
        var bw = (int)Math.Round(46 * dpi / 96.0);         // caption button, Windows 11 metric
        var bh = (int)Math.Round(40 * dpi / 96.0);
        if (bw < 14) bw = 46;
        if (bh < 14) bh = 40;
        // 4 buttons wide: the three real ones plus a margin for chrome that insets them
        return new DRect(r.Right - 4.0 * bw, r.Top, 4.0 * bw, bh + bh * 0.6);
    }

    /// <summary>
    /// Switches off DWM's own minimize transition for a window that is ABOUT to be
    /// minimized, so the window disappears in one frame instead of playing a genie our
    /// copy then has to fight.
    ///
    /// Auto-disarms: if the click turns out to be a maximize, a drag or nothing at all,
    /// the window must get its native transitions back — leaving them off would cost
    /// every later maximize/restore its animation.
    /// </summary>
    private void PreArm(IntPtr hwnd)
    {
        var now = Environment.TickCount64;
        // Record the suppression where the LANDING records its own. PreArm used to write
        // the attribute and remember nothing but a global hwnd+timestamp, so the record's
        // TransitionsSuppressed stayed false — and the watchdog, whose entire job is to
        // notice a leaked suppression, could not see this one. Measured on the 600ms scan:
        // two restores in a row never logged `transition suppression lifted` at all,
        // because the flag that would have made somebody responsible was never set.
        if (_records.TryGetValue(hwnd, out var armed))
        {
            armed.TransitionsSuppressed = true;
            armed.TransitionLiftDueMs = now + 660;   // the deadline the post below enforces
        }
        var prev = _preArmHwnd;
        if (prev == hwnd)
        {
            _preArmMs = now; // same gesture repeated: keep it armed, restart the timer
            return;
        }
        if (prev != IntPtr.Zero) LiftPreArm(prev);
        _preArmHwnd = hwnd;
        _preArmMs = now;
        // Off the hook thread: DwmSetWindowAttribute is an RPC into dwm.exe and the hook
        // thread is where every pointer event in the system waits its turn. It lands in
        // ~1ms on the watcher lane, still far ahead of Explorer's SC_MINIMIZE.
        var host = _watcher.Host;
        if (host != null) host.BeginOnHost(() => WindowDimmer.SuppressTransitionsNow(hwnd));
        else WindowDimmer.SuppressTransitionsNow(hwnd);
        PostOnHost(700, () =>
        {
            // Settle THIS window even if a newer pre-arm has taken the single global slot.
            // The old test was `_preArmHwnd == hwnd`, so an older window's post became a
            // no-op the moment another press re-armed a different window — its suppression
            // was then left for the sweep, which counted it as a leak (measured 1 per 2
            // runs on the 1000ms scan: press at 03.390, sweep lift at 04.331). The global
            // slot is only allowed to postpone a RE-ARM of the same window.
            if (_preArmHwnd == hwnd && Environment.TickCount64 - _preArmMs < 660) return;
            LiftPreArm(hwnd);
        });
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
        if (WindowFilter.IsIgnoredClass(hwnd)) return;   // desktop / taskbar / alt-tab
        if (WindowDimmer.IsDimmed(hwnd)) return;
        if (_records.TryGetValue(hwnd, out var rec) && (rec.Animating || rec.Primed)) return;
        var rect = WindowHelpers.GetVisibleRect(hwnd);
        if (!rect.IsValid || rect.W < 80 || rect.H < 60) return;
        if (!TryRegisterThumbnail(hwnd, out var thumb)) return;
        var host = _watcher.Host;
        if (host == null)
        {
            _engine.Unregister(thumb);
            return;
        }
        // below the window: invisible while it is up, revealed the frame it goes away,
        // and structurally unable to cover the window's own menus and popups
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

    /// <summary>Gives a pre-armed window its transitions back — unless a dim owns it
    /// now, in which case lifting the flag would re-enable DWM's restore transition
    /// under a flying copy (the double-animation this project exists to remove).</summary>
    private void LiftPreArm(IntPtr hwnd)
    {
        if (_preArmHwnd == hwnd) _preArmHwnd = IntPtr.Zero;
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd)) return;
        if (WindowDimmer.IsDimmed(hwnd)) return;                     // the dim's lifecycle owns it
        if (_records.TryGetValue(hwnd, out var rec) && rec.Animating)
        {
            // A newer flight owns the window. Do NOT drop the obligation: the attribute is
            // still switched off, and dropping it here is how the 600ms window ended up
            // with two restores that never handed it back. Push the deadline to now and
            // leave the flag set — the watchdog lifts it the moment nothing is flying.
            rec.TransitionLiftDueMs = Environment.TickCount64;
            // …and tell the meter whose debt this is. See WindowRecord.LiftDeferredByFlight.
            rec.LiftDeferredByFlight = true;
            return;
        }
        // Whoever performs the lift settles the ledger. Leaving TransitionsSuppressed set
        // after a successful lift is exactly how the watchdog came to lift the SAME
        // suppression a second time and count it as a leak (measured: press → pre-arm at
        // 03.390, sweep "leaked suppression lifted" at 04.331, 1 per 2 runs).
        if (_records.TryGetValue(hwnd, out var done))
        {
            done.LiftDeferredByFlight = false;
            done.TransitionsSuppressed = false;
            done.TransitionLiftDueMs = 0;
        }
        WindowDimmer.LiftTransitionsNow(hwnd);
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
        rec.Minimized = true;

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
        var iconRect = default(DRect);
        var tIcon = Environment.TickCount64;
        var iconKnown = rec.LastTaskbarIconRect.IsValid;
        if (iconKnown) iconRect = rec.LastTaskbarIconRect;
        else iconKnown = TaskbarLocator.TryGetIconForWindow(hwnd, out iconRect);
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
            // The dock-click path PRE-ARMS — suppresses DWM's own transition — before the
            // press ever reaches Explorer, on the promise that a flight replaces the
            // genie. Bailing here breaks that promise: with the transition suppressed and
            // no flight, the window vanishes in one frame. That is exactly "it just
            // flashes, there is no animation at all", and it is why the caption button
            // (which never pre-arms) looked better than the dock icon.
            LiftPreArm(hwnd);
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
            LiftPreArm(hwnd);      // no flight ⇒ the native genie must be allowed back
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
            LiftPreArm(hwnd);      // no flight ⇒ the native genie must be allowed back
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
            DurationMs = StretchDuration(Math.Clamp(s.MinimizeDurationMs, 80, 900), from, iconRect),
            Curve = CurveKind.InOutQuart,
            StartOpacity = 1.0,
            EndOpacity = 0.0,
            FadeInFraction = 0,
            FadeOutStartFraction = 0.72, // solid while shrinking, fade right at the icon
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
        if (alreadyPrimed) _watcher.Host?.ShowForFlight();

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
    private void StartMinimizeFrom(WindowRecord rec, DRect from, DRect iconRect,
        IntPtr adoptThumb = default, DVec carry = default, double adoptedOpacity = double.NaN)
    {
        var hwnd = rec.Hwnd;
        if (!from.IsValid || !iconRect.IsValid)
        {
            // cannot fly: a copy adopted from the interrupted flight has nobody left to
            // unregister it, so hand it back here
            if (adoptThumb != IntPtr.Zero) _engine.Unregister(adoptThumb);
            return;
        }

        var thumb = adoptThumb;
        if (thumb == IntPtr.Zero && !TryRegisterThumbnail(hwnd, out thumb))
        {
            WindowDimmer.RestoreAsync(hwnd); // cannot animate — hand the window back
            return;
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
            DurationMs = StretchDuration(
                Math.Clamp(_settings.MinimizeDurationMs, 80, 900) * 0.85, from, iconRect),
            Curve = CurveKind.InOutQuart,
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
            FadeOutStartFraction = 0.72,
            // reversal: continue from the copy's position AND speed (see AnimSpec.Spring)
            Spring = true,
            Velocity0 = carry.Clamped(40.0, 25.0),
        };
        rec.OpenSpec = spec;
        rec.Animating = true;
        rec.FlightKind = FlightMinimize;
        rec.FlightSeq = GestureSeq;   // which gesture this flight answers to
        rec.AnimStartedMs = Environment.TickCount64;
        rec.TransitionLiftDueMs = Environment.TickCount64 + (long)spec.DurationMs + 400;
        TakeOff(rec, thumb, spec, dwellRemoval: false, onOwned: () =>
        {
            rec.Animating = false;
            rec.FlightKind = FlightNone;
            rec.OpenSpec = null;
            // Same obligation chain as the normal minimize flight (:2543-2550): the
            // suppression written above must be handed back by whoever finishes the
            // flight, or DWM keeps that window's transitions disabled forever.
            WindowDimmer.LiftTransitionsAsync(hwnd);
            rec.TransitionsSuppressed = false;
            rec.TransitionLiftDueMs = 0;
            rec.LiftDeferredByFlight = false;
            Log.Info($"flight min(interrupt) 0x{hwnd:X} {spec.FramesPushed}f {spec.ActualMs:F0}ms");
        });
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
        rec.Minimized = false;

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
        if (rec.Animating) return false;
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
            DurationMs = BudgetedDuration(
                StretchDuration(Math.Clamp(s.RestoreDurationMs, 80, 900), iconRect, to), rec),
            Curve = s.OpenCurveKind,
            Overshoot = Math.Clamp(s.Overshoot, 0, 0.35),
            StartOpacity = Math.Clamp(s.StartOpacity, 0.3, 1.0),
            EndOpacity = 1.0,
            FadeInFraction = 0.08,
        };
        rec.LastVisibleRect = to;
        rec.OpenSpec = spec;
        rec.Animating = true;
        rec.FlightKind = FlightRestore;
        rec.FlightSeq = GestureSeq;   // which gesture this flight answers to
        rec.AnimStartedMs = Environment.TickCount64;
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
        Log.Debug($"restore anim 0x{hwnd:X} {rec.Tag} from icon "
                  + $"({iconRect.CenterX:F0},{iconRect.CenterY:F0}) -> ({to.X:F0},{to.Y:F0} {to.W:F0}x{to.H:F0})");
        return true;
    }

    /// <summary>Runs on the watcher thread (marshalled from RectCache).</summary>
    private void StartRestoreAnimation(WindowRecord rec, DRect to, DRect? reverseFrom = null,
        IntPtr adoptThumb = default, DVec carry = default, double adoptedOpacity = double.NaN)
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
            DurationMs = BudgetedDuration(
                StretchDuration(Math.Clamp(s.RestoreDurationMs, 80, 900), startRect, to), rec),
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
            // reversal of a collapse: keep the speed it already had
            Spring = reverseFrom is { IsValid: true },
            Velocity0 = carry.Clamped(40.0, 25.0),
        };
        rec.OpenSpec = spec;
        rec.Animating = true;
        rec.FlightKind = FlightRestore;
        rec.FlightSeq = GestureSeq;   // which gesture this flight answers to
        rec.AnimStartedMs = Environment.TickCount64;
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
        Log.Debug($"restore anim 0x{hwnd:X} {rec.Tag} from ({anchor.X:F0},{anchor.Y:F0})");
    }

    /// <summary>
    /// "从哪来" for windows that actually have an origin: a fresh click, or an older one
    /// while the foreground is still stuck on a shell surface (a slow cold start in
    /// flight). Deliberately NEVER the live cursor position (that makes the animation
    /// chase the mouse).
    ///
    /// This does NOT invent an origin for windows that have none — that is the user's
    /// fallback setting, applied in <see cref="ResolveAnchor"/>. An earlier version
    /// returned "the centre of the previous foreground window" here, which silently
    /// overrode the configured "fly in from the taskbar" and made explorer windows
    /// explode out of the middle of the screen.
    /// </summary>
    private bool TryResolveOrigin(out DPoint origin)
    {
        if (_watcher.Clicks.TryGetRecentClick(out origin, out _)) return true;

        if (_watcher.Clicks.TryGetClickWithin(10_000, out var older, out _)
            && (IsShellSurface(_currentFg) || TaskbarLocator.IsOnTaskbar(older)))
        {
            // a click ON a taskbar icon is an unambiguous launch gesture even when the
            // foreground is still the previous app — slow cold starts (Steam/PS/WPS)
            // launched from a pinned taskbar icon used to lose their click origin
            // after 1.5s and fall back to a generic anchor
            origin = older;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Where the copy takes off from, honouring the user's fallback choice:
    ///   taskbar → the taskbar of the window's own monitor
    ///   centre  → the window the user was working in, else the window itself
    /// </summary>
    /// <summary>
    /// Where the flight starts, in order of EVIDENCE — not in order of history.
    ///
    /// The old order put `rec.Origin` first. That value is "the most recent click 1.5s
    /// before this window was created", and for a launch it is very often a click on the
    /// desktop, a browser paragraph or a menu — anything the user happened to touch just
    /// before. Because that coordinate is not on the taskbar, ResolveOpenStartRect could
    /// not find a button for it and fell through to the window's own centre, with a
    /// 260px seed. Measured over the last 40 launches: ~2/3 went that way. That is the
    /// literal "it does not grow out of the icon, it pops out of the desktop".
    ///
    /// Evidence order:
    ///   1. the press, IF it landed on the taskbar — the only thing that means "the icon
    ///      the user clicked";
    ///   2. the press anywhere else (desktop icon, Start-menu tile, jump list) — still
    ///      the physical origin of the launch, measured in the same 2.5s window. It beats
    ///      the taskbar button because that button exists only because the window is
    ///      opening;
    ///   3. the window's OWN taskbar button — for launches with no press at all (keyboard,
    ///      Win+E, a second instance started by another app);
    ///   4. a historical click, only for a window we have never shown before;
    ///   5. the window centre — and the caller must treat that as "no origin", not as
    ///      "it came from here".
    /// </summary>
    private DPoint ResolveAnchor(WindowRecord rec, DRect windowRect)
    {
        var s = _settings;
        AnchorRect = default;
        AnchorName = "";
        var it = _launch;

        if (it != null && OriginOnSameMonitor(it.Point, windowRect))
        {
            var age = unchecked((uint)(Environment.TickCount - it.Tick));
            // The window's own birth time is evidence a timeout can never give: a window
            // that already existed when the press happened cannot have been opened by it.
            // CreatedMs is TickCount64; its low 32 bits live in the same domain as Tick.
            var windowAge = unchecked((uint)(Environment.TickCount - (int)rec.CreatedMs));
            var openedByThisPress = windowAge <= age;
            var linked = openedByThisPress && age <= LaunchIntentMaxMs;

            if (linked && Interlocked.CompareExchange(ref it.Consumed, 1, 0) == 0)
            {
                var (srcRect, kind, name) = it.Source;
                if (it.OnTaskbar)
                {
                    AnchorSource = "taskbar-press";
                    return it.Point;
                }
                if (kind == "desktop-item" && srcRect.IsValid)
                {
                    // the MEASURED rectangle of the item the pointer was on
                    AnchorRect = srcRect;
                    AnchorName = name;
                    AnchorSource = "desktop-item";
                    return srcRect.Center;
                }
                AnchorSource = kind == "desktop-estimated" ? "press-estimated" : "press";
                return it.Point;
            }

            // No evidence this window came from that press (it was already open, or the
            // intent has been spent by a sibling window). Only a RECENT press is still
            // worth using, and only as the weaker "the pointer was there" answer.
            if (age <= LaunchOriginMs)
            {
                if (it.OnTaskbar) { AnchorSource = "taskbar-press"; return it.Point; }
                var (srcRect2, kind2, _) = it.Source;
                if (kind2 == "desktop-item" && srcRect2.IsValid)
                {
                    AnchorRect = srcRect2;
                    AnchorSource = "desktop-item";
                    return srcRect2.Center;
                }
                AnchorSource = "press";
                return it.Point;
            }
        }

        if (s.UnknownOriginFallback == "taskbar"
            && TaskbarLocator.TryGetIconForWindow(rec.Hwnd, out var icon))
        {
            AnchorSource = "icon-cache";
            return icon.Center;
        }

        if (rec.Origin.HasValue && OriginOnSameMonitor(rec.Origin.Value, windowRect))
        {
            AnchorSource = "record";
            return rec.Origin.Value;
        }

        // "previous foreground" is deliberately GONE. Starting from the app next door is
        // not "从哪来"; it is a second guess dressed up as an answer. If nothing above
        // matched, the honest result is the window's own centre, logged as such.
        AnchorSource = "window-centre";
        return windowRect.Center;
    }

    /// <summary>
    /// Measures the desktop item under the press, off the hook thread. UIA is the only
    /// way to answer "how big is the icon the user just clicked" that survives mixed DPI,
    /// icon-size settings, view modes and third-party shells; the registry value is a
    /// preference, not a rectangle. When it cannot be read the intent is marked
    /// "desktop-estimated" and the seed is the press point — never claimed as measured.
    /// </summary>
    private static void ProbeDesktopItem(LaunchIntent intent)
    {
        _ = Task.Run(() =>
        {
            try
            {
                // The press must have landed ON THE DESKTOP, not on a window that happens
                // to cover the same coordinates: a click at (80,70) inside a maximised
                // editor is not a click on the desktop icon underneath it. "Never grow out
                // of the wrong place" beats coverage, so an ambiguous hit is reported as a
                // plain press rather than as a desktop item.
                if (!PressIsOnDesktop(intent.Point))
                {
                    intent.SetSource(default, "not-desktop", string.Empty);
                    return;
                }
                if (TaskbarLocator.TryGetDesktopItemAt(intent.Point, out var rect, out var name))
                {
                    intent.SetSource(rect, "desktop-item", name);
                    return;
                }
            }
            catch { /* UIA is best-effort: never block the animation on it */ }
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

    /// <summary>Shell surfaces are exactly the window classes we never animate.</summary>
    private bool IsShellSurface(IntPtr hwnd)
        => hwnd != IntPtr.Zero
           && NativeMethods.IsWindow(hwnd)
           && WindowFilter.IsIgnoredClass(hwnd);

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
        if (heldByUs) return true;
        if (WindowFilter.IsFullscreen(hwnd)) { reason = "fullscreen"; return false; }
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
        // button for the app. This is the only mapping that works for apps whose button
        // is labelled in Chinese while the binary is English (WeChat.exe → "微信"), and
        // it costs nothing — the click point IS the answer.
        if (rec.Origin.HasValue && TaskbarLocator.IsOnTaskbar(rec.Origin.Value))
            TaskbarLocator.RememberLaunch(hwnd, rec.Origin.Value);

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
            DurationMs = StretchDuration(Math.Clamp(s.OpenDurationMs, 80, 900), startRect, to),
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
            FadeOutStartFraction = 0.90,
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
        }, splash: splash);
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
                DurationMs = StretchDuration(Math.Clamp(s.OpenDurationMs, 80, 900), startRect, to),
                Curve = s.OpenCurveKind,
                Overshoot = Math.Clamp(s.Overshoot, 0, 0.35),
                StartOpacity = Math.Clamp(s.StartOpacity, 0.3, 1.0),
                EndOpacity = 1.0,
                FadeInFraction = 0,
                FadeOutStartFraction = 0.90,
            };

            rec.OpenSpec = spec;
            rec.EverAnimated = true;
            rec.Animating = true;
            rec.FlightKind = FlightOpen;
            rec.FlightSeq = GestureSeq;   // which gesture this flight answers to
            rec.AnimStartedMs = Environment.TickCount64;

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
    private void BeginFlight()
    {
        Interlocked.Increment(ref _flights);
        // any flight raises the overlay above everything — a parked copy would then be
        // sitting ON TOP of its window instead of behind it
        UnparkCopy();
        var host = _watcher.Host;
        if (host == null) return;
        // UNCONDITIONAL. HideOverlay is ShowWindowAsync, so a previous flight's hide
        // can still be sitting in this very thread's message queue when the next flight
        // starts. Skipping the show because FlightShown is still true let that queued
        // hide land right afterwards: the overlay vanished and the new flight's copy
        // animated onto a hidden destination, which the user sees as the window
        // teleporting instead of flying. One SetWindowPos per flight is nothing next to
        // a 300ms animation, and this is the hot path that must never be clever.
        host.ShowForFlight();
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
        Action? onOwned = null, SplashHandle? splash = null)
    {
        var flight = PrimeFlight(thumb, spec);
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
    private Flight PrimeFlight(IntPtr thumb, AnimSpec spec, bool alreadyOnScreen = false)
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
        BeginFlight();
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
        PostOnHost(4000, () => LandingRescue(rec, thumb, flight, 0));

        rec.Landing = true;
        LandRestoreVisual(rec, thumb, spec, flight, 0, coverUntil);
    }

    /// <summary>
    /// The landing's last line of defence — an ADDRESSABLE state, not a closure.
    ///
    /// It used to exist only as a 4-second timer inside <see cref="BeginLanding"/>, and
    /// <see cref="RevealWhenStable"/> "gave up" by returning with <c>Landing</c> still
    /// true. That is a state machine lying about who owns the hand-over: the restore
    /// watchdog treats Landing as "a hand-over is running" and waits for a completion
    /// that may never come. Now the wedged path hands ownership over explicitly.
    /// </summary>
    private void LandingRescue(WindowRecord rec, IntPtr thumb, Flight flight, int attempt)
    {
        // Done first: DWM recycles thumbnail handles, so a bare IsRegistered check could
        // match a NEWER flight's copy and unregister it.
        if (flight.IsDone || !_engine.IsRegistered(thumb)) return;
        if (_shuttingDown || !NativeMethods.IsWindow(rec.Hwnd))
        {
            // The window is gone: there is nothing left to uncover, and the copy is stale.
            _watcher.Host?.ClearFreeze(rec.Hwnd);
            rec.Landing = false;
            _engine.Unregister(thumb);
            flight.End();
            return;
        }
        attempt++;
        // A NEWER gesture outranks a wedged hand-over.
        //
        // This loop restores the window and re-asserts it on top, forever, because a
        // restore that will not take must never leave the copy as the only thing on
        // screen. But "forever" also means it can outlive the gesture that started it:
        // measured as the user clicking the taskbar to put a window away, and four
        // seconds later the window climbing back out on its own ("最小化后它自己弹回来").
        // The new flight owns the window AND owns the dim: a restore lands through
        // LandRestoreVisual (which hands the dim back before capturing) and a minimize
        // that ends iconic is repaired by OnMinimizeEnd. Nothing is left for us to do
        // except stop pretending we still own it.
        if (rec.Minimized || rec.Animating)
        {
            Log.Debug($"landing 0x{rec.Hwnd:X}: rescue yields to a newer gesture "
                      + $"(minimized={rec.Minimized} animating={rec.Animating})");
            rec.Landing = false;
            _engine.Unregister(thumb);
            flight.End();
            return;
        }
        // Two clocks: eight fast attempts for the ordinary case (a lane that is briefly
        // busy), then a slow beat. The slow beat used to have NO terminal attempt at all,
        // on the theory that the loop is self-terminating. The shipped log says otherwise:
        // the SAME window logged `restore unconfirmed` in 17 sessions, and each one leaves
        // the copy standing indefinitely — a still picture of a window the user cannot
        // click or type into.
        //
        // The cap added here does NOT drop the copy. Dropping it is how the user ends up
        // staring at the desktop where their window should be, which is the one thing this
        // net exists to prevent. What the cap changes is the retry rate (1s → 5s), the
        // noise (one WARN instead of a Debug line forever) and the accounting (the count
        // reaches `open summary`, so a session that wedged is visible without reading 30k
        // log lines).
        var fast = attempt <= 8;
        // Logged through attempt 16, not just the fast ones: the interesting failure is the
        // hand-over that needs a SECOND to clear, and the old condition went silent exactly
        // there (attempt 9..15 printed nothing), which made one live investigation conclude
        // "the rescue never retried" when in fact it had.
        if (fast || attempt <= 16 || (attempt & 15) == 0)
            Log.Debug($"landing 0x{rec.Hwnd:X}: hand-over did not finish — restoring the window (attempt {attempt})");

        // ORDER MATTERS, and it is the whole point of this block: the window must be
        // PROVEN visible before the copy that covers it goes away. Dropping the copy
        // first is how the user ends up staring at the desktop where their window
        // should be. This net exists to guarantee "you always get your window back",
        // not "we always clean up".
        EnsureOnScreen(rec.Hwnd);
        var outcome = WindowDimmer.ForceRestoreAndVerify(rec.Hwnd);
        if (outcome != WindowDimmer.RestoreOutcome.Restored)
        {
            // NEVER uncover on a failed or unreadable restore. The old code gave up after
            // eight attempts and fell straight into the cleanup below — i.e. it removed
            // the only visible copy while the window was still at alpha 0, on the theory
            // that "we tried". The user's screen then showed whatever was behind it.
            //
            // There is deliberately no attempt ceiling here: the loop is self-terminating
            // (window destroyed → cleanup above; restore takes → cleanup below), and while
            // it runs the copy is a static picture of the window — visually identical to a
            // frozen app, which is exactly what a restore that will not take means.
            if (attempt == 8)
                Log.Error($"landing 0x{rec.Hwnd:X}: restore unconfirmed after 8 fast attempts ({outcome}) — copy kept, retrying slowly");
            if (attempt == RescueWarnAttempts)
            {
                Interlocked.Increment(ref _landingRescueStuck);
                Log.Error($"landing 0x{rec.Hwnd:X}: still unconfirmed after {attempt} attempts ({outcome}) — "
                          + "the copy stays up as a still frame and the retry drops to 5s; the window will not take a restore");
            }
            var delay = fast ? 150 : attempt >= RescueWarnAttempts ? 5000 : 1000;
            PostOnHost(delay, () => LandingRescue(rec, thumb, flight, attempt));
            return;
        }
        Log.Debug($"landing 0x{rec.Hwnd:X}: rescue confirmed visible after {attempt} attempt(s) — raising");
        _watcher.Host?.ClearFreeze(rec.Hwnd);
        // The window is PROVEN visible for the first time — everything up to here happened
        // while it was still hidden, so every SetWindowPos this loop issued (EnsureOnScreen)
        // was re-ordering a minimized snapshot and had no effect on the restored band. If
        // the rescue took a few seconds (an Electron app draining its queue), the user has
        // clicked other windows since; without this raise the window they asked for appears
        // BELOW all of them. That is the "restored but not on top" report, in its slow form.
        RaiseToFront(rec.Hwnd, rec.FlightSeq);
        rec.Landing = false;
        _engine.Unregister(thumb);
        flight.End();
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
        _engine.Unregister(thumb);
        try { _watcher.Host?.ClearFreeze(rec.Hwnd); } catch (ObjectDisposedException) { }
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
            if (!NativeMethods.IsWindow(hwnd))
            {
                rec.Landing = false; // or the next gesture's watchdog reads a dead hand-over
                _engine.Unregister(thumb);
                flight.End();
                return;
            }
            // a newer gesture (a fresh minimize) took the window over — it owns the veil.
            // Both flags must be cleared on every exit: Landing=true with nobody owning
            // the hand-over also disables the restore watchdog (it waits for Landing).
            if (rec.Minimized || rec.Animating)
            {
                Log.Debug($"landing 0x{hwnd:X}: a newer gesture owns the window "
                          + $"(minimized={rec.Minimized} animating={rec.Animating}) — copy dropped");
                rec.Landing = false;
                _engine.Unregister(thumb);
                flight.End();
                return;
            }
            // A dim still sitting on the window would freeze a dark picture and then
            // "reveal" a window nobody can see. Hand it back first, before the capture.
            if (WindowDimmer.IsDimmed(hwnd))
            {
                if (attempt < 3)
                {
                    WindowDimmer.RestoreAsync(hwnd, _ => _watcher.Host!.BeginOnHost(
                        () => LandRestoreVisual(rec, thumb, spec, flight, attempt + 1, coverUntil)));
                    return;
                }
                // Three hand-backs failed. Freezing now would capture a DARK picture, then
                // drop the cover and call the window "revealed" with nothing verifying it —
                // the window then stays invisible or iconic with no copy. The rescue lane
                // exists for exactly this: it proves the window visible
                // (ForceRestoreAndVerify) BEFORE anything is removed.
                Log.Debug($"landing 0x{hwnd:X}: dim survived {attempt} hand-backs — handing over to the rescue lane");
                LandingRescue(rec, thumb, flight, attempt);
                return;
            }
            // The window stayed iconic for the whole flight (we owned the click). Turn it
            // on NOW, while the copy stands on its exact rectangle.
            if (NativeMethods.IsIconic(hwnd))
            {
                // FREEZE FIRST — this is what removes the last flash.
                //
                // A DWM thumbnail is LIVE. The composition in which the window comes back
                // has no valid frame for that window yet (measured on WPS: real content
                // → pure white 5ms after ShowWindow → content 20ms later → white again for
                // 10ms; a native restore shows the desktop through for ~30ms at the same
                // moment), and the live copy faithfully relays that garbage at 1:1.
                //
                // The picture is painted INTO the overlay host — the same window the copy
                // already lives on. A separate cover window does not work: two
                // landings inside one hold stole each other's cover, a plain screen BitBlt
                // captured the wallpaper behind a layered thumbnail, and a cover that
                // missed its release stayed on top of the app looking like a hung window.
                var host = _watcher.Host!;
                var froze = host.FreezeAt(hwnd, spec.PushedRect);
                if (froze)
                {
                    // FreezeAt paints into the host and forces WM_PAINT, but a painted
                    // surface is not a PRESENTED one: DWM composites on its own cadence.
                    // Dropping the thumbnail and showing the window in the same tick can
                    // therefore expose one frame with neither — the white flash this
                    // machinery exists to remove. One composition in between is enough,
                    // and the copy still covers the window during it, so the wait is
                    // invisible to the user.
                    PostOnHost(FrameWaitMs(), () =>
                    {
                        if (LandingSuperseded(rec, flight, gen, "frozen reveal")) return;
                        // A collapse arrived while the copy was still standing and nothing
                        // has been revealed yet: the press was swallowed by us (see
                        // FinishStaleSwallow), so nobody else will act on it. Restoring now
                        // is what nullified that click — measured at 450ms, the honour
                        // minimized at 53.548 and this SW_RESTORE put the window back at
                        // 53.550, so the click did nothing and the five-click scan ended in
                        // the wrong state. Dropping the copy instead leaves the window
                        // exactly where the user asked for it.
                        if (CancelLandingForMinimize(rec, thumb, flight, gen)) return;
                        // the picture is pixel-identical to the copy and on the same
                        // surface, so dropping the thumbnail now is invisible
                        _engine.Unregister(thumb);
                        ShowGuardedAndRaise(hwnd, NativeMethods.SW_RESTORE, rec.FlightSeq);
                        // the flag must stay up for a moment after the reveal: DWM queues
                        // the restore transition while the window is still hidden, and
                        // lifting it in the same composition lets it play UNDER the picture
                        //
                        // OWNERSHIP IS A GENERATION QUESTION, NOT A FLIGHT QUESTION — this
                        // used to be guarded by LandingSuperseded, whose first line is
                        // `if (flight.IsDone) return true`. The freeze release below runs
                        // at FreezeHoldMs (32-64ms) and calls flight.End() on its way out,
                        // so by the time this 160ms callback fires the flight is ALWAYS
                        // done and the lift was ALWAYS dropped: the window kept
                        // DWMWA_TRANSITIONS_FORCEDISABLED until the watchdog's 1s sweep
                        // (measured 244-836ms late, 11/11 landings). Everyone of those
                        // milliseconds is the next manual minimize/restore playing as a
                        // hard cut — the "顿一下" that survives every curve change.
                        // LiftTransitionsSoon checks the generation and "is a newer
                        // gesture animating", which is the actual ownership test.
                        LiftTransitionsSoon(rec, gen, 160);
                        PostOnHost(FreezeHoldMs, () =>
                        {
                            if (LandingSuperseded(rec, flight, gen, "freeze release")) return;
                            host.ClearFreeze(hwnd);
                            rec.Landing = false;
                            flight.End();
                            Log.Debug($"landing 0x{hwnd:X}: window uncovered after {FreezeHoldMs}ms "
                                      + $"({spec.PushedRect.W:F0}x{spec.PushedRect.H:F0})");
                        });
                        Log.Debug($"landing 0x{hwnd:X}: window restored under a frozen frame "
                                  + $"({spec.PushedRect.W:F0}x{spec.PushedRect.H:F0})");
                    });
                    return;
                }
                // freeze failed: the same rule applies — a collapse that arrived during
                // the hand-over must not be undone by our own restore
                if (CancelLandingForMinimize(rec, thumb, flight, gen)) return;
                // SYNC, not async: the follow-up raise must be stacking a RESTORED window.
                // ShowWindowAsync only queues the restore, so ForceForeground/SetWindowPos
                // used to run against a still-iconic window — SetForegroundWindow on an
                // iconic window restores it itself, racing the queued SW_RESTORE, and a
                // HWND_TOP issued while iconic re-orders the minimized snapshot, not the
                // restored band. ShowGuarded is the sanctioned form (hung pre-check inside).
                ShowGuardedAndRaise(hwnd, NativeMethods.SW_RESTORE, rec.FlightSeq);
            }
            // the flag must stay up for a moment after the reveal: DWM queues the restore
            // transition while the window is still hidden, and lifting the flag in the
            // same composition lets it play UNDER our copy
            LiftTransitionsSoon(rec, gen, 160);
            var wait = (int)Math.Max(0, coverUntil - Environment.TickCount64);
            if (wait > 0) PostOnHost(wait, () =>
            {
                if (LandingSuperseded(rec, flight, gen, "reveal")) return;
                RevealWhenStable(rec, thumb, spec, flight, 0);
            });
            else RevealWhenStable(rec, thumb, spec, flight, 0);
        });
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
        if (_shuttingDown || !NativeMethods.IsWindow(hwnd))
        {
            rec.Landing = false;
            _engine.Unregister(thumb);
            flight.End();
            return;
        }
        // "Still iconic" is NOT proof that the user minimized us.
        //
        // ShowWindow(SW_RESTORE) is synchronous, but the shell's un-minimize can land one
        // composition later — so this branch, which exists to notice a user minimising
        // during the hand-over, also fired on OUR OWN restore that had not taken effect
        // yet. It then dropped the copy and ended the flight, leaving the window
        // minimized with nothing on screen: measured as 1-2 failures in 6 single clicks.
        // Only rec.Minimized is evidence of a user gesture; anything else is our own
        // restore still in flight, so retry it instead of giving up.
        if (!NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd))
        {
            if (rec.Minimized)
            {
                // a real user gesture: the window is supposed to be gone, the copy too
                rec.Landing = false;
                _engine.Unregister(thumb);
                flight.End();
                return;
            }
            if (attempt >= 6)
            {
                // A BUSY queue is not a failed restore, and the two must not be confused:
                // six attempts at 32ms is ~200ms, while an Electron window draining its
                // message queue after SW_RESTORE takes hundreds of milliseconds to
                // seconds. Handing over at 200ms used to work, but every frame of the
                // rescue ran while the window was still hidden — so by the time it
                // appeared, the raise had already been spent and the window came up
                // underneath whatever the user had clicked meanwhile. Give the queue a
                // bounded longer window first (the polling raise fires the moment the
                // restore takes), and only then hand over.
                if (NativeMethods.IsHungAppWindow(hwnd) && attempt < 20)
                {
                    ShowGuardedAndRaise(hwnd, NativeMethods.SW_RESTORE, rec.FlightSeq);
                    PostOnHost(150, () =>
                    {
                        if (LandingSuperseded(rec, flight, gen, "reveal hung retry")) return;
                        RevealWhenStable(rec, thumb, spec, flight, attempt + 1);
                    });
                    return;
                }
                // Six of OUR OWN restores did not take and the window is still not visible.
                // Dropping the copy here (as this used to) leaves the user with an empty
                // screen where the window should be; hand ownership to the rescue, which
                // retries until the window is PROVEN visible or destroyed.
                Log.Error($"reveal 0x{hwnd:X}: still not visible after 6 restores — handing over to the rescue");
                LandingRescue(rec, thumb, flight, 8);
                return;
            }
            if (NativeMethods.IsIconic(hwnd) || !NativeMethods.IsWindowVisible(hwnd))
            {
                // Two different reasons to be off-screen, and only ONE of them was handled.
                // `IsIconic` means the shell has not finished un-minimizing us. But a window
                // can also be "hidden and no longer iconic": the queued restore has already
                // pulled it out of the iconic state while WS_VISIBLE has not come back yet.
                // That state used to match no branch at all — the loop waited out its six
                // attempts doing nothing and then handed a perfectly restorable window to
                // the rescue (measured: 293ms of pure spinning before the ERR line).
                var iconic = NativeMethods.IsIconic(hwnd);
                Log.Debug($"reveal 0x{hwnd:X}: still off-screen after our own restore "
                          + $"(iconic={iconic} vis={NativeMethods.IsWindowVisible(hwnd)}) — retry {attempt + 1}");
                // synchronous for the same reason as the freeze-failure branch above: the
                // raise that follows must act on a restored window, not on an iconic one
                ShowGuardedAndRaise(hwnd,
                    iconic ? NativeMethods.SW_RESTORE : NativeMethods.SW_SHOW, rec.FlightSeq);
            }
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
            rec.Landing = false;
            _engine.Unregister(thumb);
            flight.End();
            return;
        }

        // Last call: is the window actually OPAQUE? If the dim is still at alpha 4
        // (phase 2 never landed, or a minimize re-asserted it behind our back),
        // revealing the copy would black the window out for a frame. Hand it back in
        // one step and keep covering until that lands.
        if (WindowDimmer.IsDimmed(hwnd))
        {
            if (attempt >= 12)
            {
                // Twelve separate cross-process restores did not take. Hand ownership to
                // the rescue NOW instead of returning with Landing still set: the window
                // must end up visible, and the state must say who is responsible for it.
                Log.Info($"landing 0x{hwnd:X}: dim would not come off after {attempt} attempts — "
                         + "handing over to the rescue");
                LandingRescue(rec, thumb, flight, 0);
                return;
            }
            WindowDimmer.RestoreAsync(hwnd, ok => _watcher.Host!.BeginOnHost(() =>
            {
                if (!ok)
                {
                    // Dropping the copy now would trade a covered window for an empty
                    // desktop: the window behind it is still at alpha 4. Keep covering it
                    // (the copy is the only visible thing) and try again.
                    Log.Debug($"landing 0x{hwnd:X}: dim restore refused (attempt {attempt + 1}) — staying covered");
                    PostOnHost(90, () => RevealWhenStable(rec, thumb, spec, flight, attempt + 1));
                    return;
                }
                // Do NOT drop the copy here — this return is what made the two steps below
                // DEAD CODE on every open animation.
                //
                // An opening window is ALWAYS dimmed at this point (that is pure-first), so
                // this branch is the one every open landing takes. Ending the hand-over
                // right here meant AlignForReveal (the landing rectangle is not always where
                // the window actually ended up) and RaiseZOrderOnly (a window that opened
                // while another was in front has to come to the front) NEVER RAN for an
                // open flight. Both symptoms are the ones reported: "落地弹一下尺寸" and
                // "新窗口跑到旧窗口下面".
                //
                // One composition so the opaque frame is actually presented, then re-enter
                // the normal path with IsDimmed now false, so alignment and z-order run.
                PostOnHost(FrameWaitMs(), () =>
                {
                    if (LandingSuperseded(rec, flight, gen, "dim handed back")) return;
                    RevealWhenStable(rec, thumb, spec, flight, attempt + 1);
                });
            }));
            return;
        }

        var live = WindowHelpers.GetVisibleRect(hwnd);
        var pushed = spec.PushedRect;
        // no recorded frame (a thumbnail that never accepted a push): we cannot prove
        // alignment, so align once and let the reveal happen on the next tick
        if (live.IsValid && !pushed.IsValid && attempt < 4)
        {
            _engine.AlignForReveal(thumb, live);
            // AlignForReveal moves the copy but knows nothing about the spec: without
            // this the next pass compares the window against the STALE landing rectangle
            // and "realigns" forever — measured as 4 identical 22px corrections in a row,
            // which is a visible shimmy at hand-over.
            spec.PushedRect = live;
            PostOnHost((int)Math.Clamp(AnimationEngine.CompositionPeriodMs, 8, 40),
                () => RevealWhenStable(rec, thumb, spec, flight, attempt + 1));
            return;
        }
        var delta = live.IsValid && pushed.IsValid ? RectDelta(live, pushed) : 0.0;
        if (delta > 1.0 && attempt < 2)
        {
            // Both rectangles, always: a delta that is the DPI inset (11px/side at 150%)
            // and a delta from a flight that stopped short look identical as a number, and
            // they need opposite fixes. This line is the evidence for which one it is.
            Log.Debug($"reveal 0x{hwnd:X}: window moved {delta:F1}px during the landing — realigning "
                      + $"(live {live.X:F0},{live.Y:F0} {live.W:F0}x{live.H:F0} "
                      + $"vs pushed {pushed.X:F0},{pushed.Y:F0} {pushed.W:F0}x{pushed.H:F0} "
                      + $"vs target {spec.To.X:F0},{spec.To.Y:F0} {spec.To.W:F0}x{spec.To.H:F0})");
            _engine.AlignForReveal(thumb, live);
            spec.PushedRect = live;
            var wait = (int)Math.Clamp(AnimationEngine.CompositionPeriodMs, 8, 40);
            PostOnHost(wait, () => RevealWhenStable(rec, thumb, spec, flight, attempt + 1));
            return;
        }
        if (delta > 1.0)
        {
            _engine.AlignForReveal(thumb, live); // last alignment before letting go
            spec.PushedRect = live;
            Log.Debug($"reveal 0x{hwnd:X}: still {delta:F1}px off after {attempt} realigns — aligned once more");
            // ...and give that alignment a composition to actually appear. Dropping the
            // copy in the same tick is the "last frame is at the old rectangle" jump.
            PostOnHost(FrameWaitMs(), () =>
            {
                if (flight.IsDone) return;
                rec.Landing = false;
                _engine.Unregister(thumb);
                flight.End();
            });
            return;
        }
        else
        {
            Log.Debug(live.IsValid
                ? $"reveal 0x{hwnd:X}: copy is on the window ({delta:F1}px) "
                  + $"live={live.X:F0},{live.Y:F0} {live.W:F0}x{live.H:F0} "
                  + $"pushed={pushed.X:F0},{pushed.Y:F0} {pushed.W:F0}x{pushed.H:F0}"
                : $"reveal 0x{hwnd:X}: window rect unavailable — revealing the last aligned frame");
        }
        // NO freeze on this path, deliberately.
        //
        // Freezing works when the window already HAS a valid frame to hold: a restored
        // window's pre-minimize surface. Here the surface was just rebuilt (the dim came
        // off) and the app has not painted into it yet, so the copy's last frame IS the
        // half-ready state — freezing it keeps the blank on screen for the whole hold
        // instead of the one or two compositions it would otherwise last. Measured as
        // "the open animation got worse". Let the window show its own frames.
        //
        // NO activation here. SetForegroundWindow raises a foreground change, which wakes
        // ApplyPark / the parked-copy machinery while this hand-over is still finishing;
        // measured as 5 restore flights in 2s and the window left minimized half the time.
        //
        // The Z-ORDER claim is a different question and it was simply missing: a window
        // opened over A must not finish its flight *underneath* A. Nobody else will raise
        // it — we swallowed the click that would have. Z-order only (never the keyboard),
        // and only while this flight still answers to the newest gesture: if the user has
        // pressed something since, they are looking at that, and raising this window would
        // be the reported "I clicked B and B went under A".
        RaiseZOrderOnly(hwnd, rec.FlightSeq);
        rec.Landing = false;
        _engine.Unregister(thumb);
        flight.End();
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
    private static void EnsureOnScreen(IntPtr hwnd)
    {
        if (!NativeMethods.IsWindow(hwnd)) return;
        if (NativeMethods.IsIconic(hwnd)) ShowGuarded(hwnd, NativeMethods.SW_RESTORE);
        if (!NativeMethods.IsWindowVisible(hwnd)) ShowGuarded(hwnd, NativeMethods.SW_SHOW);
        NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOP, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    private void RaiseToFront(IntPtr hwnd, long seq)
    {
        // Z-ORDER FIRST, UNCONDITIONALLY.
        //
        // A restored window comes back at its OLD band position — below everything that was
        // opened after it was minimized. Gating the raise on the gesture sequence meant any
        // press during the ~400ms flight (another app, an impatient second click on the
        // same icon, a touchpad graze) dropped the raise and left the window exactly there:
        // restored, animated, and buried. That reads as "还原完不在最上层，得再点一次".
        // Measured over one evening of E2E runs: 11 raise calls, 11 skipped — the gate was
        // not a corner case, it was the normal path.
        //
        // The inversion this gate was written to prevent ("B opened, B went under A") is
        // handled by ordering, not by refusing: a newer window's own landing raises it
        // afterwards, so the last window the user asked for still ends on top.
        //
        // Only the FOREGROUND half stays gated. Stacking a window on top is not the same
        // decision as pulling keyboard focus out of whatever the user is typing in.
        NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOP, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        if (seq != GestureSeq && _lastOwnedGestureHwnd != hwnd)
        {
            Log.Debug($"raise 0x{hwnd:X}: z-order only — a newer gesture owns the foreground");
            return;
        }
        ForceForeground(hwnd);
    }

    /// <summary>
    /// Takes the foreground — including the case where the system would refuse.
    ///
    /// SetWindowPos(HWND_TOP) is never refused, SetForegroundWindow frequently is: it
    /// requires that the calling thread owns the foreground, or that input was recently
    /// delivered to it. When WinMotion SWALLOWS the taskbar click there is no input at
    /// all — the click never reached Explorer — so the restore came back on top but with
    /// the keyboard still in the old window ("还原回来了，但打字进不去"). Attaching to the
    /// current foreground thread makes the request legal, which is the documented way
    /// around the foreground lock.
    /// </summary>
    private static void ForceForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd)) return;
        var fg = NativeMethods.GetForegroundWindow();
        if (fg == hwnd) return;
        // Attaching input to a HUNG foreground thread is a cross-thread operation against a
        // frozen queue — the same hazard ShowGuarded exists to avoid, and the caller here is
        // the watcher. Stacking the window (already done by the caller) is the part that
        // matters; the keyboard can stay where it is until the other app wakes up.
        if (fg != IntPtr.Zero && NativeMethods.IsHungAppWindow(fg)) return;
        var fgThread = fg != IntPtr.Zero ? NativeMethods.GetWindowThreadProcessId(fg, out _) : 0;
        var mine = (uint)NativeMethods.GetCurrentThreadId();
        var attached = fgThread != 0 && fgThread != mine
                       && NativeMethods.AttachThreadInput(mine, fgThread, true);
        try
        {
            NativeMethods.SetForegroundWindow(hwnd);
        }
        finally
        {
            // detach even if the call threw: leaving two threads sharing input state is
            // a session-wide oddity (both stop getting normal activation behaviour)
            if (attached) NativeMethods.AttachThreadInput(mine, fgThread, false);
        }
    }

    /// <summary>Top of the z-order, WITHOUT taking the keyboard. Used at an open landing:
    /// the window must not end up behind the one it was opened over, but stealing focus
    /// from a window the user has since activated would be a second bug.</summary>
    private void RaiseZOrderOnly(IntPtr hwnd, long seq)
    {
        // NO GATES. Both of them were wrong here:
        //
        // · the foreground-equality test ("only the window the user is looking at may be
        //   raised") never fires for exactly the launches that need it — background-start
        //   apps, single-instance re-raise, and cold starts where activation is still
        //   handing off between helper windows at the moment we land. Refusing to raise
        //   there reinstated the bug this method was written to fix.
        // · the gesture-sequence test is the same one removed from RaiseToFront: a stray
        //   press during a 400ms open flight would leave the new window at its creation
        //   band, behind whatever came forward meanwhile.
        //
        // Ordering still protects the "B opened, B under A" case: whichever window lands
        // last raises last, and the user's most recent request is the one that landed last.
        _ = seq;
        NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOP, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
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

    /// <summary>
    /// Nudges a duration up with the distance travelled — only a nudge.
    ///
    /// A previous version stretched 320ms to 386ms for an 816px flight, which quietly
    /// overrode the number the user had dialled in. Measured on a 120Hz panel a long
    /// flight is already ~100px per frame, so the original concern was overstated: this
    /// now adds at most 35%, and only past 450px.
    /// </summary>
    internal static double StretchDuration(double baseMs, DRect from, DRect to)
    {
        var dx = to.CenterX - from.CenterX;
        var dy = to.CenterY - from.CenterY;
        var distance = Math.Sqrt(dx * dx + dy * dy);
        // 0.35 let the same gesture take 340ms for one window and 459ms for another,
        // which reads as "sometimes it is quick, sometimes it drags" rather than as a
        // system. macOS holds its window transition at one duration; so do we, and the
        // remaining 18% only compensates for genuinely long travel.
        var extra = Math.Min(0.18, Math.Max(0.0, distance - 450.0) / 3600.0);
        return Math.Clamp(baseMs * (1.0 + extra), 80, 900);
    }

    // A press closer than this to the previous one is a BURST: the user is clicking the
    // icon repeatedly and every press has to be answerable.
    private const long BurstGapMs = 900;
    // Everything in a hand-over that is NOT the flight: 70ms press→takeoff, the app's own
    // 107-183ms to map a frame after SW_RESTORE (Electron), and the 48ms freeze.
    private const double HandOverOverheadMs = 300;
    private const double MinBurstDurationMs = 150;

    /// <summary>
    /// The flight must fit INSIDE the interval the user is clicking at.
    ///
    /// Hand-over = 70ms takeoff + flight + 107-183ms (the app mapping a frame after
    /// SW_RESTORE) + 48ms freeze. With the configured 363ms flight that is 588-664ms, so
    /// a 500ms click lands inside it — and a press inside the hand-over cannot be answered
    /// without either flashing the window or handing it to a shell whose taskbar button is
    /// out of date (measured: 15 dead presses + 18 twenty-four-millisecond flashes per
    /// 100 presses). The duration is the only elastic term, so it is derived from the
    /// interval instead of from the setting alone.
    ///
    /// A press more than <see cref="BurstGapMs"/> after the previous one is not a burst:
    /// the user is opening a window, and the configured duration is what they asked for.
    /// </summary>
    // A single click has no interval to measure, and it is still the ONE press that gets
    // collided with when the user starts a burst: measured 40 presses at a 500ms cadence
    // → 39 flips, always the first. Hand-over = 260 + 70 + ~100 + 48 = 478ms, i.e. inside
    // a 500ms cadence, so even the first press leaves the window settled before the second.
    private const double SingleClickBudgetMs = 260;

    private static double BudgetedDuration(double planned, WindowRecord rec)
    {
        var gap = rec.GestureGapMs;
        var budget = gap > 0 && gap <= BurstGapMs ? gap - HandOverOverheadMs : SingleClickBudgetMs;
        // NEVER build an inverted range. The settings slider allows a restore flight
        // shorter than MinBurstDurationMs, and Math.Clamp throws
        // ArgumentException("min > max") — not returns. This runs inside BeginOnHost,
        // i.e. on the UI thread, so the global handler at Program.cs reacts by calling
        // WindowDimmer.RestoreAllAsync: the click that asked for a restore evaporates AND
        // every unrelated open animation loses its dim in the same frame ("闪一下").
        // Flooring at the smaller of the two keeps the burst cap intact while making the
        // degenerate case a shorter flight instead of an exception.
        return Math.Clamp(Math.Min(planned, budget), Math.Min(MinBurstDurationMs, planned), planned);
    }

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
    {
        if (NativeMethods.DwmRegisterThumbnail(_watcher.Host!.Handle, hwnd, out thumb) != 0)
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
    private long _snapshotKickMs = Environment.TickCount64;
    /// <summary>A refresh was requested inside the throttle window and must run once the
    /// current one finishes (see KickTaskbarSnapshot — dropping it lost the real window).</summary>
    private int _snapshotDirty;

    /// <summary>
    /// Windows 11 re-centres the whole taskbar whenever a window opens or closes, so the
    /// table is at its most wrong exactly when the user is most likely to click it ("关掉
    /// 一个然后立刻点另一个"). 600ms is far too slow for that; a targeted rebuild 180ms
    /// after the change costs one extra walk and removes the whole class of "点 A 还原 B".
    /// </summary>
    private void KickTaskbarSnapshot()
    {
        var now = Environment.TickCount64;
        if (now - _snapshotKickMs < 300)
        {
            // TRAILING, not dropped.
            //
            // This is a leading-edge throttle: a cold start fires a burst of helper
            // CREATE/SHOW and the REAL window's SHOW arrives ~200ms later, inside the
            // window — so the kick that mattered was discarded and the 180ms refresh that
            // did run had already finished before the app existed. The new app's button
            // then stayed out of the snapshot until the periodic loop came round (every
            // 2.5s), and because Win11 centres the taskbar, every other icon's cached
            // rectangle was wrong too: clicks matched no button ("点任务栏没反应") or
            // flew to a neighbour's icon.
            Interlocked.Exchange(ref _snapshotDirty, 1);
            return;
        }
        _snapshotKickMs = now;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(180).ConfigureAwait(false);
                if (_shuttingDown) return;
                TaskbarLocator.RefreshSnapshot();
                foreach (var b in TaskbarLocator.Snapshot())
                {
                    if (b.Hwnd == IntPtr.Zero) continue;
                    if (_records.TryGetValue(b.Hwnd, out var rec)) rec.LastTaskbarIconRect = b.Rect;
                }
            }
            catch { /* a taskbar walk may fail; the periodic loop retries */ }
            finally
            {
                // an event that arrived while this refresh was queued or running still
                // needs its own pass — one extra walk, not a loop
                if (Interlocked.Exchange(ref _snapshotDirty, 0) == 1 && !_shuttingDown)
                {
                    _snapshotKickMs = 0;
                    KickTaskbarSnapshot();
                }
            }
        });
    }

    private void StartTaskbarSnapshotLoop()
    {
        _ = Task.Run(async () =>
        {
            // FIRST PASS IMMEDIATELY. This used to wait 600ms, which meant the snapshot was
            // EMPTY for the first 600ms of every session: a click in that window matched no
            // button, so it was neither owned nor recorded, and the first launch after a
            // start had no animation at all — "第一次点开没有动画，第二次才有". The walk
            // takes 30-80ms and runs on this background thread, so there is nothing to wait
            // for.
            await Task.Yield();
            while (!_shuttingDown)
            {
                try
                {
                    var paired = TaskbarLocator.RefreshSnapshot();
                    var snap = TaskbarLocator.Snapshot();
                    var written = 0;
                    foreach (var b in snap)
                    {
                        if (b.Hwnd == IntPtr.Zero) continue;
                        // a record for every button-bound window: the click hook refuses to
                        // act on a window it has no record for, so building them here is
                        // what makes the very first click after launch work
                        var rec = GetOrAddRecord(b.Hwnd);
                        rec.LastTaskbarIconRect = b.Rect;
                        written++;
                    }
                    if (Log.Verbose)
                        Log.Debug($"taskbar snapshot: {snap.Length} button(s), {paired} paired, "
                                  + $"{written} record(s) stamped");
                }
                catch (Exception ex) { Log.Debug($"taskbar snapshot loop: {ex.Message}"); }
                // Timeliness comes from KickTaskbarSnapshot (180ms after any create/show/
                // destroy), not from this loop. A full UIA walk loads Explorer's provider,
                // and at 600ms it was hammering it ~3 times a second while windows were
                // opening — measured as "点任务栏，第一下没反应". This loop is only the
                // safety net for changes nobody kicked (a window that moved without an
                // event), so it can be slow; 2.5s is still faster than the user noticing.
                try { await Task.Delay(2500).ConfigureAwait(false); } catch { return; }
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
        _watcher.Clicks.VerifyAlive();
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
                _engine.CancelAll();
                foreach (var rec in _records.Values)
                {
                    AbortPrimedCopy(rec);
                    rec.Animating = false;
                    rec.OpenSpec = null;
                }
                WindowDimmer.RestoreAllAsync();
                // restore deferred transition lifts immediately: while disabled nothing
                // covers these windows, and the +400ms sweep is no reason to wait
                WindowDimmer.FlushPendingTransitionsAsync();
                // cleans up a leftover lease from ≤v0.6; off-thread (registry + file I/O)
                _ = Task.Run(RestoreNativeMinimizeAnimation);
            }
        });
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
        Log.Info($"open summary: animated={_openAnimated} "
                 + $"native-no-pre-dim={_nativeNoPreDim} "
                 + $"native-pending-dim={_nativePendingDim} "
                 + $"late-dim-after-show={_nativeLateDim} "
                 + $"transitions-lifted-by-watchdog={_transitionsLiftedByWatchdog} "
                 + $"landing-rescue-stuck={_landingRescueStuck} "
                 + $"native-dim-undone-visible={WindowDimmer.VisibleUndone} "
                 + $"reasons[{reasons}]");
        Log.Info("orchestrator disposed");
    }
}
