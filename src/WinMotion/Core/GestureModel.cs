using System.Drawing;

namespace WinMotion;

/// <summary>Where a window is in the single toggle state machine.</summary>
internal enum TogglePhase : byte
{
    Stable = 0,
    Opening = 1,
    Minimizing = 2,
    Restoring = 3,
    Landing = 4,
    Failed = 5,
}

/// <summary>The user's last intended visibility for a window.</summary>
internal enum DesiredState : byte
{
    Unknown = 0,
    Visible = 1,
    Minimized = 2,
}

/// <summary>Whether a finishing gesture may still act on the foreground for its window.</summary>
internal enum Claim
{
    AlreadyForeground,
    Claimed,
    MovedOn,
    Background,
}

/// <summary>
/// Pure toggle decisions for the taskbar gesture state machine. No window handles are
/// touched here, so the parity and routing contracts are asserted directly in SelfTest.
/// </summary>
internal static class ToggleModel
{
    /// <summary>
    /// Should the low-level hook swallow this taskbar press?
    ///
    /// Single-window buttons: every click while a flight/landing is in progress, every
    /// click on an actually iconic window, every click on the foreground window, and
    /// every click on a VISIBLE background window is ours. The visible-background case
    /// is the controlled activation flight: leaving it to the shell produced a hard cut
    /// ("前台有应用时点 dock 上可见但非前台的窗口没有动画"); swallowing it lets the copy
    /// grow out of the clicked icon and the landing raise + activate the window. A HIDDEN
    /// non-iconic window (the app hid itself) stays native — there is nothing to fly.
    /// The third parameter is the LIVE iconic state — never the last intended Desired,
    /// which can be out of date when a MINIMIZEEND was lost or the app hid itself.
    ///
    /// Group buttons: a unique most-recently-used member candidate is ours even when
    /// some members are visible; the chosen member restores/activates with a flight and
    /// the other members are brought forward with it.
    public static bool ShouldOwn(bool singleWindow, bool inFlight, bool isIconic,
        bool isForeground, bool groupAllIconic, bool hasGroupCandidate,
        bool isVisibleBackground = false)
        => singleWindow
            ? (inFlight || isIconic || isForeground || isVisibleBackground)
            : hasGroupCandidate;

    public static DesiredState Next(DesiredState d)
        => d == DesiredState.Visible ? DesiredState.Minimized : DesiredState.Visible;

    public static TogglePhase PhaseOf(bool animating, bool landing, byte flightKind)
    {
        if (landing && !animating) return TogglePhase.Landing;
        if (!animating) return TogglePhase.Stable;
        return flightKind switch
        {
            1 => TogglePhase.Opening,
            2 => TogglePhase.Minimizing,
            3 => TogglePhase.Restoring,
            _ => TogglePhase.Stable,
        };
    }

    /// <summary>Was a minimize request ours? Requests are monotonic, so the newest one wins.</summary>
    public static bool IsOwnMinimize(long minimizeReq, long restoreReq) => minimizeReq > restoreReq;

    /// <summary>Was a restore request ours? Requests are monotonic, so the newest one wins.</summary>
    public static bool IsOwnRestore(long restoreReq, long minimizeReq) => restoreReq > minimizeReq;
}

