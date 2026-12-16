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
    /// click on an actually iconic window, and every click on the foreground window is
    /// ours. A visible but background window is left to the shell so the click activates
    /// it (we must not minimise or animate a window the user is only switching to).
    /// The third parameter is the LIVE iconic state — never the last intended Desired,
    /// which can be out of date when a MINIMIZEEND was lost or the app hid itself.
    ///
    /// Group buttons: only an all-iconic group with a uniquely chosen, still-iconic
    /// candidate is ours; everything else stays native so the shell can show its picker.
    /// </summary>
    public static bool ShouldOwn(bool singleWindow, bool inFlight, bool isIconic,
        bool isForeground, bool groupAllIconic, bool hasGroupCandidate)
        => singleWindow
            ? (inFlight || isIconic || isForeground)
            : (groupAllIconic && hasGroupCandidate);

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
/// The old test compared the time since the last hook press with 80ms AFTER waiting
/// 80ms — by definition the press was always older than 80ms, so every hold longer
/// than ~110ms restarted the hook in the middle of the click (40 re-arms in one
/// session). Liveness is a SEQUENCE question: did the hook observe a press while the
/// physical button sampler saw it held?
/// </summary>
internal sealed class ClickLiveness
{
    public const int HoldMs = 200;

    private bool _wasDown;
    private long _downStartMs;
    private long _downHookSeq;
    private long _idleHookSeq;
    private bool _seenDuringDown;
    private bool _rearmIssued;

    /// <summary>Called every sample (25ms). Returns true when exactly one re-arm is due.</summary>
    public bool Observe(bool down, long nowMs, long hookPressSeq)
    {
        if (!down)
        {
            if (_wasDown)
            {
                // short press that the hook never saw: the sampler DID see the button,
                // so the hook is missing even though the hold was shorter than HoldMs
                var missed = !_seenDuringDown && hookPressSeq == _downHookSeq
                             && nowMs - _downStartMs >= 80;
                _wasDown = false;
                _rearmIssued = false;
                _idleHookSeq = hookPressSeq;
                if (missed) return true;
                return false;
            }
            _idleHookSeq = hookPressSeq;
            return false;
        }

        if (!_wasDown)
        {
            _wasDown = true;
            _downStartMs = nowMs;
            _downHookSeq = hookPressSeq;
            // A hook press arriving between the last idle sample and this first down
            // sample is the hook observing THIS press (the callback runs before the
            // 25ms sampler almost always).
            _seenDuringDown = hookPressSeq != _idleHookSeq;
            _rearmIssued = false;
            return false;
        }

        if (hookPressSeq != _downHookSeq)
        {
            _seenDuringDown = true;
            _downHookSeq = hookPressSeq;
            return false;
        }
        if (_rearmIssued || nowMs - _downStartMs < HoldMs) return false;
        _rearmIssued = true;
        return !_seenDuringDown;
    }

    public void Reset()
    {
        _wasDown = false;
        _seenDuringDown = false;
        _rearmIssued = false;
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

    public static bool Accept(long rowSnapshotAtMs, long currentSnapshotAtMs, long builtAtMs,
        long nowMs, long layoutDirtyAtMs, out string reason)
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
        if (age > StableTtlMs)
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
    long SnapshotAtMs);

/// <summary>
/// One left press on a launch surface, kept as evidence until a window is created.
/// The ring holds the last few presses so a later click (inside an app, or on another
/// surface) can never overwrite the press that actually launched the window.
/// </summary>
internal sealed class LaunchIntent
{
    public required DPoint Point;
    public required long Tick64;
    public required bool OnTaskbar;
    public required long Seq;
    public long LastPressSeq;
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

    public void SetSource(DRect rect, string kind, string name)
    {
        lock (_gate) { _source = rect; _kind = kind; _name = name; }
    }

    public (DRect Rect, string Kind, string Name) Source
    {
        get { lock (_gate) return (_source, _kind, _name); }
    }
}
