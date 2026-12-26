namespace WinMotion;

internal sealed class WindowRecord
{
    public required IntPtr Hwnd;
    public long CreatedMs;

    /// <summary>
    /// Monotonic generation of THIS record's window. A recycled hwnd, a destroyed
    /// window, or a takeover that was cancelled bumps it, and every delayed
    /// continuation captures it before posting. Without it a timer armed for the
    /// previous gesture fires into the current one: measured as a window popping back
    /// up 3.6s after the user minimised it (a stale ShowWindow + SetWindowPos(HWND_TOP)
    /// from a landing that had already been superseded — which is also how the window
    /// the user had just opened ended up *underneath* the one they had just left).
    /// </summary>
    public int Gen;

    /// <summary>
    /// When this window was first SEEN visible (SHOW event, or the dim's own visibility
    /// poll when that event never arrives). 0 = never. Compared against the dim's
    /// ReadyMs: whichever came first decides whether the dim hid the window or merely
    /// blinked it.
    /// </summary>
    public long ShowSeenMs;

    /// <summary>The gesture sequence this window's current flight belongs to. A raise
    /// may only happen while it is still the newest gesture — see RaiseZOrderOnly.</summary>
    public long FlightSeq;
    private DRect _lastRect;
    private readonly object _lastRectGate = new();

    /// <summary>
    /// Four doubles written by the RectCache thread and read by the watcher — same
    /// torn-read discipline as <c>LastTaskbarIconRect</c> and <c>AnimSpec.To</c>.
    /// </summary>
    public DRect LastRect
    {
        get { lock (_lastRectGate) return _lastRect; }
        set { lock (_lastRectGate) _lastRect = value; }
    }

    private DRect _lastVisibleRect;
    /// <summary>
    /// Last known DWMWA_EXTENDED_FRAME_BOUNDS. The animation must use THIS rectangle,
    /// not GetWindowRect: measured on this machine a DWM thumbnail's source size is the
    /// visible frame (2142x1178 for a 2162x1188 window), so aiming the copy at the
    /// window rect stretches it by the invisible border on every side and the real
    /// window snaps inward at hand-over.
    /// </summary>
    public DRect LastVisibleRect
    {
        get { lock (_lastRectGate) return _lastVisibleRect; }
        set { lock (_lastRectGate) _lastVisibleRect = value; }
    }
    public DPoint? Origin;      // the window's birthplace (kept for its whole life)
    public bool DimOk;          // dimmed at creation → seamless open animation possible
    /// <summary>First moment we knew this window was visible (create-visible, SHOW or
    /// foreground). Compared with the pre-cover install time by every ghost: a cover
    /// installed after this moment would be painted over a visible window.</summary>
    public long FirstVisibleAtMs;
    public bool Animating;
    /// <summary>True from the moment a flight hands over to its landing until the copy is
    /// finally removed. The flight counter is already clear during that gap, so anything
    /// that decides "nothing is animating this window" must look at this too — the
    /// restore watchdog fired in exactly that gap and turned the window on under a copy
    /// that was still covering it.</summary>
    public bool Landing;
    public long AnimId;
    public long AnimStartedMs;



    public AnimSpec? OpenSpec;  // live-tracked while the open animation flies
    public bool EverAnimated;
    public bool EverShown;
    /// <summary>When this window last finished a landing/reveal. An existing-window ghost
    /// is refused for 1.5s after it so a reveal's own OnForeground can never replay a
    /// second launch animation over the window that just arrived.</summary>
    public long LastPresentedAtMs;
    /// <summary>True when a ghost is purely visual: the OS already activated/restored this
    /// existing window. The landing must not touch focus or z-order for it.</summary>
    public bool GhostPassive;
    /// <summary>The self-expiring icon-lead card for a running ghost flight (visual only).</summary>
    public IconLeadCard? IconLead;
    public string LastSkip = "never shown";
    public string Tag = "[|]"; // [process|class] captured at create (dead at destroy-time lookup)
    public bool Minimized;
    /// <summary>
    /// We asked DWM to suppress this window's transitions while it was dimmed. The
    /// attribute is write-only (reading it returns E_INVALIDARG), so the only way to
    /// know whether a lift leaked is to remember that we set it. A leaked suppression
    /// kills the window's own maximize/restore animation for the rest of its life —
    /// exactly the "WPS 从自由窗口到全屏没有动画" report.
    /// </summary>
    public bool TransitionsSuppressed;

