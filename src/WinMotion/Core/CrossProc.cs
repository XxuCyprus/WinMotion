using System.Collections.Concurrent;

namespace WinMotion;

/// <summary>
/// Executes cross-process window writes on dedicated sender threads, never on the
/// caller's.
///
/// SetWindowLongPtr / SetLayeredWindowAttributes on another process's window deliver
/// WM_STYLECHANGING / WM_STYLECHANGED to the target's thread as an inter-thread SENT
/// message — with NO timeout. If the target app's UI thread is busy or dead (cold
/// start, AV scan, sync I/O, deadlock) the call blocks for as long as that app stays
/// frozen: measured in production as ~2-minute system blackouts, because the caller
/// used to be the watcher thread, which also owns the system-wide mouse hook and the
/// full-screen overlay (mouse stall + full-screen "not responding" ghost).
///
/// Three lanes with per-hwnd affinity: all operations on one window keep strict FIFO
/// order on one lane, different windows proceed in parallel, and one frozen target can
/// wedge at most its own lane. The watcher thread only ever enqueues and returns.
/// </summary>
internal static class CrossProc
{
    public enum Op
    {
        Hide,               // add/borrow the layered dim
        Restore,            // full restore (style/alpha + deferred transition lift)
        LiftTransitions,    // clear DWMWA_TRANSITIONS_FORCEDISABLED now
    }

    public sealed record Job(IntPtr Hwnd, Op Kind, Action<bool>? Done, bool AllowVisible, long QueuedMs,
        bool Urgent);

    /// <summary>
    /// Eight, not three. The damage a refused write does is measured in QUEUE WAIT, not
    /// in the write itself: a cold start of a Chromium-family app creates 7-17 windows
    /// inside ~100ms, every one of them is scheduled for a pre-show dim, and each refused
    /// attempt blocks its lane for 47-313ms (measured). With three lanes the seventh
    /// window's first attempt started 234ms after its CREATE — by which time the window
    /// had already been composited, so `HideCore` refused it on sight and pure-first had
    /// to rule native: that is exactly "第一次打开没有动画".
    ///
    /// Lanes are parked on an AutoResetEvent and cost nothing while idle, and a lane only
    /// ever touches one window at a time, so the only thing more lanes change is how many
    /// unrelated windows can be mid-write in parallel.
    /// </summary>
    private const int Lanes = 8;
    private static readonly ConcurrentQueue<Job>[] Queues = CreateQueues();
    private static readonly ConcurrentQueue<Job>[] Urgent = CreateQueues();
    private static readonly AutoResetEvent[] Wake = CreateWake();

    private static AutoResetEvent[] CreateWake()
    {
        var w = new AutoResetEvent[Lanes];
        for (var i = 0; i < Lanes; i++) w[i] = new(false);
        return w;
    }

    private static ConcurrentQueue<Job>[] CreateQueues()
    {
        var q = new ConcurrentQueue<Job>[Lanes];
        for (var i = 0; i < Lanes; i++) q[i] = new ConcurrentQueue<Job>();
        return q;
    }

    static CrossProc()
    {
        for (var i = 0; i < Lanes; i++)
        {
            var idx = i;
            var t = new Thread(() => LaneLoop(idx))
            {
                IsBackground = true,
                Name = $"WinMotion-Sender{i}",
            };
            t.Start();
        }
    }

    /// <summary>
    /// Enqueue a cross-process write. <paramref name="done"/> (optional) runs on the
    /// sender thread after the write lands (or fails) — marshal to another thread from
    /// there if state confined to it must be touched.
    /// </summary>
    public static void Post(IntPtr hwnd, Op op, Action<bool>? done = null, bool allowVisible = false,
        bool urgent = false)
    {
        // EVERY job goes to the least-loaded idle lane. A hashed lane was a head-of-line
        // blocker: one hung window's 1s SetWindowLong stalled unrelated windows hashed
        // to the same lane. Per-window FIFO is preserved by running at most one job per
        // hwnd at a time (HwndState); the next job is dispatched only after the previous
        // one finished, so a dim can never overtake its restore.
        var job = new Job(hwnd, op, done, allowVisible, Environment.TickCount64, urgent);
        var st = States.GetOrAdd(hwnd, static _ => new HwndState());
        lock (st.Gate)
        {
            st.Pending.Enqueue(job);
            if (st.Running) return;
            st.Running = true;
            DispatchLocked(st);
        }
    }

    private sealed class HwndState
    {
        public readonly object Gate = new();
        public readonly Queue<Job> Pending = new();
        public bool Running;
    }

    private static readonly ConcurrentDictionary<IntPtr, HwndState> States = new();

    private static void DispatchLocked(HwndState st)
    {
        if (!st.Pending.TryDequeue(out var next))
        {
            st.Running = false;
            return;
        }
        var lane = PickIdleLane(next.Hwnd);
        Queues[lane].Enqueue(next);
        Wake[lane].Set();
    }

    private static int HashLane(IntPtr hwnd)
        => (int)(((ulong)hwnd.ToInt64() >> 4) % Lanes); // low bits flip on recycle; higher are stabler

    /// <summary>An idle lane if there is one, else the shortest queue, else the hash lane.</summary>
    private static int PickIdleLane(IntPtr hwnd)
    {
        var fallback = HashLane(hwnd);
        var best = -1;
        var bestLoad = int.MaxValue;
        for (var i = 0; i < Lanes; i++)
        {
            if (Interlocked.Read(ref JobStartMs[i]) != 0) continue;   // mid-write
            var load = Urgent[i].Count + Queues[i].Count;
            if (load >= bestLoad) continue;
            bestLoad = load;
            best = i;
            if (load == 0) break;
        }
        return best >= 0 ? best : fallback;
    }

