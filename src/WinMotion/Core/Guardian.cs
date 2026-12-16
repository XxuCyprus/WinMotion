namespace WinMotion;

/// <summary>
/// The watchdog's watchdog. The watcher thread owns the full-screen overlay and
/// (indirectly, via its message pump) the health of the whole animation system; if it
/// ever wedges — a cross-process call we failed to keep off it, a DWM stall — the user
/// sees a black full-screen ghost and a busy cursor until it un-wedges.
///
/// The guardian is a thread that shares NOTHING with the watcher: no locks, no
/// handles it must pump. It watches a heartbeat timestamp (Interlocked only) and when
/// the heartbeat stalls it performs the three damage-limitation moves that turn a
/// full-screen hang back into "animations are off for a moment":
///
///   1. remove the low-level mouse hook (frees the system's mouse input instantly),
///   2. ShowWindowAsync(SW_HIDE) the overlay (async = safe against a hung owner; the
///      full-screen ghost disappears),
///   3. write a minidump + its own log so the wedge can actually be diagnosed.
///
/// When the heartbeat resumes it re-arms the mouse hook and logs the episode length.
/// </summary>
internal static class Guardian
{
    /// <summary>Watchdog ticks once a second; a normal watcher gap never exceeds a
    /// couple of seconds (a slow DWM call at worst). Beyond 8s it is a wedge.</summary>
    private const long StallThresholdMs = 8000;
    private const int PollMs = 2000;

    private static long _heartbeat = NowMs();
    private static IntPtr _overlay;
    private static ClickTracker? _clicks;
    private static long _stallStart;
    private static bool _dumpTaken;

    /// <summary>
    /// Environment.TickCount64 counts sleep time, so every resume from sleep looked
    /// like a stall (hook unhooked + pointless minidump once per sleep). The unbiased
    /// interrupt time excludes sleep, which is exactly the domain a heartbeat lives in.
    /// </summary>
    private static long NowMs()
    {
        _ = NativeMethods.QueryUnbiasedInterruptTime(out var t);
        return (long)(t / 10_000);
    }

    public static void Touch() => Interlocked.Exchange(ref _heartbeat, NowMs());

    public static void Register(IntPtr overlay, ClickTracker clicks)
    {
        _overlay = overlay;
        _clicks = clicks;
    }

    static Guardian()
    {
        var t = new Thread(Loop)
        {
            IsBackground = true,
            Name = "WinMotion-Guardian",
        };
        t.Start();
    }

    private static void Loop()
    {
        while (true)
        {
            Thread.Sleep(PollMs);
            try
            {
                var last = Interlocked.Read(ref _heartbeat);
                var gap = NowMs() - last;

                if (gap > StallThresholdMs)
                {
                    if (_stallStart == 0)
                    {
                        _stallStart = NowMs();
                        _dumpTaken = false;
                        Note($"WATCHER STALL detected (no heartbeat for {gap}ms) — suspending mouse hook, hiding overlay, restoring dims");
                        try { _clicks?.EmergencyUnhook(); } catch { /* never propagate */ }
                        // A window still held at alpha 0 by the wedged watcher is invisible
                        // with nobody left to restore it. Hand every dim back from this
                        // independent thread; the ledger keeps any hung owner recoverable.
                        try
                        {
                            WindowDimmer.RestoreAllAsync();
                            WindowDimmer.FlushPendingTransitionsAsync();
                            WindowDimmer.FlushWrites(800);
                        }
                        catch { /* never propagate */ }
                        if (_overlay != IntPtr.Zero)
                        {
                            try { _ = NativeMethods.ShowWindowAsync(_overlay, 0 /* SW_HIDE */); }
                            catch { /* never propagate */ }
                        }
                        if (!_dumpTaken) TakeDumpOnDedicatedThread();
                    }
                }
                else if (_stallStart != 0 && gap <= StallThresholdMs)
                {
                    // Recovery is any gap back under the stall threshold, not just under
                    // one poll interval: a watcher that thawed during the poll sleeps was
                    // healthy again but kept its overlay hidden / hook removed forever.
                    var lasted = NowMs() - _stallStart;
                    _stallStart = 0;
                    _dumpTaken = false;
                    Note($"watcher recovered after {lasted}ms — resuming mouse hook and overlay");
                    try { _clicks?.Resume(); } catch { /* never propagate */ }
                    try
                    {
                        if (_overlay != IntPtr.Zero)
                            _ = NativeMethods.ShowWindowAsync(_overlay, NativeMethods.SW_SHOWNOACTIVATE);
                    }
                    catch { /* never propagate */ }
                }
            }
            catch
            {
                // the guardian outlives everything; its own bugs must not kill it
            }
        }
    }

    private static void TakeDumpOnDedicatedThread()
    {
        _dumpTaken = true;
        // MiniDumpWriteDump suspends threads and can itself stall on a lock the wedged
        // thread holds — running it inline would take the guardian (the last line of
        // defense, incl. the recovery re-hook) down with it. Fire-and-forget.
        try
        {
            var t = new Thread(TakeDump) { IsBackground = true, Name = "WinMotion-GuardianDump" };
            t.Start();
        }
        catch { /* out of threads: the stall note already made it to guardian.log */ }
    }

    private static void TakeDump()
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinMotion");
            Directory.CreateDirectory(dir);

            // keep at most two older dumps: the wedge is rare, but each one is the
            // only evidence that explains it
            var old = new DirectoryInfo(dir)
                .EnumerateFiles("watcher-hang-*.dmp")
                .OrderByDescending(f => f.Name)
                .Skip(2)
                .ToList();
            foreach (var f in old) { try { f.Delete(); } catch { } }

            var path = Path.Combine(dir, $"watcher-hang-{DateTime.Now:yyyyMMdd-HHmmss}.dmp");
            using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            var ok = NativeMethods.MiniDumpWriteDump(
                NativeMethods.GetCurrentProcess(),
                (uint)Environment.ProcessId,
                fs.SafeFileHandle.DangerousGetHandle(),
                0x00001000 /* MiniDumpWithThreadInfo */,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            var err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            fs.Flush(true);
            var info = new FileInfo(path);
            if (!ok || !info.Exists || info.Length == 0)
            {
                try { if (info.Exists) info.Delete(); } catch { /* best effort */ }
                Note($"minidump FAILED: ok={ok} err={err} bytes={(info.Exists ? info.Length : 0)}");
            }
            else
            {
                Note($"minidump written: {Path.GetFileName(path)} ({info.Length} bytes, dumpType=0x1000)");
            }
        }
        catch (Exception ex)
        {
            Note($"minidump failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Independent channel on purpose: the main Log's writer thread or its disk gate
    /// may be part of (or a casualty of) the very wedge we are reporting.
    /// </summary>
    private static void Note(string msg)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinMotion");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "guardian.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {msg}{Environment.NewLine}");
        }
        catch { /* nothing left to try */ }
    }
}