/// <summary>
/// "Has the user moved on?" — the only input to every raise / foreground decision.
///
/// The evaluation is FACTS based:
///   · a press after this gesture started, aimed somewhere else → MovedOn;
///   · the foreground became another ordinary application window → MovedOn;
/// everything else is still Claimed. Cursor movement, wheel scrolling and typing
/// (GetLastInputInfo) are deliberately NOT evidence: they fired on every mouse
/// movement during a restore and turned normal restores into "show, don't activate,
/// drop below the foreground".
/// </summary>
internal static class ClaimEvaluator
{
    /// <param name="target">window whose gesture is finishing</param>
    /// <param name="currentFg">live GetForegroundWindow()</param>
    /// <param name="fgAtStart">live foreground captured when the gesture started</param>
    /// <param name="startedByUser">true when a press we observed launched this gesture</param>
    /// <param name="gestureAtStart">press sequence captured at gesture start</param>
    /// <param name="latestGesture">latest press sequence (every press counts)</param>
    /// <param name="latestPressOnTarget">true when the latest press aimed at this window's
    /// own anchor (its taskbar button, desktop item, launch point) or another press</param>
    /// <param name="currentFgIsOtherApp">true when currentFg is an ordinary application
    /// window that is not the target (shell/desktop/overlay/own process are excluded)</param>
    public static Claim Evaluate(IntPtr target, IntPtr currentFg, IntPtr fgAtStart, bool startedByUser,
        long gestureAtStart, long latestGesture, bool latestPressOnTarget, bool currentFgIsOtherApp)
    {
        if (currentFg == target) return Claim.AlreadyForeground;
        if (!startedByUser) return Claim.Background;

        // A press that happened after this gesture started and was aimed somewhere else
        // means the user is looking at something else now.
        if (latestGesture > gestureAtStart && !latestPressOnTarget) return Claim.MovedOn;
        // The foreground moved to another ordinary app after we took off. Shell/desktop
        // transitions and an unknown starting foreground (zero) never count.
        if (fgAtStart != IntPtr.Zero && currentFg != fgAtStart && currentFg != IntPtr.Zero
            && currentFgIsOtherApp)
            return Claim.MovedOn;
        return Claim.Claimed;
    }

    public static bool MayActivate(Claim c) => c is Claim.Claimed or Claim.AlreadyForeground;
    public static bool MayRaise(Claim c) => c is Claim.Claimed or Claim.AlreadyForeground;

    public static string Reason(Claim c) => c switch
    {
        Claim.AlreadyForeground => "alreadyFg",
        Claim.Claimed => "claimed",
        Claim.MovedOn => "movedOn",
        _ => "background",
    };
}

/// <summary>
/// Pure liveness decision for the low-level mouse hook.
///
/// The old check waited 80ms and then asked whether the last hook press was older than
/// 80ms — by construction it always was, so every hold longer than ~110ms re-armed the
/// hook mid-click. Liveness is a SEQUENCE + TICK question evaluated against the physical
/// button samples, and it never swaps hooks while the button is held (a hook that missed
/// the press cannot recover THIS press; swapping mid-hold can lose the release instead).
///
///  · down transition: seen when the hook seq advanced since the last idle sample OR the
///    last hook press tick falls at/after the last idle sample (the callback can run
///    between the sampler's GetAsyncKeyState and its seq read);
///  · while held: seen when seq advances or the hook press tick is at/after downStart-10;
///    NEVER returns true while held;
///  · on release: if the press was never seen and has not been re-armed yet and the hook
///    seq still equals the down seq, return true exactly once to trigger one re-arm.
/// </summary>
internal sealed class ClickLiveness
{
    /// <summary>
    /// The sampler runs every 25ms and GetAsyncKeyState can lag the hook callback for
    /// another sample. A press the hook DID deliver can therefore be observed by an
    /// idle sample after the key already read as "up": that sample records the new
    /// hook sequence, and the following down sample sees the same sequence with an
    /// older hook tick. Measured on 0.9.54: hook press at t=0, idle sample at t=20,
    /// sampler finally sees the button down at t=32, release at t=94 — the old 5ms
    /// margin judged this "hook never saw the press" and re-armed mid-click. The
    /// hook timestamp is only stale evidence, so it gets one sampling window of
    /// slack; a truly missing hook (previous press minutes ago) still fails the test.
    /// </summary>
    private const long HookSeenWindowMs = 75;

    private bool _wasDown;
    private long _downStartMs;
    private long _downHookSeq;
    private long _lastIdleSampleAtMs;
    private long _lastIdleSeq;
    private bool _seenDuringDown;
    private bool _rearmIssued;

    public long HeldMs { get; private set; }
    public long DownHookSeq => _downHookSeq;
    public bool SeenDuringDown => _seenDuringDown;