    /// <summary>How many writes are still queued or in flight (diagnostics/tests).</summary>
    public static int PendingCount
    {
        get
        {
            var n = 0;
            for (var i = 0; i < Lanes; i++) n += Queues[i].Count + Urgent[i].Count;
            return n;
        }
    }

    // ---- lane stall observation ---------------------------------------------------
    // A cross-proc write is an inter-thread SENT message with no timeout: if the
    // target's owner thread freezes mid-style-change, the lane blocks INSIDE the
    // job and everything queued behind it for ~1/3 of the handle space waits with
    // it. Observing the in-flight job's age is what lets the watchdog notice and
    // route rescues around the wedge.
    public static readonly long[] JobStartMs = new long[Lanes];
    public static readonly IntPtr[] JobHwnd = new IntPtr[Lanes];

    /// <summary>
    /// One gate per window: every cross-process write for a given hwnd runs under it, so
    /// a dim and its undo can never overlap no matter which lane each of them landed on.
    /// That is what makes lane choice a scheduling decision instead of a correctness one.
    /// (Entries are never removed: one object per hwnd seen in a session, ~50 bytes each,
    /// and an hwnd cannot be reused while we still hold a job for it.)
    /// </summary>
    private static readonly ConcurrentDictionary<IntPtr, object> HwndGates = new();

    private static object GateFor(IntPtr hwnd) => HwndGates.GetOrAdd(hwnd, _ => new object());

    /// <summary>Drops the per-hwnd bookkeeping once the window is gone and has no job
    /// queued or running. Without this the gate/state dictionaries grew for the whole
    /// session (one entry per hwnd ever dimmed) and a recycled handle inherited state
    /// from a dead window.</summary>
    public static void Forget(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        if (States.TryGetValue(hwnd, out var st))
        {
            lock (st.Gate)
            {
                if (st.Running || st.Pending.Count > 0) return;
                States.TryRemove(hwnd, out _);
            }
        }
        HwndGates.TryRemove(hwnd, out _);
    }

    /// <summary>Is the write currently in flight for this hwnd stuck for over
    /// <paramref name="ms"/>? Only true while that exact hwnd's job blocks its lane.</summary>
    public static bool IsStalledFor(IntPtr hwnd, int ms = 3000)
    {
        // EVERY lane, not just this window's hash lane.
        //
        // An URGENT post (the first pre-show dim is one) picks whatever lane is idle via
        // PickIdleLane, so the job that wedged is very often NOT on HashLane(hwnd) — and
        // then this returned false forever and the watchdog rescue never ran for exactly
        // the writes that needed it most. Eight reads is nothing next to a rescue that
        // silently never fires.
        var now = Environment.TickCount64;
        for (var lane = 0; lane < Lanes; lane++)
        {
            // double-read the hwnd around the timestamp: a single read can pair the
            // PREVIOUS job's start with the NEXT job's hwnd and call a microsecond-old
            // job "stalled"
            var h = JobHwnd[lane];
            if (h != hwnd) continue;
            var start = Interlocked.Read(ref JobStartMs[lane]);
            if (start != 0 && JobHwnd[lane] == h && now - start > ms) return true;
        }
        return false;
    }

    private static void LaneLoop(int lane)
    {
        while (true)
        {
            Wake[lane].WaitOne();
            while (Urgent[lane].TryDequeue(out var job) || Queues[lane].TryDequeue(out job))
            {
                JobHwnd[lane] = job.Hwnd;
                var gate = GateFor(job.Hwnd);
                var started = Environment.TickCount64;
                var ok = false;
                lock (gate)   // per-window ordering survives the lane choice made in Post
                {
                    started = Environment.TickCount64;
                    Interlocked.Exchange(ref JobStartMs[lane], started);
                    try
                    {
                        ok = job.Kind switch
                        {
                            Op.Hide => WindowDimmer.HideCore(job.Hwnd, job.AllowVisible),
                            Op.Restore => WindowDimmer.RestoreCore(job.Hwnd),
                            Op.LiftTransitions => WindowDimmer.LiftTransitionsCore(job.Hwnd),
                            _ => false,
                        };
                    }
                    catch (Exception ex)
                    {
                        // a lane must survive anything a single job can throw
                        Log.Debug($"cross-proc op {job.Kind} 0x{job.Hwnd:X} failed: {ex.Message}");
                    }
                    Interlocked.Exchange(ref JobStartMs[lane], 0);
                }
                // Congestion vs a slow write: a dim that lands after the window is
                // visible costs an animation, but its UNDO lands behind this same queue
                // and an invisible window for the whole wait. These two numbers are the
                // only way to tell "the lane was blocked by unrelated windows" from
                // "this window's owner refused to pump for a second".
                var waited = started - job.QueuedMs;
                var ran = Environment.TickCount64 - started;
                if (waited + ran > 40)
                {
                    Log.Debug($"lane {lane} {job.Kind} 0x{job.Hwnd:X} wait={waited}ms run={ran}ms ok={ok} "
                              + $"u={(job.Urgent ? 1 : 0)}");
                }
                // The hwnd's next job is dispatched only after this one finished, so
                // FIFO per window is preserved regardless of which lane it picked.
                try
                {
                    job.Done?.Invoke(ok);
                }
                catch (Exception ex)
                {
                    Log.Debug($"cross-proc continuation for 0x{job.Hwnd:X} failed: {ex.Message}");
                }
                finally
                {
                    if (States.TryGetValue(job.Hwnd, out var st))
                    {
                        lock (st.Gate) DispatchLocked(st);
                    }
                }
            }
        }
    }
}
