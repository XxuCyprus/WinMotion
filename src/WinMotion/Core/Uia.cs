using System.Collections.Concurrent;

namespace WinMotion;

/// <summary>
/// Single STA worker for every UI Automation call. UIA was previously invoked from four
/// independent Task.Run sites; concurrent cross-process walks serialised inside the UIA
/// stack and produced multi-hundred-ms stalls. One dedicated thread with a message pump
/// makes every walk sequential, cancellable by timeout and measurable.
/// </summary>
internal static class Uia
{
    private static readonly object Gate = new();
    private static BlockingCollection<Action>? _queue;
    private static int _ownerThreadId;
    private static long _lastPassMs;
    private static long _totalPasses;

    private static void EnsureStarted()
    {
        lock (Gate)
        {
            if (_queue != null) return;
            var q = new BlockingCollection<Action>();
            var thread = new Thread(() => Loop(q))
            {
                IsBackground = true,
                Name = "WinMotion-UIA",
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            _queue = q;
        }
    }

    private static void Loop(BlockingCollection<Action> queue)
    {
        Interlocked.Exchange(ref _ownerThreadId, Environment.CurrentManagedThreadId);
        foreach (var work in queue.GetConsumingEnumerable())
        {
            try { work(); }
            catch (Exception ex) { Log.Debug($"uia worker job failed: {ex.Message}"); }
        }
    }

    public static long LastPassMs => Interlocked.Read(ref _lastPassMs);
    public static long TotalPasses => Interlocked.Read(ref _totalPasses);

    public static T Run<T>(Func<T> work, T fallback, int timeoutMs = 2000)
    {
        EnsureStarted();
        if (Environment.CurrentManagedThreadId == Volatile.Read(ref _ownerThreadId)) return work();
        var result = fallback;
        Exception? error = null;
        using var done = new ManualResetEventSlim(false);
        _queue!.Add(() =>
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
        });
        if (!done.Wait(timeoutMs))
        {
            Log.Error($"uia worker timeout after {timeoutMs}ms");
            return fallback;
        }
        if (error != null) Log.Debug($"uia worker work failed: {error.Message}");
        return result;
    }
}