    public bool Observe(bool down, long nowMs, long hookSeq, long hookPressTickMs = 0)
    {
        if (!down)
        {
            if (_wasDown)
            {
                _wasDown = false;
                HeldMs = Math.Max(0, nowMs - _downStartMs);
                var missed = !_seenDuringDown && !_rearmIssued && hookSeq == _downHookSeq;
                _rearmIssued = true;
                _lastIdleSampleAtMs = nowMs;
                _lastIdleSeq = hookSeq;
                return missed;
            }
            _lastIdleSampleAtMs = nowMs;
            _lastIdleSeq = hookSeq;
            return false;
        }

        if (!_wasDown)
        {
            _wasDown = true;
            _downStartMs = nowMs;
            _downHookSeq = hookSeq;
            _rearmIssued = false;
            var tickSeen = hookPressTickMs > 0
                           && (hookPressTickMs >= _lastIdleSampleAtMs - HookSeenWindowMs
                               || hookPressTickMs >= nowMs - HookSeenWindowMs);
            _seenDuringDown = hookSeq != _lastIdleSeq || tickSeen;
            return false;
        }

        if (hookSeq != _downHookSeq)
        {
            _seenDuringDown = true;
            _downHookSeq = hookSeq;
        }
        else if (!_seenDuringDown && hookPressTickMs > 0 && hookPressTickMs >= _downStartMs - HookSeenWindowMs)
        {
            _seenDuringDown = true;
        }
        HeldMs = Math.Max(0, nowMs - _downStartMs);
        return false;
    }

    public void Reset()
    {
        _wasDown = false;
        _seenDuringDown = false;
        _rearmIssued = false;
        HeldMs = 0;
    }
}

/// <summary>
/// Routing freshness is a generation + dirty watermark question, not an age-only one.
/// A row is valid only when it was built from the CURRENT snapshot, that snapshot is
/// newer than the last layout-changing window event, and it is within the TTL.
/// </summary>
internal static class RouteFreshness
{
    public const long StableTtlMs = 1000;
    public const long CleanMinTtlMs = 3000;

    /// <summary>TTL for a row whose snapshot postdates the last layout change. The rows
    /// used to expire at 1000ms while the snapshot pass itself took 221-318ms every 0.9s
    /// (97% of the log was that pass timing out), so a random dock click had roughly a
    /// one-in-six chance of being handed to the shell as "stale". A clean snapshot is
    /// valid for max(3s, 3 × measured pass).</summary>
    public static long CleanTtl(long measuredPassMs)
        => Math.Max(CleanMinTtlMs, Math.Max(0, measuredPassMs) * 3);

    public static bool Accept(long rowSnapshotAtMs, long currentSnapshotAtMs, long builtAtMs,
        long nowMs, long layoutDirtyAtMs, out string reason, long cleanTtlMs = CleanMinTtlMs)
    {
        if (rowSnapshotAtMs == 0 || rowSnapshotAtMs != currentSnapshotAtMs)
        {
            reason = "generation";
            return false;
        }
        if (layoutDirtyAtMs > rowSnapshotAtMs)
        {
            reason = "dirty";
            return false;
        }
        var age = nowMs - Math.Min(rowSnapshotAtMs, builtAtMs);
        if (age > Math.Max(StableTtlMs, cleanTtlMs))
        {
            reason = "age";
            return false;
        }
        reason = "ok";
        return true;
    }
}

/// <summary>
/// The pre-show dim is a CHAIN: a refused write keeps retrying across backoff gaps,
/// and the whole chain — not just the moments a lane job is executing — must be
/// visible as "pending" to the SHOW handler and the watchdog.
/// </summary>
internal enum DimChainState : byte
{
    None = 0,
    Pending = 1,
    Retrying = 2,
    Landed = 3,
    Refused = 4,
    VisibleDuringWrite = 5,
}

internal sealed class DimChain
{
    private readonly object _gate = new();
    public DimChainState State { get; private set; } = DimChainState.None;
    public int Attempts { get; private set; }
    public long Deadline { get; private set; }
    public string LastReason { get; private set; } = "";

    public bool IsActive
    {
        get { lock (_gate) return State is DimChainState.Pending or DimChainState.Retrying; }
    }

    public bool Begin(long deadlineMs)
    {
        lock (_gate)
        {
            if (State is DimChainState.Pending or DimChainState.Retrying) return false;
            State = DimChainState.Pending;
            Attempts = 1;
            Deadline = deadlineMs;
            LastReason = "";
            return true;
        }
    }

