namespace WinMotion;

/// <summary>
/// Low-level mouse hook (WH_MOUSE_LL) that remembers where the user last clicked —
/// the "从哪来" origin for the open animation.
///
/// An LL hook's callbacks are delivered through the installing thread's message pump,
/// and Windows serialises ALL mouse input behind them: if that thread stalls, the
/// whole system's cursor and clicks stall with it. That is why the hook lives on its
/// own dedicated thread whose entire life is InstallHook → GetMessage loop → unhook —
/// it executes nothing else, so nothing we do can ever wedge the user's mouse. (It
/// used to run on the watcher thread, where a single stuck cross-process call froze
/// the pointer system-wide.)
/// </summary>
internal sealed class ClickTracker : IDisposable
{
    private const int RecentWindowMs = 1500;
    private const uint WM_QUIT = 0x0012;

    private IntPtr _hook;
    private NativeMethods.LowLevelMouseProc? _proc; // GC root
    private NativeMethods.POINT _lastClick;
    private int _lastClickTick = Environment.TickCount - 60_000;
    private readonly object _gate = new();
    private Thread? _thread;
    private volatile int _threadId;
    private volatile bool _disposed;

    /// <summary>
    /// Raised on the hook thread the instant a LEFT press begins. Returning <c>true</c>
    /// means "this gesture is mine": the press is SWALLOWED and the matching release will
    /// be swallowed too, so Explorer never sees any part of it.
    ///
    /// THE INVARIANT THIS EXISTS FOR
    /// -----------------------------
    /// Explorer must receive a COMPLETE gesture or NONE AT ALL. An earlier revision let
    /// the press through and swallowed only the release — which left the shell holding a
    /// press that never ended: the taskbar button stayed captured, the icon followed the
    /// cursor after the user had let go, and the only way out was another click. Measured
    /// by the user as "I already released but it still thinks I am holding".
    ///
    /// So: own it completely (swallow both), or not at all (pass both).
    ///
    /// The cost of owning it is that the button does not show its own pressed state —
    /// acceptable, because a gesture we own is one we are about to animate ourselves.
    /// </summary>
    public event Func<DPoint, bool>? PressStarted;

    /// <summary>
    /// Raised on the hook thread when the release of a press we OWNED arrives. The release
    /// is always swallowed (Explorer never saw the press, so it must not see the release
    /// either) and this is the one and only point at which WinMotion performs the gesture.
    /// </summary>
    public event Action<DPoint>? PressReleased;

    /// <summary>
    /// Raised on the hook thread when an OWNED press turns out to be a DRAG. The whole
    /// gesture is handed to Explorer at that moment — see <see cref="HandOffToShell"/> —
    /// and every event after it flows through untouched.
    /// </summary>
    public event Action? PressHandedOff;

    /// <summary>
    /// Raised on the hook thread when the pointer moved (throttled to ~2px / one frame).
    /// It exists so the animator can have its copy standing behind a window BEFORE the
    /// user can press anything.
    /// </summary>
    public event Action<DPoint>? MouseMove;

    // Hook-thread only. `_pressOwned` = we swallowed the press and owe the user a gesture;
    // `_pressDragged` = we gave that gesture to Explorer instead. Exactly one of them is
    // true at a time, and both are false between gestures.
    private int _pressX, _pressY;
    private bool _pressOwned;
    private bool _pressDragged;
    /// <summary>Consecutive move samples beyond the drag threshold; see the drag test.</summary>
    private int _dragStrikes;
    private static int DragThresholdX => Math.Max(4, NativeMethods.GetSystemMetrics(NativeMethods.SM_CXDRAG));
    private static int DragThresholdY => Math.Max(4, NativeMethods.GetSystemMetrics(NativeMethods.SM_CYDRAG));

    private NativeMethods.POINT _lastMovePt = new() { X = int.MinValue, Y = int.MinValue };
    private int _lastMoveTick = Environment.TickCount - 100;

    /// <summary>When the press we currently own went down. See <see cref="PressMaxHoldMs"/>.</summary>
    private int _pressDownTick;

