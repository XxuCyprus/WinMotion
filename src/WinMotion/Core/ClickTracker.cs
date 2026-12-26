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

    /// <summary>Tick of the last WM_LBUTTONDOWN the hook actually delivered — logged only.
    /// Liveness is decided by the press SEQUENCE (see ClickLiveness), never by this time.</summary>
    private int _lastHookPressTick = Environment.TickCount;
    /// <summary>0 until the first hook press: the sampler treats a tick near "now" as
    /// evidence for the CURRENT press, so seeding this with the startup clock let the
    /// first press of the session look seen even when the hook never delivered it.</summary>
    private long _hookPressTick64;
    private long _hookPressSeq;
    private readonly ClickLiveness _liveness = new();
    private readonly object _restartGate = new();
    private volatile bool _suspended;
    private long _rearmCount;
    public long RearmCount => Interlocked.Read(ref _rearmCount);
    public bool IsInstalled => !_disposed && !_suspended && Volatile.Read(ref _hook) != IntPtr.Zero;

    // Drag hand-off ordering: the injected down must reach the shell before a physical up
    // is let through, otherwise Explorer receives an orphan up (or an orphan down).
    private bool _handOffDownSent;
    private bool _handOffSwallowUp;
    private readonly List<NativeMethods.LowLevelMouseProc> _roots = new();
    private int _consecutiveInstallFailures;
    private const int VK_LBUTTON = 0x01;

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
            if (_aliveThread == null)
            {
                _aliveThread = new Thread(AliveLoop)
                {
                    IsBackground = true,
                    Name = "WinMotion-ClickAlive",
                };
                _aliveThread.Start();
            }
        }
    }

    private Thread? _aliveThread;

    /// <summary>
    /// Samples the physical left button every 25ms and compares it with the hook's
    /// press SEQUENCE. The hook is missing when a real press is held for 200ms and the
    /// hook never delivered a WM_LBUTTONDOWN for it; a short press the sampler did see
    /// without any hook event re-arms once on release. A healthy hook that DID deliver
    /// the press never re-arms, however long the button is held.
    /// </summary>
    private void AliveLoop()
    {
        while (!_disposed)
        {
            try
            {
                Thread.Sleep(25);
                if (_disposed) break;
                var down = (NativeMethods.GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
                var now = Environment.TickCount64;
                var seq = Volatile.Read(ref _hookPressSeq);
                var pressTick = Volatile.Read(ref _hookPressTick64);
                if (!_liveness.Observe(down, now, seq, pressTick)) continue;
                if (_suspended) continue;
                Interlocked.Increment(ref _rearmCount);
                Log.Info($"click tracker: press not seen by hook, released — re-arming once "
                         + $"(heldMs={_liveness.HeldMs} hookSeq={seq} downSeq={_liveness.DownHookSeq} "
                         + $"hookPressAge={(pressTick > 0 ? now - pressTick : -1)}ms lastHookPress={Environment.TickCount - Volatile.Read(ref _lastHookPressTick)}ms ago)");
                try { RestartHook(); }
                catch (Exception ex) { Log.Error($"click tracker: re-arm failed: {ex.Message}"); }
            }
            catch { /* the sampler must outlive any probe error */ }
        }
    }

    private void HookThread()
    {
        // A failed install must NOT publish a new generation or clear _hook: the old hook
        // is still serving events, and bumping the generation made its Proc pass every
        // press through permanently (silent loss of all clicks). The new generation is
        // published ONLY after SetWindowsHookEx succeeds.
        var prevGen = Interlocked.Read(ref _generation);
        var myGen = prevGen + 1;
        _threadId = NativeMethods.GetCurrentThreadId();
        NativeMethods.LowLevelMouseProc proc = (nCode, wParam, lParam) => Proc(nCode, wParam, lParam, myGen);
        // Keep the current and previous delegate alive: a replacement thread may publish
        // a new one while the old hook is still installed; trimming all older roots keeps
        // the list bounded while never freeing a delegate the OS may still call.
        lock (_gate)
        {
            _roots.Add(proc);
            while (_roots.Count > 2) _roots.RemoveAt(0);
        }
        var hook = NativeMethods.SetWindowsHookExW(NativeMethods.WH_MOUSE_LL, proc, IntPtr.Zero, 0);
        if (hook == IntPtr.Zero)
        {
            var err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            Log.Error($"click tracker hook install failed (err={err}) — old hook (if any) left serving; retrying with backoff");
            _consecutiveInstallFailures++;
            var delay = _consecutiveInstallFailures switch { 1 => 1000, 2 => 2000, 3 => 5000, _ => 10000 };
            lock (_gate) { _thread = null; if (_threadId == NativeMethods.GetCurrentThreadId()) _threadId = 0; }
            if (!_disposed)
            {
                try { System.Threading.Thread.Sleep(delay); } catch { }
                Start();
            }
            return;
        }
        lock (_gate)
        {
            _hook = hook;
            _proc = proc;
            Interlocked.Exchange(ref _generation, myGen);
        }
        _consecutiveInstallFailures = 0;
        Log.Debug($"click tracker hook: true");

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
        _suspended = true;
        var hook = _hook;
        _hook = IntPtr.Zero;
        if (hook != IntPtr.Zero) _ = NativeMethods.UnhookWindowsHookEx(hook);
    }

    /// <summary>Guardian stall path: stop both the hook and any automatic re-arm.</summary>
    public void Suspend() => _suspended = true;

    /// <summary>Guardian recovery path: allow re-arming and install a fresh hook.</summary>
    public void Resume()
    {
        _suspended = false;
        _liveness.Reset();
        RestartHook();
    }

    /// <summary>Guardian recovery path: re-arm the hook on a fresh pump thread.</summary>
    public void RestartHook()
    {
        lock (_restartGate)
        {
            if (_disposed) return;
            // Install the replacement BEFORE tearing the old hook down. The old sequence
            // (unhook -> quit old pump -> start new) left a real window in which presses were
            // invisible, which is the "click does nothing" report.
            var oldHook = _hook;
            var oldId = _threadId;
            lock (_gate) _thread = null;
            Start();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 400)
            {
                var cur = _hook;
                if (cur != IntPtr.Zero && cur != oldHook) break;
                Thread.Sleep(5);
            }
            var installed = _hook;
            if (installed != IntPtr.Zero && installed != oldHook)
            {
                if (oldHook != IntPtr.Zero) _ = NativeMethods.UnhookWindowsHookEx(oldHook);
                if (oldId != 0) NativeMethods.PostThreadMessageW(oldId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            }
            else
            {
                Log.Error("click tracker: replacement hook did not install — old hook left in place");
            }
        }
    }

    /// <summary>
    /// Is the hook still installed? Called from the watcher's 1s housekeeping; the
    /// sequence-based liveness loop (AliveLoop) is the automatic re-arm path. Returns
    /// false when the hook is gone or suspended, so the caller can log/recover instead
    /// of discarding the answer.
    /// </summary>
    public bool VerifyAlive() => IsInstalled;

    /// <summary>Watchdog recovery when liveness reported the hook missing.</summary>
    public void RecoverIfMissing()
    {
        if (_disposed || _suspended || IsInstalled) return;
        try { RestartHook(); }
        catch (Exception ex) { Log.Error($"click tracker: watchdog re-arm failed: {ex.Message}"); }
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
        lock (_gate)
        {
            _handOffDownSent = false;
            _handOffSwallowUp = false;
        }
        // Never inject inside the low-level hook callback: mouse_event can block on the
        // input queue and overrunning LowLevelHooksTimeout makes Windows silently drop
        // the hook. Defer the whole hand-off to the thread pool.
        _ = Task.Run(() =>
        {
            try
            {
                // Inject the down FIRST, then decide whether the physical up already
                // arrived and was swallowed. A physical up must never reach Explorer
                // before the injected down, and the injected down must never be orphaned.
                NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_LEFTDOWN, 0, 0, 0,
                    (UIntPtr)(ulong)NativeMethods.ReplayMarker.ToInt64());
                bool swallowUp;
                lock (_gate)
                {
                    _handOffDownSent = true;
                    swallowUp = _handOffSwallowUp;
                    _handOffSwallowUp = false;
                }
                if (swallowUp)
                {
                    NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_LEFTUP, 0, 0, 0,
                        (UIntPtr)(ulong)NativeMethods.ReplayMarker.ToInt64());
                }
            }
            catch (Exception ex)
            {
                Log.Debug($"drag hand-off failed: {ex.Message}");
            }
            Log.Debug($"press: hand-off to the shell at ({at.X},{at.Y}) — Explorer owns the drag");
            var off = PressHandedOff;
            if (off != null)
            {
                try { off(); }
                catch (Exception ex) { Log.Debug($"hand-off notify failed: {ex.Message}"); }
            }
        });
    }

    private IntPtr Proc(int nCode, IntPtr wParam, IntPtr lParam, long generation)
    {
        // A dying generation may still receive events while the replacement hook is being
        // installed. It must only pass them through — never mutate shared state.
        if (generation != Interlocked.Read(ref _generation))
            return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
        // Liveness evidence, before anything can early-return.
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
                // The event's own timestamp (ms since boot), not the time we got around
                // to the callback: a busy hook thread delayed 10-16ms and every gap was
                // measured against that lag.
                var nowTick = mv.time != 0 ? unchecked((int)mv.time) : Environment.TickCount;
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
                if (_pressDragged)
                {
                    bool swallow;
                    lock (_gate)
                    {
                        if (!_handOffDownSent)
                        {
                            _handOffSwallowUp = true;
                            swallow = true;
                        }
                        else
                        {
                            _pressDragged = false;
                            swallow = false;
                        }
                    }
                    if (swallow) return new IntPtr(1); // worker will inject up after down
                    return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
                }
                if (!_pressOwned)
                {
                    // not our gesture: a normal click that was never ours
                    return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
                }
                if (Environment.TickCount - _pressDownTick > PressMaxHoldMs)
                {
                    // A long hold on a button we swallowed: the press was consumed and
                    // Explorer never saw it, so passing this release through dropped the
                    // whole click (nothing toggled, no animation). Honour the owned
                    // gesture exactly like a normal release — the press debt is ours.
                    Log.Info($"hook: release {Environment.TickCount - _pressDownTick}ms after our press "
                             + "— honouring the owned gesture");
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
                    _lastClickTick = info.time != 0 ? unchecked((int)info.time) : Environment.TickCount;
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
                    // Every LDN is liveness evidence, including our own injected hand-off
                    // events (ReplayMarker): otherwise injected presses during E2E/restore
                    // make the sampler believe the hook missed a physical press. Only the
                    // owned-gesture handling below ignores ReplayMarker.
                    Interlocked.Increment(ref _hookPressSeq);
                    Volatile.Write(ref _lastHookPressTick, Environment.TickCount);
                    Volatile.Write(ref _hookPressTick64, Environment.TickCount64);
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
                            _pressDownTick = info.time != 0 ? unchecked((int)info.time) : Environment.TickCount;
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