    public bool Retry(string reason, long nowMs, int maxAttempts)
    {
        lock (_gate)
        {
            if (State is not (DimChainState.Pending or DimChainState.Retrying)) return false;
            LastReason = reason;
            if (Attempts >= maxAttempts || nowMs > Deadline)
            {
                State = DimChainState.Refused;
                return false;
            }
            Attempts++;
            State = DimChainState.Retrying;
            return true;
        }
    }

    /// <summary>Terminates the chain. Returns true only for the call that ended it.</summary>
    public bool Complete(DimChainState terminal, string reason = "")
    {
        lock (_gate)
        {
            if (State is not (DimChainState.Pending or DimChainState.Retrying)) return false;
            State = terminal;
            if (reason.Length > 0) LastReason = reason;
            return true;
        }
    }
}

/// <summary>
/// One immutable routing row, published by the watcher and read by the hook thread.
/// The hook never reads WindowRecord: it only looks up Rect and takes Own (plus Hwnd).
/// SnapshotAtMs ties the row to the taskbar snapshot generation it was built from.
/// </summary>
internal readonly record struct RouteRow(
    DRect Rect, string Name, IntPtr Hwnd, bool Own, bool Group, long Epoch, long BuiltAtMs,
    long SnapshotAtMs,
    /// <summary>True for a paired single-window button whose window the app HID (not
    /// iconic, not visible): a click makes Explorer SHOW it again — a launch surface that
    /// can be pre-covered. Precomputed on the watcher so the hook reads pure memory.</summary>
    bool Hidden = false,
    /// <summary>Number of running windows the shell advertised for this button. Any
    /// count &gt;= 1 is a toggle, never a launch, so it must never get a pre-cover.</summary>
    int WindowCount = 0,
    /// <summary>Members of a grouped button ("N 个运行窗口"), so a start gesture can bring
    /// the rest of the group forward with the chosen most-recently-used member.</summary>
    IntPtr[]? GroupMembers = null);

/// <summary>What kind of surface the press that started this launch landed on.
/// Only a desktop item confirmed by the native ListView hit-test (or a validated
/// Start-menu item) may ever drive a launch intent, ghost or existing-window
/// activation. Anything else — task view, Alt+Tab, tray overflow, jump lists,
/// notifications — must stay Unknown and never become a launch source.</summary>
internal enum LaunchSurface : byte
{
    Unknown = 0,
    DesktopItem = 1,
    StartItem = 2,
    /// <summary>A taskbar button whose rectangle and name were measured at press time.
    /// It is a launch source like a desktop item: clicking an unpaired pinned button
    /// launches an app, and clicking a paired button whose window the app hid shows that
    /// window again — both can be pre-covered before the window appears.</summary>
    TaskbarButton = 3,
}

/// <summary>
/// One left press on a launch surface, kept as evidence until a window is created.
/// The ring holds the last few presses so a later click (inside an app, or on another
/// surface) can never overwrite the press that actually launched the window.
/// </summary>
internal sealed class LaunchIntent
{
    public required DPoint Point;
    /// <summary>First press tick. Never overwritten by the second press of a double-click;
    /// the snapshot's own StartedAtMs is used for snapshot age.</summary>
    public required long Tick64;
    public required bool OnTaskbar;
    public required long Seq;
    public long LastPressSeq;
    public long LastPressTick64;
    /// <summary>Tick of the second press of a double-click that requested the pre-cover.</summary>
    public long PreCoverTick64;
    /// <summary>Most recent press tick (second press when merged).</summary>
    public long PressTick => LastPressTick64 > 0 ? LastPressTick64 : Tick64;
    public IntPtr RouteHwnd;
    public DRect RouteRect;
    public string RouteName = "";
    public IntPtr DesktopListView;
    public IntPtr ForegroundAtPress;
    public string PressKind = "press";       // taskbar | desktop | shell | press
    public long SnapshotAtMs;

    private readonly object _gate = new();
    private DRect _source;
    private string _kind = "press";
    private string _name = "";
    private ScreenSnapshot? _snapshot;
    private int _snapshotPending;
    private int _consumed;
    private int _surfaceKind;
    private IntPtr _assigned;
    private int _preCoverState;
    private long _preCoverAtMs;
    private IntPtr _preCoverKey;
    private Bitmap? _leadIcon;