    /// <summary>
    /// Last time ANY hook event arrived. Windows removes a low-level hook whose callback
    /// overruns <c>LowLevelHooksTimeout</c> (300ms by default) — silently: no error, no
    /// notification, and from every other vantage point it looks exactly like "the user
    /// stopped clicking". This timestamp plus a cursor probe is the only way to tell the
    /// difference; see <see cref="VerifyAlive"/>.
    /// </summary>
    private int _lastEventTick = Environment.TickCount;

    private NativeMethods.POINT _probePos;
    private int _deadStrikes;

    /// <summary>A gesture older than this is not a gesture any more.</summary>
    ///
    /// The owned flag is cleared by the release, and the release can be LOST: UAC's secure
    /// desktop, Ctrl+Alt+Del, a session switch, a screenshot tool grabbing capture, a
    /// remote-control client. When that happened the flag stayed true for the rest of the
    /// session, so the NEXT release — one whose press we never saw — was swallowed as
    /// "ours" and fired a phantom restore. Measured by the user as "点一下没反应".
    private const int PressMaxHoldMs = 3000;

    /// <summary>Silence longer than this, while the cursor demonstrably moved, means the
    /// OS dropped the hook (see <see cref="_lastEventTick"/>).</summary>
    private const int HookSilenceMs = 1500;
    /// <summary>Bumped on every hook-thread start; a dying thread may only clear the
    /// SHARED state (_proc GC root, _threadId) if no replacement generation started.
    /// A guardian RestartHook races this exit — nulling _proc after the new thread
    /// published its own root frees the LIVE hook's delegate and the next mouse
    /// click anywhere on the system calls freed memory: uncatchable process death.</summary>
    private long _generation;

    public void Start()
    {
        lock (_gate)
        {
            if (_thread is { IsAlive: true } || _disposed) return;
            _thread = new Thread(HookThread)
            {
                IsBackground = true,
                Name = "WinMotion-ClickHook",
            };
            _thread.Start();
        }
    }

    private void HookThread()
    {
        var myGen = Interlocked.Increment(ref _generation);
        _threadId = NativeMethods.GetCurrentThreadId();
        _proc = Proc;
        var hook = NativeMethods.SetWindowsHookExW(NativeMethods.WH_MOUSE_LL, _proc, IntPtr.Zero, 0);
        lock (_gate) _hook = hook;
        Log.Debug($"click tracker hook: {hook != IntPtr.Zero}");

        int r;
        while ((r = NativeMethods.GetMessageW(out var msg, IntPtr.Zero, 0, 0)) > 0)
        {
            NativeMethods.TranslateMessage(ref msg);
            NativeMethods.DispatchMessageW(ref msg);
        }
        if (r < 0)
        {
            // a hard pump failure used to end click tracking forever in silence —
            // origins would stop resolving and animations would fall back to the
            // configured default. Log it loudly and bring the hook back once.
            Log.Error($"click tracker pump failed (err={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}) — restarting");
        }

        // Unhook OUR OWN install, never whatever the shared field holds now: after a
        // guardian restart this dying thread's cleanup can run after the replacement
        // hook thread published ITS handle — unhooking the field would silently kill
        // the new hook and click tracking would be dead for the rest of the session.
        if (hook != IntPtr.Zero)
        {
            _ = NativeMethods.UnhookWindowsHookEx(hook);
            lock (_gate) { if (_hook == hook) _hook = IntPtr.Zero; }
        }
        // shared state only while WE are still the current generation — a replacement
        // thread owns _proc/_threadId now, and they are its GC root and its quit address
        if (Interlocked.Read(ref _generation) == myGen)
        {
            _proc = null;
            _threadId = 0;
        }

        if (r < 0 && !_disposed)
        {
            System.Threading.Thread.Sleep(5000); // do not tight-loop on a persistent failure
            lock (_gate)
            {
                _thread = null;
            }
            Start();
        }
    }

