using System.Collections.Concurrent;
using System.Diagnostics;

namespace WinMotion;

internal sealed class AnimSpec
{
    public required IntPtr SourceHwnd;
    public required DRect From;

    private DRect _to;
    private readonly object _toGate = new();

    /// <summary>
    /// Written by the watcher thread (apps resize themselves during startup) and read
    /// by the animator every frame — the gate prevents torn 4-double reads.
    /// </summary>
    public DRect To
    {
        get { lock (_toGate) return _to; }
        set { lock (_toGate) _to = value; }
    }

    private DRect _effectiveTo;
    private bool _effectiveSeeded;

    private DRect _pushedRect;
    private readonly object _pushedGate = new();

    /// <summary>
    /// The rectangle the copy was last actually drawn at. Written by the animator,
    /// read by the watcher at hand-over: spec.To can still move after the final frame
    /// (apps resize during the landing dwell), and revealing a real window that no
    /// longer matches the copy is the visible "落地跳一下".
    /// </summary>
    public DRect PushedRect
    {
        get { lock (_pushedGate) return _pushedRect; }
        set { lock (_pushedGate) _pushedRect = value; }
    }

    /// <summary>
    /// Opacity the copy was last actually drawn with (0-255).
    ///
    /// Geometry was made continuous across an interruption long ago (PushedRect + LastVelocity
    /// feed the reversed flight), but OPACITY was not: a collapse fades out from 72% of the
    /// flight, so by the time the user interrupts it the copy can be at 20% — and the
    /// reversed spec was created with the settings' StartOpacity (~1.0) and FadeInFraction 0,
    /// i.e. Prime() pushed it back to full in a single frame. Same rectangle, same speed,
    /// and one frame of pure opacity jump: that is the "stop, then it flashes once".
    ///
    /// Written by the animator each frame, read by the watcher at interrupt. int+Volatile
    /// so the read is atomic on x64 without a lock (the lock is on the hot render path).
    /// </summary>
    public byte LastOpacityBytes => (byte)System.Threading.Volatile.Read(ref _lastOpacityBytes);
    private int _lastOpacityBytes;
    internal void NoteOpacity(byte b) => System.Threading.Volatile.Write(ref _lastOpacityBytes, b);

    /// <summary>
    /// Animator thread only. Apps routinely resize themselves right after showing, which
    /// used to move the landing rect from one frame to the next — the copy teleported.
    /// Following the target with a time constant keeps the flight continuous, and the
    /// constant shrinks as the flight ends so the last frame lands exactly on the window
    /// (no jump at hand-over).
    /// </summary>
    public DRect EffectiveTo(double dtMs, double progress)
    {
        var target = To;
        if (!_effectiveSeeded)
        {
            _effectiveSeeded = true;
            _effectiveTo = target;
            return _effectiveTo;
        }
        if (progress >= 0.99)
        {
            _effectiveTo = target;
            return _effectiveTo;
        }

        // 90ms was far too slack: apps finalise their bounds during the FIRST frames
        // of an open, and a 90ms lag means the copy is still 40-60px behind the window
        // when the flight ends — which lands as a realign (a visible shimmy) at the
        // exact moment the user is looking at the edges. 42ms keeps the follow smooth
        // at 60-144Hz while landing within a pixel.
        var tau = Math.Max(10.0, 42.0 * (1.0 - progress * 0.8));
        var k = 1.0 - Math.Exp(-Math.Max(0.0, dtMs) / tau);
        _effectiveTo = DRect.Lerp(_effectiveTo, target, k);
        return _effectiveTo;
    }

    public required double DurationMs;
    public CurveKind Curve = CurveKind.OutQuint;
    public double Overshoot;
    public double StartOpacity = 1.0;
    public double EndOpacity = 1.0;

    /// <summary>
    /// Continuation mode: drive the rect with a critically-damped spring that starts at
    /// <see cref="From"/> with <see cref="Velocity0"/> instead of replaying a curve from
    /// rest. Used ONLY when a gesture reverses an animation that is still in the air —
    /// that hand-off is the one place where the speed the copy already carries must
    /// survive, or the reversal reads as "it stopped, then jumped back".
    /// </summary>
    public bool Spring;

    /// <summary>Initial velocity of the rect (px/ms), meaningful when <see cref="Spring"/>.</summary>
    public DVec Velocity0;

    // ---- velocity bookkeeping (animator writes, watcher reads at a hand-off) ----
    private DVec _lastVelocity;
    private readonly object _velGate = new();

    /// <summary>Measured rect velocity over the most recent frame pair. Zero until two
    /// frames have been pushed, which is exactly right: a flight that never moved has
    /// nothing to carry.</summary>
    public DVec LastVelocity
    {
        get { lock (_velGate) return _lastVelocity; }
    }