    public const int PreCoverNone = 0;
    public const int PreCoverInstalling = 1;
    public const int PreCoverInstalled = 2;
    public const int PreCoverDead = 3;

    /// <summary>True for a press on the desktop that has been CONFIRMED to be on a real
    /// desktop item. A press on the bare desktop, or on any shell surface, stays false.</summary>
    public bool OnDesktop => SurfaceKind == LaunchSurface.DesktopItem;

    /// <summary>True when the press was CONFIRMED on a launch surface: a real desktop
    /// item, or a measured taskbar button being launched / shown. Shell surfaces, task
    /// view, Alt-Tab, tray overflow and unconfirmed desktop presses stay false.</summary>
    public bool IsLaunchSurface => SurfaceKind is LaunchSurface.DesktopItem
        or LaunchSurface.TaskbarButton or LaunchSurface.StartItem;

    private int _probePending;
    /// <summary>True while the async native/MSAA desktop item probe for a desktop
    /// press has not answered yet. A cover may be installed provisionally during this
    /// window (the press already landed on the desktop), but no ghost may fly until
    /// the probe CONFIRMS a real item and its name matches.</summary>
    public bool ProbePending => Volatile.Read(ref _probePending) != 0;
    public void MarkProbePending() => Interlocked.Exchange(ref _probePending, 1);

    /// <summary>A desktop press whose async probe has not settled: installable cover,
    /// not yet a launch surface for ghost/activation decisions.</summary>
    public bool IsPendingDesktop => PressKind == "desktop"
        && SurfaceKind == LaunchSurface.Unknown && ProbePending;

    /// <summary>Lifetime of this intent's pre-press cover, from the press that requested
    /// it. 2.5s for cold starts (taskbar launch at release + slow app start); 600ms for
    /// "show a hidden window" (Explorer shows it immediately on release).</summary>
    public int PreCoverTtlMs { get; private set; } = 4000;

    public LaunchSurface SurfaceKind => (LaunchSurface)Volatile.Read(ref _surfaceKind);
    public int PreCoverState => Volatile.Read(ref _preCoverState);
    public IntPtr PreCoverKey => Volatile.Read(ref _preCoverKey);
    public long PreCoverAtMs => Volatile.Read(ref _preCoverAtMs);
    /// <summary>The window that has claimed this intent. One intent, one owner.</summary>
    public IntPtr AssignedHwnd => Volatile.Read(ref _assigned);

    /// <summary>Atomically claims the intent for one window. A second window can never
    /// bind the same press; the first owner keeps it even when its flight loses a consume
    /// race (so the losing caller cannot silently strip the winner's claim).</summary>
    public bool TryAssign(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        var prev = Interlocked.CompareExchange(ref _assigned, hwnd, IntPtr.Zero);
        return prev == IntPtr.Zero || prev == hwnd;
    }

    /// <summary>Hands ownership from <paramref name="from"/> to <paramref name="to"/>.
    /// Used when the provisional owner was a helper/startup window that never became
    /// visible and a better candidate (visible / titled / prime) has appeared.</summary>
    public bool TryReassign(IntPtr from, IntPtr to)
    {
        if (from == IntPtr.Zero || to == IntPtr.Zero) return false;
        if (Interlocked.CompareExchange(ref _assigned, to, from) == from) return true;
        return Volatile.Read(ref _assigned) == to;
    }

    /// <summary>Releases ownership held by a window that turned out not to be the
    /// launch target (name mismatch). Returns true when the assignment was cleared.</summary>
    public bool TryReleaseAssign(IntPtr hwnd)
        => hwnd != IntPtr.Zero && Interlocked.CompareExchange(ref _assigned, IntPtr.Zero, hwnd) == hwnd;