    public void Stop()
    {
        var id = _threadId;
        if (id != 0) NativeMethods.PostThreadMessageW(id, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread?.Join(500);
    }

    /// <summary>
    /// Guardian emergency path: remove the hook from ANY thread without touching the
    /// pump. UnhookWindowsHookEx is thread-agnostic; taking the mouse offline beats
    /// leaving the system's input tied to a thread we believe is wedged.
    /// </summary>
    public void EmergencyUnhook()
    {
        var hook = _hook;
        _hook = IntPtr.Zero;
        if (hook != IntPtr.Zero) _ = NativeMethods.UnhookWindowsHookEx(hook);
    }

    /// <summary>Guardian recovery path: re-arm the hook on a fresh pump thread.</summary>
    public void RestartHook()
    {
        EmergencyUnhook();
        // let the old pump drain away instead of parking it in GetMessage forever —
        // one leaked parked thread per guardian episode otherwise
        var oldId = _threadId;
        if (oldId != 0) NativeMethods.PostThreadMessageW(oldId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        lock (_gate)
        {
            _thread = null;
        }
        Start();
    }

    /// <summary>
    /// Is the hook still watching? Called from the watcher's 1s housekeeping.
    ///
    /// A dropped low-level hook is INVISIBLE: the OS does not report it, our pump thread
    /// keeps running (so the guardian's heartbeat never stalls), and every symptom looks
    /// like "the user did not click" — no origin, no minimize, no restore, forever. Before
    /// this, the only cure was restarting the application.
    ///
    /// The evidence used here is: the CURSOR MOVED, a REAL input event happened at the
    /// same time, and yet no hook event arrived. The third condition is what makes it
    /// evidence — cursor position alone proves nothing, because SetCursorPos moves the
    /// pointer without queueing any input (and therefore without generating a hook event,
    /// which is precisely what we are testing for). GetLastInputInfo supplies the missing
    /// half: it is stamped only by input that actually reached the session.
    /// (Deliberately not a synthetic-injection probe: a 1px jiggle would be visible, and a
    /// zero-delta move is coalesced away by the input stack.)
    ///
    /// Two consecutive strikes are required, so a single odd sample — a probe landing in
    /// the same millisecond as the movement, a hook briefly starved by a busy queue —
    /// cannot restart a perfectly healthy hook.
    /// </summary>
    public bool VerifyAlive()
    {
        if (_disposed) return true;
        if (!NativeMethods.GetCursorPos(out var p)) return true;
        var moved = p.X != _probePos.X || p.Y != _probePos.Y;
        _probePos = p;
        if (!moved) { _deadStrikes = 0; return true; }
        if (Environment.TickCount - System.Threading.Volatile.Read(ref _lastEventTick) <= HookSilenceMs)
        {
            _deadStrikes = 0;
            return true;
        }
        // The pointer moved AND the hook has been silent — but that is not yet evidence.
        // SetCursorPos (automation, remote-control clients, our own ClickProbe, a window
        // manager restoring a layout) moves the pointer WITHOUT putting anything on the
        // input queue, so it produces no hook event by construction. Keying on cursor
        // movement alone therefore restarts a perfectly healthy hook: measured as three
        // false re-arms inside 6.5s of a scripted 26px move, each one writing ERR and
        // (worse) leaving a ~1s window in which presses are not seen at all.
        //
        // GetLastInputInfo is the discriminator: it is stamped only by a real input
        // event reaching the session. If nothing real arrived within the silence window,
        // the movement was programmatic and says nothing about the hook.
        var li = new NativeMethods.LASTINPUTINFO
        {
            cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.LASTINPUTINFO>(),
        };
        if (!NativeMethods.GetLastInputInfo(ref li)) { _deadStrikes = 0; return true; }
        // dwTime is a 32-bit tick count, the same domain as Environment.TickCount: the
        // unchecked subtraction is wrap-safe across the 24.9-day rollover.
        var lastInputAge = unchecked((uint)(Environment.TickCount - (int)li.dwTime));
        if (lastInputAge > HookSilenceMs) { _deadStrikes = 0; return true; }
        if (++_deadStrikes < 2) return true;
        _deadStrikes = 0;
        Log.Info($"click tracker: real input {lastInputAge}ms ago and the cursor moved, but no hook event for "
                 + $"{Environment.TickCount - System.Threading.Volatile.Read(ref _lastEventTick)}ms "
                 + "— the OS dropped the hook, re-arming it");
        // grace for the replacement: without it a hook that cannot be installed at all
        // (a locked-down session) would be torn down and rebuilt every other second
        System.Threading.Volatile.Write(ref _lastEventTick, Environment.TickCount);
        try { RestartHook(); }
        catch (Exception ex) { Log.Error($"click tracker: re-arm failed: {ex.Message}"); }
        return false;
    }

    /// <summary>
    /// Gives a press we had swallowed to Explorer, as a COMPLETE gesture that starts now.
    ///
    /// The press itself cannot be replayed at its original position: the cursor has since
    /// moved, and a down at a stale coordinate would grab the icon from the wrong place
    /// (or from whatever is under that coordinate now). Injecting it at the CURRENT point
    /// is what the shell would have seen had it been allowed to watch: pointer down here,
    /// then the real moves, then the real release. That is a whole gesture, so the drag
    /// works and nothing is left captured.
    ///
    /// The injected event carries <see cref="NativeMethods.ReplayMarker"/> so this hook
    /// ignores it — otherwise the hand-off would re-enter the handler that just decided to
    /// let go, and the icon would be swallowed again on every attempt.
    /// </summary>
    private void HandOffToShell(NativeMethods.POINT at)
    {
        try
        {
            NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_LEFTDOWN, 0, 0, 0,
                (UIntPtr)(ulong)NativeMethods.ReplayMarker.ToInt64());
        }
        catch (Exception ex)
        {
            // no synthetic press ⇒ the shell cannot start a drag. Swallow nothing further:
            // the release will pass through as a lone up, which every UI ignores, so the
            // worst case is "this drag did nothing" — never a stuck button.
            Log.Debug($"drag hand-off failed: {ex.Message}");
        }
        Log.Debug($"press: hand-off to the shell at ({at.X},{at.Y}) — Explorer owns the drag");
        var off = PressHandedOff;
        if (off != null)
        {
            try { off(); }
            catch (Exception ex) { Log.Debug($"hand-off notify failed: {ex.Message}"); }
        }
    }

    private IntPtr Proc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        // Liveness evidence, before anything can early-return: every event the hook sees
        // is a heartbeat, and the absence of them is what VerifyAlive looks for.
        System.Threading.Volatile.Write(ref _lastEventTick, Environment.TickCount);
        if (nCode >= 0)
        {
            var msg = wParam.ToInt64();
            if (msg == NativeMethods.WM_MOUSEMOVE)
            {
                var mv = System.Runtime.InteropServices.Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                // The shell's own threshold, not a hard-coded pixel count: a press that
                // would move a taskbar icon is a drag, and both sides must agree on that.
                if (_pressOwned && !_pressDragged
                    && (Math.Abs(mv.pt.X - _pressX) > DragThresholdX
                        || Math.Abs(mv.pt.Y - _pressY) > DragThresholdY))
                {
                    // Two consecutive samples, not one. A single move event past the
                    // threshold is not a drag: the input queue can deliver a stale move
                    // between our press and the release (measured: an injected click
                    // arriving 5-6px "off" its own press point), and a hand resting on a
                    // button jitters by a few pixels. Treating that as a drag hands the
                    // gesture to Explorer, which then does nothing at all — measured by the
                    // user as "点了没反应，也没动画". A real drag is still handed over one
                    // frame later, which is invisible to Explorer (it has seen nothing yet).
                    if (++_dragStrikes >= 2)
                    {
                        _pressDragged = true;
                        _pressOwned = false;
                        HandOffToShell(mv.pt);
                    }
                }
                else if (!_pressDragged)
                {
                    // back inside the threshold: a jitter, not a drag
                    _dragStrikes = 0;
                }
                var dx = mv.pt.X - _lastMovePt.X;
                var dy = mv.pt.Y - _lastMovePt.Y;
                var nowTick = Environment.TickCount;
                if ((dx * dx + dy * dy >= 4 || nowTick - _lastMoveTick >= 40) && nowTick - _lastMoveTick >= 12)
                {
                    _lastMovePt = mv.pt;
                    _lastMoveTick = nowTick;
                    var mh = MouseMove;
                    if (mh != null)
                    {
                        try { mh(new DPoint(mv.pt.X, mv.pt.Y)); }
                        catch (Exception ex) { Log.Debug($"mouse pre-park failed: {ex.Message}"); }
                    }
                }
                return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
            }
            if (msg == NativeMethods.WM_LBUTTONUP)
            {
                if (!_pressOwned)
                {
                    // not our gesture: after a hand-off this is the synthetic press's
                    // release, otherwise a normal click that was never ours
                    _pressDragged = false;
                    return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
                }
                if (Environment.TickCount - _pressDownTick > PressMaxHoldMs)
                {
                    // The release we owed never arrived, so this up belongs to a DIFFERENT
                    // gesture — one whose press we never saw. Swallowing it would leave
                    // Explorer holding half a gesture and fire an animation for a click
                    // that was not ours. Let it through and forget the debt.
                    _pressOwned = false;
                    _pressDragged = false;
                    Log.Debug($"hook: release {Environment.TickCount - _pressDownTick}ms after our press "
                              + "— that gesture is over, passing this one through");
                    return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
                }
                _pressOwned = false;
                var up = System.Runtime.InteropServices.Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                var handler = PressReleased;
                if (handler != null)
                {
                    try { handler(new DPoint(up.pt.X, up.pt.Y)); }
                    catch (Exception ex) { Log.Debug($"press release handler failed: {ex.Message}"); }
                }
                // ALWAYS swallowed: Explorer never saw the press, so a release reaching it
                // would be half a gesture — and half a gesture is a stuck button.
                return new IntPtr(1);
            }
            if (msg is NativeMethods.WM_RBUTTONUP or NativeMethods.WM_MBUTTONUP
                    or NativeMethods.WM_XBUTTONUP)
            {
                return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
            }
            if (msg is NativeMethods.WM_LBUTTONDOWN or NativeMethods.WM_RBUTTONDOWN
                    or NativeMethods.WM_MBUTTONDOWN or NativeMethods.WM_XBUTTONDOWN
                    or NativeMethods.WM_NCLBUTTONDOWN or NativeMethods.WM_NCRBUTTONDOWN
                    or NativeMethods.WM_NCXBUTTONDOWN)
            {
                var info = System.Runtime.InteropServices.Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                lock (_gate)
                {
                    _lastClick = info.pt;
                    _lastClickTick = Environment.TickCount;
                }
                // outside the lock (a handler that touches the tracker must not deadlock)
                // and wrapped: the hook is the one place where an exception would take
                // the system's mouse down with it
                // Only the LEFT button reaches the handler. Its return value means
                // "swallow this click", and the tracker can only honour that for the left
                // button — so a right-click that returned true used to start a restore
                // flight while the click itself went through: the jump list opened AND the
                // window was forced on at landing. A left-only contract is honest; a
                // half-honoured one is a bug.
                // PROBE: proves the hook is still installed. Windows silently removes a
                // low-level hook whose callback overruns LowLevelHooksTimeout (300ms), and
                // a removed hook looks exactly like "the user did not click" from every
                // other vantage point. One line per physical press, nothing per-frame.
                if (msg == NativeMethods.WM_LBUTTONDOWN)
                {
                    _pressDragged = false;
                    _dragStrikes = 0;
                    _pressOwned = false;
                    // ONLY our own injected events are ignored. Not "injected" — that flag
                    // is set for every synthetic input from every process, including the
                    // E2E harness, which is how a generation of tests silently exercised
                    // the native path instead of this code.
                    if (info.dwExtraInfo != NativeMethods.ReplayMarker)
                    {
                        Log.Debug($"hook: saw LDN at ({info.pt.X},{info.pt.Y})");
                        _pressX = info.pt.X;
                        _pressY = info.pt.Y;
                        var handler = PressStarted;
                        var own = false;
                        if (handler != null)
                        {
                            try { own = handler(new DPoint(info.pt.X, info.pt.Y)); }
                            catch (Exception ex) { Log.Debug($"press handler failed: {ex.Message}"); }
                        }
                        if (own)
                        {
                            _pressOwned = true;
                            _pressDownTick = Environment.TickCount;
                            return new IntPtr(1);   // swallow: we owe the user this gesture
                        }
                    }
                }
            }
        }
        return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public bool TryGetRecentClick(out DPoint point, out int ageMs)
        => TryGetClickWithin(RecentWindowMs, out point, out ageMs);

    public bool TryGetClickWithin(int maxAgeMs, out DPoint point, out int ageMs)
    {
        lock (_gate)
        {
            // int subtraction handles Environment.TickCount wraparound correctly
            var age = Environment.TickCount - _lastClickTick;
            if (age >= 0 && age < maxAgeMs)
            {
                point = DPoint.From(_lastClick);
                ageMs = age;
                return true;
            }
            point = default;
            ageMs = int.MaxValue;
            return false;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