    /// <summary>
    /// When the landing that owns the suppression intends to hand it back (TickCount64,
    /// 0 = nobody scheduled a lift). THE WATCHDOG MUST RESPECT THIS: the landing keeps the
    /// flag up for ~160ms after the reveal on purpose, and a 1s sweep that happens to tick
    /// inside that window would lift it early — harmless visually, but it destroys the one
    /// signal that distinguishes "the landing handed the flag back" from "the landing
    /// forgot and something else cleaned up" (measured: this race produced 1 watchdog lift
    /// in a session where every landing had already scheduled its own).
    /// </summary>
    public long TransitionLiftDueMs;

    /// <summary>
    /// This outstanding lift was DEFERRED because a newer flight had taken the window, so
    /// the sweep executing it is the designed path — not a leak.
    ///
    /// The watchdog's counter is a regression meter for one specific failure: an owner that
    /// forgot to hand the suppression back. Both the pre-arm timer and the landing's own
    /// 160ms post deliberately move the deadline to "now" when a flight gets in the way,
    /// which leaves the sweep to do the work. Counting those made a healthy 1000ms scan
    /// read as `transitions lifted by watchdog 1 time(s)` (measured 1 in 2 runs) and would
    /// have sent the next investigation after a leak that does not exist.
    /// </summary>
    public bool LiftDeferredByFlight;
    /// <summary>Which flight currently owns the window: 0 none, 1 open, 2 minimize,
    /// 3 restore. Win11 delivers duplicate MINIMIZESTART/END events for one gesture
    /// (measured: 8 flights for 4 gestures); a duplicate arriving while the SAME kind
    /// of flight runs must be ignored — cancelling and restarting mid-collapse
    /// restarts the shrink from full size, which reads as a stutter.</summary>
    public byte FlightKind;
    /// <summary>UWP frame window showed while DWMWA_CLOAKED — the animation is
    /// deferred until the UNCLOAK event fires (content ready).</summary>
    public bool PendingDecloak;
    /// <summary>
    /// A dim write for this window has been POSTED to a sender lane and its
    /// continuation has not run yet. Everything that would restore or re-dim the
    /// window early (duplicate SHOW, MINIMIZEEND, the watchdog leak check) must yield:
    /// the posted write + continuation own the dim for the length of this gap, and
    /// restoring "because nothing is in flight" here is exactly how a flight ended up
    /// animating a fully-visible window (double image).
    /// </summary>
    public int DimPending;

    /// <summary>
    /// TRUE once this window's first show was declared NATIVE.
    ///
    /// The product rule is "pure-first": a window that is already on screen and was not
    /// dimmed by us BEFORE it showed must never be hidden again just to replay an
    /// animation. Cancelling is therefore a one-way latch — it does not matter whether
    /// the reason was "no dim", "dim still in flight" or "a late dim landed"; a later
    /// event must not re-open the takeover. Without the latch the CREATE retry loop and
    /// a stuck SHOW handler could between them still dim a visible window, which is
    /// exactly the appear → vanish → fly bounce this rule exists to forbid.
    /// </summary>
    public bool TakeoverCancelled;

    /// <summary>
    /// Release action of the flight that currently owns this window. A hand-over
    /// (open→minimize, minimize→restore) ADOPTS the running copy instead of
    /// unregistering it, and <c>Detach()</c> deliberately never runs the old
    /// completion — so the overlay accounting has to be released by the adopter.
    /// Without it the flight counter never reaches zero and the full-screen overlay
    /// stays visible (and composited) for the rest of the process's life.
    /// Calling it twice is free: Flight.End is a CAS.
    /// </summary>
    public Action? FlightRelease;

    /// <summary>State holder shared with the engine's completion callback; Retarget
    /// swaps Spec/DwellRemoval/OnOwned in place so the same thumbnail and host reverse
    /// direction without a gap.</summary>
    public object? FlightState;

    /// <summary>Bound launch was provisional (no ownership of the intent). A provisional
    /// binding on a helper window must never release/animate the real window's cover.</summary>
    public bool LaunchProvisional;

    /// <summary>Other windows of a grouped taskbar button, brought forward together
    /// when this window finishes its restore/activation flight.</summary>
    public IntPtr[]? GroupPeers;

    /// <summary>
    /// The minimize path puts the copy UP over the window before it hides the window
    /// (see OnMinimizeStart: a copy drawn on the window it copies is invisible, and
    /// painting it first is what removes the blank frame between the curtain and the
    /// first animated frame). This flag marks exactly that gap — window not yet
    /// hidden, copy already registered, no flight running — so MINIMIZEEND, a
    /// duplicate MINIMIZESTART, HIDE/DESTROY and the watchdog can put the copy away
    /// instead of leaving a static picture glued to the screen.
    /// </summary>
    public bool Primed;
    public long PrimedAtMs;
    public IntPtr PrimeThumb;