    /// <summary>First press only: asks to install the pre-press cover before the window
    /// can appear. Returns false if a cover was already requested/installed/dead.</summary>
    public bool TryBeginPreCover(long nowMs, int ttlMs = 4000)
    {
        // Publish timestamp and TTL BEFORE the state becomes Installing, under the
        // intent's gate: a snapshot completion observing PreCoverInstalling can then
        // never read a zero tick/TTL (the old CAS-then-write raced it into
        // "expired-before-install"), and a losing second request cannot clobber the
        // fields of the request that won.
        lock (_gate)
        {
            if (Volatile.Read(ref _preCoverState) != PreCoverNone) return false;
            PreCoverTick64 = nowMs;
            PreCoverTtlMs = Math.Clamp(ttlMs, 200, 10_000);
            Volatile.Write(ref _preCoverState, PreCoverInstalling);
            return true;
        }
    }

    /// <summary>Marks the cover installed on the given overlay slot key. Returns false when
    /// the intent died while the snapshot was being taken — caller must clear the cover.</summary>
    public bool MarkPreCoverInstalled(IntPtr key)
    {
        Volatile.Write(ref _preCoverKey, key);
        Volatile.Write(ref _preCoverAtMs, Environment.TickCount64);
        return Interlocked.CompareExchange(ref _preCoverState, PreCoverInstalled, PreCoverInstalling)
               == PreCoverInstalling;
    }

    public void KillPreCover() => Interlocked.Exchange(ref _preCoverState, PreCoverDead);

    /// <summary>Icon bitmap cropped from the pre-press snapshot for the icon-lead layer
    /// (the real desktop icon growing into the window). Owned by the intent until the
    /// ghost takes it or the pre-cover is abandoned.</summary>
    public bool HasLeadIcon => Volatile.Read(ref _leadIcon) != null;
    /// <summary>Square side (px) of the real shell icon when one was fetched; 0 when
    /// only the snapshot crop / estimate exists. Used as the measured icon seed.</summary>
    public int LeadIconSide { get; private set; }

    public void SetLeadIcon(Bitmap? bmp)
    {
        var old = Interlocked.Exchange(ref _leadIcon, bmp);
        if (bmp != null) LeadIconSide = Math.Max(bmp.Width, bmp.Height);
        old?.Dispose();
    }

    public Bitmap? TakeLeadIcon() => Interlocked.Exchange(ref _leadIcon, null);

    public void DropLeadIcon() => TakeLeadIcon()?.Dispose();

    /// <summary>The pre-press screen snapshot, once the background capture has finished.
    /// Null while pending or when capture failed; callers must fall back to the normal
    /// dim/native path rather than inventing a cover.</summary>
    public ScreenSnapshot? Snapshot => Volatile.Read(ref _snapshot);
    public bool SnapshotPending => Volatile.Read(ref _snapshotPending) != 0;
    public bool IsConsumed => Volatile.Read(ref _consumed) != 0;
    public long ConsumedAtMs;

    public void MarkSnapshotPending() => Interlocked.Exchange(ref _snapshotPending, 1);

    public void CompleteSnapshot(ScreenSnapshot? snap)
    {
        var old = Interlocked.Exchange(ref _snapshot, snap);
        Interlocked.Exchange(ref _snapshotPending, 0);
        if (old != null && !ReferenceEquals(old, snap)) old.Dispose();
        if (IsConsumed) DropSnapshot();
    }

    /// <summary>Takes ownership of the snapshot, clearing the slot. Caller disposes it.</summary>
    public ScreenSnapshot? TakeSnapshot()
    {
        Interlocked.Exchange(ref _snapshotPending, 0);
        return Interlocked.Exchange(ref _snapshot, null);
    }

    public void DropSnapshot()
    {
        var s = Interlocked.Exchange(ref _snapshot, null);
        if (s != null) { try { s.Dispose(); } catch { } }
    }

    /// <summary>Exactly one window/activation may consume a launch intent. BindLaunch
    /// still attaches it to records for claim/anchor purposes; the flight takes ownership
    /// here so a helper window or a second activation cannot replay the same press.</summary>
    public bool TryConsume()
    {
        if (Interlocked.CompareExchange(ref _consumed, 1, 0) != 0) return false;
        ConsumedAtMs = Environment.TickCount64;
        return true;
    }

    public void SetSource(DRect rect, string kind, string name)
    {
        lock (_gate) { _source = rect; _kind = kind; _name = name; }
    }