    /// <summary>Animator only.</summary>
    internal void NoteFrame(DRect rect, double nowMs)
    {
        var prevRect = _frameRect;
        var prevAt = _frameAtMs;
        _frameRect = rect;
        _frameAtMs = nowMs;
        if (prevAt <= 0) return;
        var v = DVec.FromDelta(prevRect, rect, nowMs - prevAt);
        lock (_velGate) _lastVelocity = v;
    }

    private DRect _frameRect;
    private double _frameAtMs;

    /// <summary>
    /// Critically-damped closed form for one axis:
    ///   x(t) = to + (from - to + (v + ω(from - to))·t)·e^(-ωt)
    /// It starts exactly at <c>from</c>, has exactly velocity <c>v</c> at t=0 (so a
    /// reversal is continuous in BOTH position and speed), and settles on <c>to</c>.
    /// </summary>
    internal static double SpringAxis(double from, double to, double v, double t, double omega)
    {
        if (t <= 0) return from;
        var d = from - to;
        return to + (d + (v + omega * d) * t) * Math.Exp(-omega * t);
    }

    /// <summary>
    /// Settle constant for a flight of <paramref name="durationMs"/>.
    ///
    /// A critically damped spring does not "end" — its tail is exponential, and the term
    /// that carries the initial velocity decays more slowly than the position term. The
    /// residual at t=T is (1 + ωT)·e^(-ωT) of the distance: at ωT=7 that is 0.7% — 8px on
    /// a 1100px flight, i.e. a visible snap on the last frame. ωT=10 brings it under a
    /// pixel while still spending most of the flight visibly moving (the copy is within
    /// 3px of the target at 85% of the duration, so the tail reads as "settled").
    /// </summary>
    internal static double SpringOmega(double durationMs) => 10.0 / Math.Max(60.0, durationMs);

    /// <summary>Frames actually pushed into DWM — diagnostics only.</summary>
    public int FramesPushed;
    /// <summary>Composition stalls absorbed instead of jumped (diagnostics).</summary>
    public int Stalls;
    /// <summary>Wall time from Play to the final frame — diagnostics only.</summary>
    public double ActualMs;
    /// <summary>
    /// Fraction of the flight spent fading the copy in (0..0.3). Cold-start windows
    /// have no rendered surface for the first frames; a fast ramp makes the copy's
    /// first appearance a smooth materialization instead of a pop.
    /// </summary>
    public double FadeInFraction;

    /// <summary>
    /// Fraction of the flight the copy holds its StartOpacity before fading toward
    /// EndOpacity (1.0 = linear fade across the whole flight). Official genie-style
    /// collapses keep the copy solid while shrinking and only fade near the end.
    /// </summary>
    public double FadeOutStartFraction = 1.0;

    /// <summary>When the frozen cover may be removed at the latest (open landing): set
    /// from the moment RestoreAsync COMPLETED plus 1–2 composition periods.</summary>
    public long CoverUntilMs;

    /// <summary>Landing ownership token: a landing continuation checks this against
    /// WindowRecord.LandingGen so a newer click that reversed the hand-over wins.</summary>
    public int LandingGen;
}

/// <summary>
/// Plays window animations with DWM thumbnails on an invisible overlay.
///
/// Threading model:
///  - Watcher thread (host window thread): Play/Cancel/Unregister, thumbnail register.
///  - Animator thread: DwmFlush-paced loop; computes frames AND pushes them straight
///    into DWM (cross-thread DwmUpdateThumbnailProperties — verified working), so the
///    frame stream is independent of watcher-thread event load: no stutters.
///  - On natural completion the thumbnail stays registered and visible: the caller
///    first swaps window state UNDER the covering copy, then calls Unregister — that
///    ordering is what makes the handover seamless. Cancels unregister immediately.
/// </summary>
internal sealed class AnimationEngine : IDisposable
{
    private sealed class ActiveAnim
    {
        public required long Id;
        public required IntPtr Thumb;
        public required AnimSpec Spec;
        public required double StartMs;
        public Action<bool>? OnCompleted;
        /// <summary>
        /// Completion claimed. Test-and-set only under <see cref="_gate"/>: Cancel
        /// removes an anim from _active and fires its callback inline, but the
        /// animator may be mid-pass holding a stale snapshot reference — without
        /// this flag BOTH would fire and the orchestrator's flight counter would
        /// run negative (the overlay then never hides again).
        /// </summary>
        public volatile bool Done;
        /// <summary>True once the exact landing frame has been pushed.</summary>
        public bool FinalPushed;
        /// <summary>Consecutive rejected updates — one transient DWM error must not
        /// abort a flight (see the tolerance in the frame loop).</summary>
        public int UpdateFailures;
        /// <summary>Wall clock of the previous frame FOR THIS animation (a stall is
        /// per-animation, not per-loop: another flight must not skew it).</summary>
        public double LastFrameMs;
        /// <summary>Time swallowed from composition stalls. A 30ms hitch would advance
        /// the rect by three frames' worth of travel — one visible step. Shifting the
        /// clock keeps per-frame motion bounded; the flight simply takes a little
        /// longer, which is invisible while a jump is not.</summary>
        public double TimeShiftMs;
        /// <summary>
        /// Running frame interval for THIS animation, in ms (0 until the second frame).
        ///
        /// The stall test used to be "slower than 1.8 x the nominal refresh", which on a
        /// machine that is STEADILY slower than that (30fps from a heavy compositor, a
        /// laptop on battery) fires on EVERY frame: the flight absorbs its own normal
        /// cadence, doubles in duration, hits the 60% absorption cap and then suddenly
        /// runs at real speed — "有时候拖沓、有时候跳一下". Comparing against this animation's
        /// own recent cadence makes a steady 30fps flight a smooth 30fps flight, and still
        /// catches the isolated 40ms hitch it was written for.
        /// </summary>
        public double FrameAvgMs;
    }

