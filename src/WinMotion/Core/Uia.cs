using System.Collections.Concurrent;

namespace WinMotion;

/// <summary>
/// Single STA worker for every UI Automation call. UIA was previously invoked from four
/// independent Task.Run sites; concurrent cross-process walks serialised inside the UIA
/// stack and produced multi-hundred-ms stalls. One dedicated thread with a message pump
/// makes every walk sequential, cancellable by timeout and measurable.
///
/// A UIA call that blocks inside a stalled provider cannot be cancelled. The worker
/// therefore carries a heartbeat: if a job has been running for longer than
/// <see cref="StuckMs"/> the worker is RETIRED (its blocked thread is left to die on its
/// own time) and a fresh STA thread takes over, re-queuing the jobs that were still
/// waiting. Without this one stuck provider turned every later dock click stale for the
/// rest of the session (measured: 7 "uia worker timeout" then all rows expired).
/// </summary>
internal static class Uia
{
    private const long StuckMs = 5000;

    private sealed class Worker
    {
        private readonly object _gate = new();
        private readonly Queue<Action> _high = new();
        private readonly Queue<Action> _low = new();
        private readonly AutoResetEvent _wake = new(false);
        public int OwnerThreadId;
        public long BusySinceMs;
        public volatile bool Retired;

        public Worker()
        {
            var thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "WinMotion-UIA",
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        private void Loop()
        {
            Volatile.Write(ref OwnerThreadId, Environment.CurrentManagedThreadId);
            while (true)
            {
                Action? work = null;
                lock (_gate)
                {
                    // Snapshot / routing work is HIGH; anchor warming and desktop probes are
                    // LOW so a cold desktop lookup can never block the next click decision.
                    if (_high.Count > 0) work = _high.Dequeue();
                    else if (_low.Count > 0) work = _low.Dequeue();
                }
                if (work == null)
                {
                    if (Retired) return;
                    try { _wake.WaitOne(); } catch { return; }
                    continue;
                }
                Interlocked.Exchange(ref BusySinceMs, Environment.TickCount64);
                try { work(); }
                catch (Exception ex) { Log.Debug($"uia worker job failed: {ex.Message}"); }
                finally { Interlocked.Exchange(ref BusySinceMs, 0); }
                if (Retired) return;
            }
        }

        public void Enqueue(Action work, bool highPriority)
        {
            lock (_gate) (highPriority ? _high : _low).Enqueue(work);
            _wake.Set();
        }

        public bool Stuck(long nowMs)
        {
            var since = Interlocked.Read(ref BusySinceMs);
            return !Retired && since > 0 && nowMs - since > StuckMs;
        }

        /// <summary>Drains the jobs that never started so the replacement worker can run
        /// them; the job that IS stuck stays on this thread (it cannot be cancelled).</summary>
        public List<Action> DrainForReplacement()
        {
            var pending = new List<Action>();
            lock (_gate)
            {
                while (_high.Count > 0) pending.Add(_high.Dequeue());
                while (_low.Count > 0) pending.Add(_low.Dequeue());
            }
            Retired = true;
            try { _wake.Set(); } catch { /* disposed never happens */ }
            return pending;
        }
    }

    private static readonly object Gate = new();
    private static Worker? _worker;
    private static long _lastPassMs;
    private static long _totalPasses;
    private static long _workerRetirements;

    public static long Retirements => Interlocked.Read(ref _workerRetirements);

    private static Worker CurrentWorker()
    {
        List<Action>? carry = null;
        Worker fresh;
        lock (Gate)
        {
            var now = Environment.TickCount64;
            if (_worker != null && _worker.Stuck(now))
            {
                // A UIA call cannot be cancelled; abandon the blocked thread, start a fresh
                // STA thread and hand it the jobs that were queued behind the stuck one.
                Interlocked.Increment(ref _workerRetirements);
                Log.Error($"uia worker stuck >{StuckMs}ms — retiring it and starting a fresh STA thread");
                carry = _worker.DrainForReplacement();
                _worker = null;
            }
            if (_worker == null)
            {
                _worker = new Worker();
                if (carry is { Count: > 0 })
                    foreach (var job in carry) _worker.Enqueue(job, highPriority: true);
            }
            fresh = _worker;
        }
        return fresh;
    }

    public static void Post(Action work, bool highPriority = true)
    {
        CurrentWorker().Enqueue(work, highPriority);
    }

    public static long LastPassMs => Interlocked.Read(ref _lastPassMs);
    public static long TotalPasses => Interlocked.Read(ref _totalPasses);

    public static T Run<T>(Func<T> work, T fallback, int timeoutMs = 2000, bool highPriority = true)
    {
        var worker = CurrentWorker();
        if (Environment.CurrentManagedThreadId == Volatile.Read(ref worker.OwnerThreadId)) return work();
        var result = fallback;
        Exception? error = null;
        using var done = new ManualResetEventSlim(false);
        worker.Enqueue(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try { result = work(); }
            catch (Exception ex) { error = ex; }
            finally
            {
                Interlocked.Exchange(ref _lastPassMs, sw.ElapsedMilliseconds);
                Interlocked.Increment(ref _totalPasses);
                done.Set();
            }
        }, highPriority);
        if (!done.Wait(timeoutMs))
        {
            Log.Error($"uia worker timeout after {timeoutMs}ms");
            return fallback;
        }
        if (error != null) Log.Debug($"uia worker work failed: {error.Message}");
        return result;
    }
}