    private DRect _lastTaskbarIconRect;
    private readonly object _iconRectGate = new();

    /// <summary>
    /// Written by a background UIA lookup, read by the watcher thread when the next
    /// flight starts. DRect is four doubles — a torn read would aim the copy at a
    /// rectangle that never existed, so it gets the same gate as AnimSpec.To.
    /// </summary>
    public DRect LastTaskbarIconRect
    {
        get { lock (_iconRectGate) return _lastTaskbarIconRect; }
        set { lock (_iconRectGate) _lastTaskbarIconRect = value; }
    }

    // ---- toggle state machine (watcher-owned; the hook reads only the routing snapshot) ----

    /// <summary>Bumped by every accepted owned click and every external state change.
    /// Delayed continuations capture it and no-op when it moved.</summary>
    public long Epoch;

    /// <summary>Number of owned clicks consumed for this window (parity accounting).</summary>
    public long ClickCount;

    /// <summary>The user's last intended visibility. Flipped exactly once per owned click.</summary>
    public DesiredState Desired;

    /// <summary>Monotonic self-request sequence: written just before we issue our own
    /// SW_MINIMIZE / SW_RESTORE. The newest request decides whether an arriving
    /// MINIMIZESTART/MINIMIZEEND is our confirmation or an external state change, even
    /// when the event is delayed past several clicks (Epoch equality failed there).</summary>
    public long SelfMinimizeReq;
    public long SelfRestoreReq;

    /// <summary>Token of the current landing/raise chain; an older landing or raise
    /// continuation must exit instead of fighting a newer one.</summary>
    public long RaiseGen;

    /// <summary>Launch evidence bound at CREATE (never the live press at SHOW).</summary>
    public LaunchIntent? BoundLaunch;
    public long LaunchPressSeq;
    public bool LaunchLinked;
    public IntPtr LaunchFgAtPress;
    /// <summary>Where the bound launch came from: launch / recent-click / none.</summary>
    public string LaunchKind = "";

    /// <summary>The overlay layer this window's current flight (or landing) lives on:
    /// a hot topmost host for minimize/restore/claimed open, a quiet normal-band host
    /// for background opens. The landing MUST freeze and clear on this same host —
    /// thumbnails and frozen pictures are drawn by the host that owns them.</summary>
    public OverlayHost? FlightHost;
    /// <summary>Set once a hot flight was demoted mid-flight on a true MovedOn.</summary>
    public bool FlightHostDemoted;

    /// <summary>The CREATE arrived when the window was already visible (create-visible):
    /// no pre-show dim ever had a chance; kept for native-skip accounting only.</summary>
    public bool VisibleAtCreate;

    /// <summary>Created already minimized and never shown (tray hand-off helpers and
    /// similar plumbing): ignored for dim/animation/dirty accounting.</summary>
    public bool CreatedIconic;


    /// <summary>Pre-show dim chain: pending across retries and backoff gaps.</summary>
    public readonly DimChain DimChain = new();
    public bool PrimeAtCreate;

    /// <summary>TickCount64 of the last time this window was foreground (group candidate).</summary>
    public long LastForegroundMs;

    /// <summary>Landing ownership: generation, copy and release action are addressable so
    /// a new click can reverse the hand-over instead of merely dropping it.</summary>
    public int LandingGen;
    public long LandingStartMs;
    public bool LandingFreezeOk;
    public long LandingFreezeMs;
    public string LandingFreezeHow = "";
    public IntPtr LandingThumb;
    public AnimSpec? LandingSpec;
    public Action? LandingRelease;

    /// <summary>The app itself hid this window (not our minimize). A landing must never
    /// show it back.</summary>
    public bool HiddenByApp;

    // Claim captured when the current gesture/flight started.
    public IntPtr ClaimFgAtStart;
    public long ClaimGestureAtStart;
    public bool ClaimStartedByUser;
    public long ClaimStartMs;
    /// <summary>The anchor this gesture's press may legitimately land on: the taskbar
    /// button rect, desktop item rect, or the launch point (double-click tolerance).
    /// A press inside this anchor is "on target", never "moved on".</summary>
    public DRect ClaimAnchorRect;
    public DPoint ClaimAnchorPoint;
    public long ClaimAnchorTick;
    public long ClaimPressSeq;
    public bool ClaimOnTarget;
}