    private sealed record Completion(IntPtr Thumb, Action<bool>? OnCompleted, bool Cancelled);

    private readonly object _gate = new();
    private readonly List<ActiveAnim> _active = new();
    /// <summary>Thumbnails this engine handed out and has not unregistered yet — lets
    /// the landing safety net tell "copy still covering" from "already gone".</summary>
    private readonly ConcurrentDictionary<IntPtr, byte> _registered = new();
    private readonly ConcurrentQueue<Completion> _completions = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private OverlayHost? _host;
    // virtual-screen origin packed into one 64-bit value: written by SetVirtualOrigin
    // on the watcher thread and read as a PAIR by the animator — two separate volatiles
    // could tear across a display-topology change and offset one frame by a whole monitor
    private long _vxy;
    private Thread? _animator;
    private volatile bool _stop;
    private long _nextId;
    private double _lastFrameMs;

    /// <summary>
    /// Rolling estimate of the display's composition period, measured from the deltas
    /// between consecutive DwmFlush() returns while animating (16.7ms @60Hz, 8.3ms
    /// @120Hz). The orchestrator's takeover budget uses it: a window shown 3ms ago can
    /// still be beaten to the first frame; one shown 40ms ago has long been composited,
    /// and dimming it then is the "appear → vanish → fly" flash.
    /// Read cross-thread without a lock on purpose — it is a hint, not a promise, and a
    /// torn/stale value can only shift one boundary decision by a few milliseconds.
    /// </summary>
    public static double CompositionPeriodMs = 15.9;
    private double _pacerLastMs;

    // frame clock (see PacerLoop): the animator waits on _pacerTick with a timeout, so
    // a stalled compositor can never block the flight
    private readonly AutoResetEvent _pacerTick = new(false);
    private Thread? _pacer;
    private long _missedTicks;

    /// <summary>Composition ticks the animator waited for and did not get (diagnostics:
    /// a non-zero value on a flight line means the compositor stalled under it).</summary>
    public long MissedTicks => Interlocked.Read(ref _missedTicks);

    /// <summary>Must be called on the watcher (host) thread.</summary>
    public void Attach(OverlayHost host)
    {
        _host = host;
        var bounds = NativeMethods.GetVirtualScreenBounds();
        _vxy = PackOrigin((int)bounds.X, (int)bounds.Y);
        host.Pump += Pump;

        _stop = false;
        _animator = new Thread(AnimatorLoop)
        {
            IsBackground = true,
            Name = "WinMotion-Animator",
            // this thread drives the compositor at display rate; under load a normal
            // priority thread can lose its DwmFlush slot to busy threads and the
            // flight visibly stutters. Media-thread convention: just above normal.
            Priority = ThreadPriority.AboveNormal,
        };
        _animator.Start();

        _pacer = new Thread(PacerLoop)
        {
            IsBackground = true,
            Name = "WinMotion-Pacer",
            // the pacer only WAITS on the compositor; its priority must not matter, but
            // a normal-priority thread can be starved under load and then the animator
            // waits out its timeout every frame — the flight turns into 50fps
            Priority = ThreadPriority.AboveNormal,
        };
        _pacer.Start();

        Log.Debug($"engine attached, virtual screen origin ({(int)bounds.X},{(int)bounds.Y})");
    }

    /// <summary>Re-anchor to a new virtual-screen origin (display topology change).</summary>
    public void SetVirtualOrigin(int vx, int vy)
    {
        Interlocked.Exchange(ref _vxy, PackOrigin(vx, vy));
        Log.Debug($"engine virtual origin updated ({vx},{vy})");
    }

    private static long PackOrigin(int vx, int vy) => ((long)(uint)vx << 32) | (uint)vy;