    /// <summary>Native ListView hit-test confirmed a real desktop item at this rect.</summary>
    public void MarkDesktopItem(DRect rect, string name)
    {
        SetSource(rect, "desktop-item", name ?? "");
        Interlocked.Exchange(ref _surfaceKind, (int)LaunchSurface.DesktopItem);
        Interlocked.Exchange(ref _probePending, 0);
    }

    /// <summary>A taskbar button measured at press time (rect + label from the routing
    /// snapshot) is a launch surface: pinned button launch, or showing a hidden window.</summary>
    public void MarkTaskbarButton(DRect rect, string name)
    {
        SetSource(rect, "taskbar-button", name ?? "");
        Interlocked.Exchange(ref _surfaceKind, (int)LaunchSurface.TaskbarButton);
    }

    /// <summary>Probe refused: the press was on the desktop background or shell chrome,
    /// not an item. It must never be used for a ghost, anchor rectangle or activation.</summary>
    public void MarkEstimated()
    {
        SetSource(default, "desktop-estimated", "");
        Interlocked.Exchange(ref _surfaceKind, (int)LaunchSurface.Unknown);
        Interlocked.Exchange(ref _probePending, 0);
    }

    public (DRect Rect, string Kind, string Name) Source
    {
        get { lock (_gate) return (_source, _kind, _name); }
    }
}

/// <summary>
/// Pure launch-ghost policy shared by the orchestrator and SelfTest. Every rule here is
/// an invariant the field review asked for:
///   · a ghost may start ONLY on a pre-cover installed BEFORE the window was visible;
///   · an existing-window activation requires a confirmed desktop item, a non-empty
///     matched name, the newest press, no other owner, and no recent landing on the
///     target window (no anonymous fallback);
///   · another top-level window of the same process is a different app — only windows
///     the target actually owns are "the same app".
/// </summary>
internal static class LaunchRules
{
    public const long RecentPresentedGuardMs = 1500;

    public static bool ActivationIntentAllowed(LaunchSurface surface, bool consumed,
        long lastPressSeq, long latestPressSeq, long pressTick, long nowMs, long maxAgeMs,
        string? itemName, bool nameMatches, IntPtr assigned, IntPtr hwnd, bool causal = false)
    {
        // A confirmed desktop item or a measured taskbar button; shell/unknown never.
        if (surface is not (LaunchSurface.DesktopItem or LaunchSurface.TaskbarButton
            or LaunchSurface.StartItem)) return false;
        if (consumed) return false;
        if (assigned != IntPtr.Zero && assigned != hwnd) return false;
        if (string.IsNullOrWhiteSpace(itemName)) return false;
        if (!nameMatches && !causal) return false;
        if (lastPressSeq != latestPressSeq) return false;
        var age = nowMs - pressTick;
        return age >= 0 && age <= maxAgeMs;
    }

    /// <summary>A pre-press cover for a NEW window: it must exist before the window was
    /// first seen. coverAt &gt; firstVisibleAt is the "late cover" rewind and must be 0.</summary>
    public static bool CoverPrecedesFirstShow(long coverAtMs, long firstVisibleAtMs)
        => coverAtMs > 0 && (firstVisibleAtMs == 0 || coverAtMs <= firstVisibleAtMs);

    /// <summary>A pre-press cover for an EXISTING window being activated/restored/shown:
    /// the window's first-ever visible moment is long past, so the comparison is against
    /// the activation EVENT time (foreground / minimize-end / show), not FirstVisibleAtMs
    /// — comparing with the latter refused every existing-window ghost unconditionally.</summary>
    public static bool CoverPrecedesActivation(long coverAtMs, long activationAtMs)
        => coverAtMs > 0 && activationAtMs > 0 && coverAtMs <= activationAtMs;

    public static bool RecentPresentedRejectsGhost(long lastPresentedAtMs, long nowMs)
        => lastPresentedAtMs > 0 && nowMs - lastPresentedAtMs < RecentPresentedGuardMs;

    /// <summary>Same-process is NOT same-app: Chrome/Edge/Notepad open many top-level
    /// windows in one process, and another one of them is exactly what the user switched
    /// to. Only ownership of the target (dialogs) or a shell/helper window changes it.</summary>
    public static bool IsOtherAppWindow(bool ownedByTarget, bool shellOrHelper)
        => !ownedByTarget && !shellOrHelper;
}