    /// <summary>
    /// Paints frame zero synchronously, on the calling (watcher) thread, before the
    /// animator loop is even woken.
    ///
    /// Without this the first painted frame is whatever the loop produces after its first
    /// DwmFlush — about 16ms into a ~390ms flight, i.e. already several percent along the
    /// path. On a 1000px flight that is a ~150px jump away from the click point before the
    /// copy is ever visible, which is exactly the "闪现/跳跃" this engine must not have.
    ///
    /// The copy is primed invisible when the spec fades in, so nothing appears before the
    /// ramp does.
    /// </summary>
    public void Prime(IntPtr thumb, AnimSpec spec)
    {
        if (thumb == IntPtr.Zero) return;
        var opacity = spec.FadeInFraction > 0 ? 0.0 : spec.StartOpacity;
        var bytes = ToByteOpacity(opacity);
        var props = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = NativeMethods.DWM_TNP_RECTDESTINATION
                      | NativeMethods.DWM_TNP_OPACITY
                      | NativeMethods.DWM_TNP_VISIBLE
                      | NativeMethods.DWM_TNP_SOURCECLIENTAREAONLY,
            rcDestination = ToHostRect(spec.From),
            opacity = bytes,
            fVisible = 1,
            fSourceClientAreaOnly = 0,
        };
        _ = NativeMethods.DwmUpdateThumbnailProperties(thumb, ref props);
        spec.PushedRect = spec.From;
        // This IS a real frame — the copy is on screen at this opacity from now on. Not
        // recording it made the interrupt path read the default 0 and conclude "nothing was
        // ever drawn", so it fell back to the settings value while the screen showed full
        // opacity: one frame at 255, then 89 → the flash at the moment of a reversal.
        spec.NoteOpacity(bytes);
    }

    /// <summary>
    /// Draws a copy at <paramref name="rect"/> with the given opacity, WITHOUT starting a
    /// flight. Used to pre-place the copy behind a window before the user can press
    /// minimize: the surface is then already composited, so the frame the window
    /// disappears is the frame the copy is already standing on — no gap, no pop.
    /// </summary>
    public void ParkAt(IntPtr thumb, DRect rect, byte opacity)
    {
        if (thumb == IntPtr.Zero) return;
        var props = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = NativeMethods.DWM_TNP_RECTDESTINATION
                      | NativeMethods.DWM_TNP_OPACITY
                      | NativeMethods.DWM_TNP_VISIBLE
                      | NativeMethods.DWM_TNP_SOURCECLIENTAREAONLY,
            rcDestination = ToHostRect(rect),
            opacity = opacity,
            fVisible = 1,
            fSourceClientAreaOnly = 0,
        };
        _ = NativeMethods.DwmUpdateThumbnailProperties(thumb, ref props);
    }

    /// <summary>Called on the watcher thread. Returns the animation id.</summary>
    public long Play(IntPtr thumb, AnimSpec spec, Action<bool>? onCompleted)
    {
        var anim = new ActiveAnim
        {
            Id = Interlocked.Increment(ref _nextId),
            Thumb = thumb,
            Spec = spec,
            StartMs = _clock.Elapsed.TotalMilliseconds,
            LastFrameMs = _clock.Elapsed.TotalMilliseconds,
            OnCompleted = onCompleted,
        };
        lock (_gate) _active.Add(anim);
        _wake.Release();
        return anim.Id;
    }

    /// <summary>Called on the watcher thread. The completion callback still runs (ok=false).</summary>
    public void Cancel(long id)
    {
        ActiveAnim? found = null;
        var animatorOwns = false;
        lock (_gate)
        {
            for (var i = 0; i < _active.Count; i++)
            {
                if (_active[i].Id != id) continue;
                found = _active[i];
                _active.RemoveAt(i);
                break;
            }
            // claim the completion BEFORE firing it: the animator may hold this anim
            // in a stale snapshot and must never enqueue a second one.
            // If Done is ALREADY set the animator has claimed it inside this same lock
            // and its completion is on its way — firing ours as well would run the
            // callback twice. A second run re-enters the landing hand-over and
            // decrements the overlay counter a second time, so a newer flight animates
            // onto a hidden overlay and the window appears to teleport instead of fly.
            if (found != null)
            {
                animatorOwns = found.Done;
                found.Done = true;
            }
        }
        if (found == null || animatorOwns) return;
        _registered.TryRemove(found.Thumb, out _);
        _ = NativeMethods.DwmUnregisterThumbnail(found.Thumb);
        try
        {
            found.OnCompleted?.Invoke(false);
        }
        catch (Exception ex)
        {
            Log.Error($"anim cancel callback failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Cancels an animation WITHOUT releasing its copy, and hands the thumbnail to the
    /// caller so the next gesture can drive the very same DWM thumbnail.
    ///
    /// This is what makes an interruption seamless. The old path was Cancel() +
    /// TryRegisterThumbnail(), i.e. unregister the copy, then register a new one: for
    /// the 10-40ms in between there was NO copy covering a window that was already
    /// dimmed to alpha 0 — the window vanished and came back. Rapid dock clicks hit
    /// that gap every time ("连点会一闪一闪，动画差点消失").
    ///
    /// The completion callback is deliberately NOT invoked: its whole job is
    /// unregistering the copy and handing the dim back, which is exactly what a
    /// hand-over must not do. The caller owns the returned handle from here on.
    /// </summary>
    public IntPtr Detach(long id)
    {
        ActiveAnim? found = null;
        lock (_gate)
        {
            for (var i = 0; i < _active.Count; i++)
            {
                if (_active[i].Id != id) continue;
                found = _active[i];
                _active.RemoveAt(i);
                break;
            }
            // claim it: a frame snapshot taken just before this must not push on.
            // Already-Done means the animator owns the completion and will unregister
            // the copy itself — returning Zero makes the caller register a fresh one
            // instead of adopting a handle that is about to disappear.
            if (found != null)
            {
                if (found.Done) found = null;
                else found.Done = true;
            }
        }
        if (found == null) return IntPtr.Zero;
        return found.Thumb;
    }

    /// <summary>Called after a successful DwmRegisterThumbnail.</summary>
    public void Track(IntPtr thumb)
    {
        if (thumb != IntPtr.Zero) _registered[thumb] = 0;
    }

    public bool IsRegistered(IntPtr thumb) => thumb != IntPtr.Zero && _registered.ContainsKey(thumb);

    /// <summary>Remove a thumbnail that the caller intentionally left covering a window.</summary>
    public void Unregister(IntPtr thumb)
    {
        if (thumb == IntPtr.Zero) return;
        _registered.TryRemove(thumb, out _);
        _ = NativeMethods.DwmUnregisterThumbnail(thumb);
    }

    /// <summary>
    /// Landing alignment: re-point a still-registered copy at the window's CURRENT
    /// rectangle and make it opaque. Used by the hand-over when the window moved or
    /// resized after the final animation frame — the copy is then exactly on the
    /// window at the instant the real one is revealed.
    /// </summary>
    public void AlignForReveal(IntPtr thumb, DRect rect)
    {
        if (thumb == IntPtr.Zero) return;
        var props = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = NativeMethods.DWM_TNP_RECTDESTINATION
                      | NativeMethods.DWM_TNP_OPACITY
                      | NativeMethods.DWM_TNP_VISIBLE
                      | NativeMethods.DWM_TNP_SOURCECLIENTAREAONLY,
            rcDestination = ToHostRect(rect),
            opacity = 255,
            fVisible = 1,
            fSourceClientAreaOnly = 0,
        };
        _ = NativeMethods.DwmUpdateThumbnailProperties(thumb, ref props);
    }

    public void CancelAll()
    {
        List<ActiveAnim> all;
        List<ActiveAnim> toFire;
        lock (_gate)
        {
            all = new List<ActiveAnim>(_active);
            _active.Clear();
            toFire = new List<ActiveAnim>(all.Count);
            foreach (var a in all)
            {
                // Done already set = the animator claimed it inside this lock and its
                // completion is queued. Firing here too would run the callback twice.
                if (!a.Done) toFire.Add(a);
                a.Done = true;
            }
        }
        foreach (var a in toFire)
        {
            _registered.TryRemove(a.Thumb, out _);
            _ = NativeMethods.DwmUnregisterThumbnail(a.Thumb);
            try
            {
                a.OnCompleted?.Invoke(false);
            }
            catch (Exception ex)
            {
                Log.Error($"anim cancel callback failed: {ex.Message}");
            }
        }
    }

    /// <summary>Runs on the host (watcher) thread via the overlay pump message.</summary>
    private void Pump()
    {
        while (_completions.TryDequeue(out var c))
        {
            // natural completion: the caller decides when to unregister (it may want
            // the copy to keep covering the window while window state is swapped)
            try
            {
                c.OnCompleted?.Invoke(!c.Cancelled);
            }
            catch (Exception ex)
            {
                Log.Error($"anim completion callback failed: {ex.Message}");
                _ = NativeMethods.DwmUnregisterThumbnail(c.Thumb); // never leak a copy
            }
        }
    }

    private void AnimatorLoop()
    {
        while (!_stop)
        {
            _wake.Wait();
            if (_stop) return;

            // One exception on this thread would end the process (and leave every
            // dimmed window invisible). The frame loop must outlive any single bad frame.
            try
            {
                RenderUntilIdle();
            }
            catch (Exception ex)
            {
                Log.Error($"animator frame loop failed: {ex}");
            }
        }
    }

    /// <summary>
    /// Drains the compositor's frame cadence on its OWN thread.
    ///
    /// DwmFlush is the only accurate frame clock on Windows, and it is also the only
    /// call in this whole program that can block indefinitely: during a fullscreen
    /// transition, a secure-desktop switch or a GPU hiccup it simply does not return.
    /// Called from the animator (the old design) that turned any such stall into a
    /// frozen copy — the window behind it was already hidden, so the user saw a
    /// half-collapsed window stuck in mid-air and nothing responding.
    ///
    /// Now the stall is contained here and the animator waits with a timeout: a stalled
    /// compositor costs a few skipped frames, never a dead animation.
    /// </summary>
    private void PacerLoop()
    {
        while (!_stop)
        {
            var hr = NativeMethods.DwmFlush();
            if (hr != 0)
            {
                Thread.Sleep(7); // no composition (RDP / driver reset): ~140Hz fallback
                _pacerTick.Set();
                continue;
            }
            var now = _clock.Elapsed.TotalMilliseconds;
            var delta = now - _pacerLastMs;
            // Only sample the compositor cadence while a flight is active. The pacer
            // runs for the life of the process, and an idle-loop estimate ratcheted the
            // period (slow idle ticks pull it off the real refresh rate), which in turn
            // moved the freeze/frame budgets for no reason.
            if (delta is > 1.0 and < 100.0)
            {
                bool active;
                lock (_gate) active = _active.Count > 0;
                if (active)
                {
                    var sample = Math.Min(delta, CompositionPeriodMs * 2.0);
                    CompositionPeriodMs = CompositionPeriodMs * 0.9 + sample * 0.1;
                }
            }
            _pacerLastMs = now;
            _pacerTick.Set();
        }
    }

    private void RenderUntilIdle()
    {
        try
        {
            while (!_stop)
            {
                ActiveAnim[] snapshot;
                lock (_gate)
                {
                    if (_active.Count == 0) break;
                    snapshot = _active.ToArray();
                }

                // Bounded wait: a compositor that stops answering must not stop US.
                var timeout = (int)Math.Clamp(CompositionPeriodMs * 2.5, 12, 60);
                if (!_pacerTick.WaitOne(timeout))
                    Interlocked.Increment(ref _missedTicks);

                var now = _clock.Elapsed.TotalMilliseconds;
                var dt = now - _lastFrameMs;
                _lastFrameMs = now;
                List<ActiveAnim>? finished = null;

                foreach (var a in snapshot)
                {
                    if (a.Done) continue;
                    var spec = a.Spec;

                    // Composition stalls are swallowed here. On a busy machine the frame
                    // clock can return 30-50ms late; advancing by wall clock then moves
                    // the copy three to six frames' worth in a single step — the
                    // intermittent "一格一格" seen on some flights and not others.
                    // Absorbing the excess keeps the per-frame travel bounded; the flight
                    // lands a little later instead of jumping, and a later landing is
                    // invisible while a jump is not.
                    var sincePrev = now - a.LastFrameMs;
                    a.LastFrameMs = now;
                    var period = Math.Clamp(CompositionPeriodMs, 4.0, 40.0);
                    // The baseline is this animation's own cadence, not the monitor's
                    // nominal period: a machine that is steadily at 30fps must not have
                    // every single frame classified as a stall (see FrameAvgMs).
                    var baseline = Math.Max(period, a.FrameAvgMs);
                    if (spec.FramesPushed > 1 && sincePrev > baseline * 1.6)
                    {
                        var absorb = Math.Min(sincePrev - baseline, period * 6);
                        a.TimeShiftMs = Math.Min(a.TimeShiftMs + absorb, spec.DurationMs * 0.6);
                        spec.Stalls++;
                    }
                    // 15% EMA: slow enough that one hitch cannot reclassify the whole
                    // flight, fast enough to track a machine that genuinely settles at a
                    // different refresh rate within a few frames.
                    a.FrameAvgMs = a.FrameAvgMs <= 0 ? sincePrev : a.FrameAvgMs * 0.85 + sincePrev * 0.15;

                    var p = (now - a.StartMs - a.TimeShiftMs) / spec.DurationMs;
                    if (p >= 1.0)
                    {
                        // Push ONE exact landing frame before finishing. The last frame the
                        // loop happened to render sits at p≈0.99, which for a damped spring
                        // is still ~0.2% short — a 1-2px snap at hand-over on a 700px window,
                        // and precisely the "落地跳一下" this engine must not produce. The
                        // extra iteration also gives DWM a frame to composite the final
                        // position before the copy is removed.
                        if (!a.FinalPushed)
                        {
                            var landing = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
                            {
                                dwFlags = NativeMethods.DWM_TNP_RECTDESTINATION
                                          | NativeMethods.DWM_TNP_OPACITY
                                          | NativeMethods.DWM_TNP_VISIBLE
                                          | NativeMethods.DWM_TNP_SOURCECLIENTAREAONLY,
                                rcDestination = ToHostRect(spec.To),
                                opacity = ToByteOpacity(spec.EndOpacity),
                                fVisible = 1,
                                fSourceClientAreaOnly = 0,
                            };
                            // Retry the landing frame instead of assuming it landed: a
                            // rejected push would leave the copy on the p≈0.99 rectangle
                            // while the hand-over believes it is exact — a 1-2px snap, or
                            // worse on a spring curve.
                            if (NativeMethods.DwmUpdateThumbnailProperties(a.Thumb, ref landing) == 0)
                            {
                                spec.PushedRect = spec.To;
                                spec.NoteFrame(spec.To, now);
                                spec.NoteOpacity(ToByteOpacity(spec.EndOpacity));
                                a.FinalPushed = true;
                                a.UpdateFailures = 0;
                            }
                            else if (++a.UpdateFailures >= 4)
                            {
                                a.FinalPushed = true; // give up; the reveal re-aligns anyway
                            }
                            continue;
                        }

                        lock (_gate)
                        {
                            // claim under the lock: Cancel may have fired this anim's
                            // completion while we held the stale snapshot — never twice
                            if (a.Done) continue;
                            a.Done = true;
                        }
                        (finished ??= new List<ActiveAnim>()).Add(a);
                        continue;
                    }

                    // The fade-in must not eat any of the flight. With a 6% ramp, the first
                    // VISIBLE frame used to sit 26% along an OutQuint path (1-(1-0.06)^5):
                    // the copy materialised a quarter of the way to the target, detached
                    // from the click point — the "起点不对 / 闪现" half of the complaint.
                    // Hold it ON the launch rect while it fades in, then fly.
                    var fade = Math.Clamp(spec.FadeInFraction, 0.0, 0.3);
                    var travel = TravelFor(p, fade);
                    var target = spec.EffectiveTo(dt, travel);
                    DRect rect;
                    if (spec.Spring)
                    {
                        // Interruption hand-off: position AND velocity are continuous at
                        // t=0, so the copy does not stop before it turns around.
                        var w = AnimSpec.SpringOmega(spec.DurationMs);
                        // SAME clock as p, deliberately. A spring is the one curve that
                        // carries velocity across a hand-off, so it is also the one curve
                        // where a stall must NOT be replayed as displacement: evaluated
                        // on the raw wall clock, one 40ms compositor pause moves the copy
                        // by velocity*40 (measured carry: 3-10 px/ms, i.e. 120-400px) in
                        // a single frame — the "跳一下" this engine exists to prevent, and
                        // it happened exactly on interrupt reversals, which are the
                        // flights a user triggers by clicking fast. Shifting t by the same
                        // absorbed amount freezes the spring for the missed frames and
                        // lets it continue, so p and position stay one story.
                        var t = now - a.StartMs - a.TimeShiftMs;
                        // W/H are clamped: the spring carries the previous flight's
                        // velocity, and a reversal at speed can drive the size axis
                        // negative for a few frames. A negative size makes Right < Left,
                        // DwmUpdateThumbnailProperties rejects the frame, four rejections
                        // end the flight — the copy vanishes mid-air and the real window
                        // pops in at full size. Measured as "动画飞到一半就没了".
                        rect = new DRect(
                            AnimSpec.SpringAxis(spec.From.X, target.X, spec.Velocity0.VX, t, w),
                            AnimSpec.SpringAxis(spec.From.Y, target.Y, spec.Velocity0.VY, t, w),
                            Math.Max(2.0, AnimSpec.SpringAxis(spec.From.W, target.W, spec.Velocity0.VW, t, w)),
                            Math.Max(2.0, AnimSpec.SpringAxis(spec.From.H, target.H, spec.Velocity0.VH, t, w)));
                        if (p >= 0.995) rect = target;
                    }
                    else
                    {
                        var e = Easing.Evaluate(spec.Curve, travel, spec.Overshoot);
                        // Land EXACTLY. A damped spring still carries ~0.2% residual at
                        // p=0.99, which on a 700px window is a 1-2px snap at hand-over —
                        // small, but it is precisely the kind of jump this engine promises
                        // never to produce.
                        if (travel >= 0.995) e = 1.0;
                        rect = DRect.Lerp(spec.From, target, e);
                    }

                    // Opacity rides the same eased progress as geometry (C1 continuous
                    // with position and speed, including across a reversal). The old
                    // hard-coded "hold to 72%, then linear fade" was a second motion model
                    // that disagreed with the chosen curve and caused a visible step when a
                    // minimise was interrupted late.
                    double opacity;
                    if (spec.FadeOutStartFraction < 1.0 && spec.EndOpacity != spec.StartOpacity)
                    {
                        // Segmented fade: hold StartOpacity until the fraction, then fade
                        // linearly to EndOpacity. Previously this field was declared and
                        // never read, so the comment about "last 10%" was not true.
                        var hold = Math.Clamp(spec.FadeOutStartFraction, 0.0, 1.0);
                        var f = hold <= 0 ? 1.0 : Math.Clamp((p - hold) / Math.Max(1e-6, 1.0 - hold), 0.0, 1.0);
                        opacity = spec.StartOpacity + (spec.EndOpacity - spec.StartOpacity) * f;
                    }
                    else
                    {
                        var e = spec.Spring ? travel : Easing.Evaluate(spec.Curve, travel, spec.Overshoot);
                        opacity = spec.StartOpacity + (spec.EndOpacity - spec.StartOpacity) * e;
                    }
                    if (spec.FadeInFraction > 0)
                        opacity *= Math.Min(1.0, p / Math.Clamp(spec.FadeInFraction, 0.0001, 0.3));

                    var props = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
                    {
                        dwFlags = NativeMethods.DWM_TNP_RECTDESTINATION
                                  | NativeMethods.DWM_TNP_OPACITY
                                  | NativeMethods.DWM_TNP_VISIBLE
                                  | NativeMethods.DWM_TNP_SOURCECLIENTAREAONLY,
                        rcDestination = ToHostRect(rect),
                        opacity = ToByteOpacity(opacity),
                        fVisible = 1,
                        fSourceClientAreaOnly = 0,
                    };
                    if (NativeMethods.DwmUpdateThumbnailProperties(a.Thumb, ref props) != 0)
                    {
                        // A single failed update is NOT a dead thumbnail: DWM returns
                        // transient errors while a busy source window rebuilds its surface,
                        // and aborting on the first one ended the flight at ~80% — the copy
                        // then vanished and the window popped in at 100%, which reads as a
                        // coarse, jumping animation on exactly the heavy apps that hit it.
                        // Only a sustained run of failures means the copy is really gone.
                        if (++a.UpdateFailures >= 4)
                        {
                            lock (_gate)
                            {
                                if (a.Done) continue; // cancelled mid-frame — its callback already ran
                                a.Done = true;
                            }
                            // thumbnail died (source window destroyed mid-flight): end early
                            (finished ??= new List<ActiveAnim>()).Add(a);
                        }
                    }
                    else
                    {
                        a.UpdateFailures = 0;
                        spec.FramesPushed++;
                        spec.ActualMs = now - a.StartMs;
                        spec.PushedRect = rect;
                        spec.NoteFrame(rect, now);
                        // the opacity this frame is actually visible with — a reversal
                        // inherits it instead of popping back to the settings value
                        spec.NoteOpacity(ToByteOpacity(opacity));
                    }
                }

                if (finished != null)
                {
                    lock (_gate) _active.RemoveAll(a => a.Done);
                    foreach (var a in finished)
                        _completions.Enqueue(new Completion(a.Thumb, a.OnCompleted, Cancelled: false));
                    try { _host?.PostPump(); }
                    catch { /* host disposed mid-shutdown: process is exiting anyway */ }
                }
            }
        }
        finally
        {
            _pacerLastMs = 0; // the next flight must not sample the idle gap as a period
        }
    }

    /// <summary>
    /// Maps wall-clock progress to spatial progress: the first <paramref name="fadeIn"/>
    /// of the flight is spent materialising ON the launch rect, so the copy is never
    /// seen anywhere except where it started. Pure and asserted in <see cref="SelfTest"/>.
    /// </summary>
    internal static double TravelFor(double p, double fadeIn)
    {
        var fade = Math.Clamp(fadeIn, 0.0, 0.3);
        if (fade <= 0) return Math.Clamp(p, 0.0, 1.0);
        return Math.Clamp((p - fade) / (1.0 - fade), 0.0, 1.0);
    }

    private NativeMethods.RECT ToHostRect(DRect r)    {
        var vxy = Interlocked.Read(ref _vxy);
        var vx = (int)(uint)(vxy >> 32);
        var vy = (int)(uint)(vxy & 0xFFFFFFFF);
        // the host window is inset from the virtual-screen union by EdgeInset on every
        // edge (see OverlayHost.EdgeInset — it keeps the shell's fullscreen detectors
        // from matching us); destinations are host-relative and must follow
        var inset = OverlayHost.EdgeInset;
        return new NativeMethods.RECT
        {
            Left = (int)Math.Round(r.X) - vx - inset,
            Top = (int)Math.Round(r.Y) - vy - inset,
            Right = (int)Math.Round(r.Right) - vx - inset,
            Bottom = (int)Math.Round(r.Bottom) - vy - inset,
        };
    }

    private static byte ToByteOpacity(double opacity)
        => (byte)(Math.Clamp(opacity, 0.0, 1.0) * 255.0 + 0.5);

    public void Dispose()
    {
        _stop = true;
        _wake.Release();
        _pacerTick.Set(); // wake the pacer one last time so it sees _stop promptly
        try { _animator?.Join(500); } catch { /* ignore */ }
        try { _pacer?.Join(500); } catch { /* ignore */ }
        CancelAll();
        if (_host != null) _host.Pump -= Pump;
        _host = null;
    }
}
