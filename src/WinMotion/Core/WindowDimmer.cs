using System.Collections.Concurrent;
using System.Text.Json;

namespace WinMotion;

/// <summary>
/// Cross-process "hide a window for its animation". Two modes:
///
///  - add: the window has no layered style — we swap WS_EX_LAYERED in with a
///    near-invisible alpha (4/255: still composed, still available to DWM thumbnails,
///    apps keep rendering) and restore the exact original extended style afterwards.
///  - borrow: the window ALREADY has WS_EX_LAYERED (many modern apps create it that
///    way). We drive its alpha directly via SetLayeredWindowAttributes and restore the
///    FULL layered attribute set (colour key, flags AND alpha) afterwards.
///
/// Every method that writes to another process's window is asynchronous: it posts onto
/// a <see cref="CrossProc"/> lane and returns at once (see that class for why). The
/// *Core methods are the synchronous bodies and must only run on a sender lane.
///
/// Because the dim lives in the TARGET window's own state, a crash of WinMotion would
/// leave windows invisible — the dim ledger is persisted on every change and
/// RecoverFromDisk() undoes leftovers at startup.
///
/// HWND values are recycled, so the ledger also stores an identity fingerprint
/// (process id + window class). Recovery only touches a handle whose fingerprint still
/// matches; anything else is treated as a different window and left alone.
/// </summary>
internal static class WindowDimmer
{
    private sealed class Saved
    {
        public required long ExStyle;
        /// <summary>Only written on a sender lane under the per-hwnd single-flight fence,
        /// and only read by the same lane (RestoreStyle's defer path) or via DimmedAt.
        /// 64-bit on x64 is atomic; no interlock needed for a diagnostic timestamp.</summary>
        public required long AtMs;
        public required bool AddedLayered;
        public required byte SavedAlpha;
        public required uint SavedCrKey;
        public required uint SavedFlags;
        /// <summary>Identity taken at Hide time; a recycled HWND that no longer matches
        /// must never be restored with this snapshot (it would write window A's style
        /// into window B). Same discipline as the persisted ledger.</summary>
        public required uint Pid;
        public required string Class;

        /// <summary>
        /// True from "this entry is in the ledger" until "the alpha write COMPLETED".
        ///
        /// The ledger is written AHEAD of the cross-process call (that is what makes it
        /// crash-recoverable), so for a short but real interval the dictionary contains
        /// an entry for a window that is still fully opaque. Any reader that treats the
        /// entry as proof of a dark window can therefore start an animation over a
        /// visible one — the exact "real window appears, disappears, copy flies in"
        /// frame that pure-first exists to prevent. Volatile: written on a sender lane,
        /// read from the watcher.
        /// </summary>
        public volatile bool Writing;

        /// <summary>
        /// TickCount64 at which the alpha write was CONFIRMED (0 = not yet). This is the
        /// only timestamp that may be compared with a SHOW event's dwmsEventTime:
        /// <see cref="AtMs"/> is the write's START, so a write that spent 30ms in a
        /// cross-process call would otherwise look like it landed 30ms earlier than it
        /// did — classifying a late dim as a clean take-over.
        /// </summary>
        public long ReadyMs;
    }

    private sealed record PersistedDim(
        long Hwnd,
        long ExStyle,
        bool AddedLayered,
        byte SavedAlpha,
        uint CrKey,
        uint Flags,
        uint Pid,
        string Class);

    private static string StatePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinMotion", "dim-state.json");

    private static readonly ConcurrentDictionary<IntPtr, Saved> Dimmed = new();

    /// <summary>
    /// Windows currently mid-Hide on a lane. A second Hide on the same window during
    /// that window used to interleave with the first: both read the "original" style,
    /// both wrote the ledger, last writer wins — the loser's Saved (e.g. the real
    /// original alpha 128) was silently lost, and restoring from the winner put the
    /// window at alpha 4 = permanently invisible. Lanes already serialize per window;
    /// this fence also covers direct core callers (probe).
    /// </summary>
    private static readonly ConcurrentDictionary<IntPtr, byte> HideInProgress = new();

    /// <summary>
    /// Windows whose transition suppression must be lifted AFTER the flying copy is gone.
    /// DWMWA_TRANSITIONS_FORCEDISABLED must not be cleared while we hand the window
    /// back: the moment DWM may animate it again it plays a show/restore transition for
    /// a window that is already on screen — a visible flash right at the hand-over.
    /// </summary>
    private static readonly ConcurrentDictionary<IntPtr, long> PendingTransitionRestore = new();

    private const long TransitionRestoreDelayMs = 400;

    /// <summary>
    /// How invisible a dimmed window is. This MUST be 0: at 4/255 the real window is
    /// faintly visible on a dark background, and users saw exactly that — "先出现一个
    /// 半透明的、已经完全打开的窗口，然后小窗口才飞过来把它盖住". A layered window at
    /// alpha 0 is still composed and still updates its redirection surface, so the DWM
    /// thumbnail keeps working (verified by the six-window regression: every flight's
    /// copy shows live content).
    /// </summary>
    private const byte DimAlpha = 0;

    // ------------------------------------------------------------ async surface

    /// <summary>
    /// Dim a window on a sender lane. The result arrives in <paramref name="done"/>
    /// (sender thread) — decisions that must be made NOW use the cheap predicates
    /// (IsDimmed / IsHideInProgress) instead of waiting.
    /// </summary>
    /// <summary>Dim before the window's first composition (CREATE-time). Refused if
    /// the write lands after the window reached the screen — that late write is the
    /// one-frame blink-out flash. Cloaked UWP hosts pass (pre-show, not on screen).</summary>
    public static void HideAsyncPreShow(IntPtr hwnd, Action<bool>? done = null, bool urgent = false)
        => CrossProc.Post(hwnd, CrossProc.Op.Hide, done, urgent: urgent);

    /// <summary>Dim a window that is already on screen (SHOW takeover, minimize dim).
    /// Caller discipline: the takeover budget MUST be re-checked at landing. Two
    /// named methods instead of one bool — a forgotten flag here once silently killed
    /// every slow-start takeover (adversarial round 3, P0).</summary>
    public static void HideAsyncOnScreen(IntPtr hwnd, Action<bool>? done = null)
        => CrossProc.Post(hwnd, CrossProc.Op.Hide, done, allowVisible: true);

    public static void RestoreAsync(IntPtr hwnd, Action<bool>? done = null)
    {
        // POST only. If this hwnd's lane is wedged inside a frozen owner the posted
        // restore sits behind the wedge forever — the watchdog's leak sweep notices
        // (dim age keeps growing) and escalates to RescueRestore instead.
        CrossProc.Post(hwnd, CrossProc.Op.Restore, done);
    }


    /// <summary>
    /// Lane-independent rescue for a window whose lane is wedged inside a frozen
    /// owner. Bounded fire-and-forget thread (≤4, like the guardian's dump thread):
    /// the rescue writes may block on the SAME frozen owner — that is the point,
    /// they land when the owner thaws. All writes for one hwnd serialize on the
    /// owner's thread, so after a thaw they land in a definite order; the loop keeps
    /// verifying the OBSERVED state and redoing the restore until it sticks. An
    /// alpha of 4 with no ledger entry can only be our own wedged dim landing late —
    /// resetting it to 255 leaves the app's own layering (if any) intact.
    ///
    /// Slots carry a heartbeat: a rescue blocked forever inside a no-timeout SENT
    /// message stops beating, and its slot is reclaimed after 20s — four permanently
    /// frozen owners can no longer disable the rescue channel for everyone else.
    /// </summary>
    private static readonly long[] RescueBeat = new long[4];
    private const long RescueSlotStaleMs = 20_000;

    /// <summary>What a failure-path restore actually achieved.</summary>
    public enum RestoreOutcome
    {
        /// <summary>Proven visible: no alpha of ours is left, so the copy may go.</summary>
        Restored,
        /// <summary>Still invisible. Uncovering now would show the user an empty screen.</summary>
        StillHidden,
        /// <summary>The read-back itself failed. Not knowing is NOT the same as safe.</summary>
        Unknown,
    }

    /// <summary>
    /// Failure-path restore: put the window back to full opacity and PROVE it, right here,
    /// synchronously. Only used where something already went wrong and the alternative is
    /// a window the user cannot see.
    ///
    /// Every other restore path is "fire the request, trust it, move on" because it runs in
    /// the middle of an animation where a stall would be felt. This one is the opposite
    /// trade: it is allowed to spend a few hundred microseconds verifying, because the
    /// caller is about to REMOVE the copy that is currently the only visible thing.
    ///
    /// Returns <see cref="RestoreOutcome.Restored"/> only when the window is PROVEN
    /// visible. It used to return true when the read-back merely failed, which let the
    /// caller remove the only visible copy on top of a window nobody could see — and it
    /// also returned Restored for any window without WS_EX_LAYERED even while that window
    /// was hidden or still iconic, which is the same mistake in a different disguise.
    ///
    /// CALLER CONTRACT: this can block for as long as the target process stalls its UI
    /// thread (the write is a synchronous cross-process message, pre-checked with
    /// IsHungAppWindow only). Never call it on the watcher thread unless the lane is
    /// already known wedged — `CrossProc.IsStalledFor` is that test. The landing rescue is
    /// the one caller that needs the verdict synchronously, and it is a failure path.
    /// </summary>
    public static RestoreOutcome ForceRestoreAndVerify(IntPtr hwnd)
    {
        if (!NativeMethods.IsWindow(hwnd)) return RestoreOutcome.Restored; // nothing left to restore
        try { RestoreCore(hwnd); } catch (Exception ex) { Log.Debug($"force restore 0x{hwnd:X}: {ex.Message}"); }

        // A window at alpha <= 8 that we no longer have a ledger entry for can only be our
        // own residue landing late (same rule RescueRestore uses). Anything brighter is the
        // application's own choice and must not be touched.
        //
        // The ledger check is not decoration. Two things go wrong without it:
        //   · a BORROW window whose saved alpha was itself tiny (an app that fades in from
        //     0) has a VALID entry, and stomping it to 255 fights RestoreCore;
        //   · an hwnd can be recycled between our dim and this rescue, in which case the
        //     current owner is a different window and alpha is none of our business.
        // A recyclable entry is dropped (PruneIfRecycled) instead of being acted on.
        try
        {
            var hadEntry = Dimmed.TryGetValue(hwnd, out var savedForCheck);
            if (hadEntry && savedForCheck is not null && !SavedMatches(hwnd, savedForCheck))
                PruneIfRecycled(hwnd, savedForCheck);   // recycled: entry gone, alpha untouched
            if ((!hadEntry || savedForCheck is null)
                && NativeMethods.GetLayeredWindowAttributes(hwnd, out _, out var alpha, out var flags)
                && (flags & NativeMethods.LWA_ALPHA) != 0 && alpha <= 8)
            {
                NativeMethods.SetLayeredWindowAttributes(hwnd, 0, 255, NativeMethods.LWA_ALPHA);
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"force restore 0x{hwnd:X}: alpha write failed: {ex.Message}");
        }

        try
        {
            // VISIBILITY AND ALPHA ARE TWO INDEPENDENT AXES, and this function had only ever
            // checked the second one. Everything below proves "no alpha of ours is left on
            // it"; none of it proves the window is ON SCREEN. A window with no
            // WS_EX_LAYERED — i.e. every ordinary app — that is still hidden (or still
            // iconic, because the shell has not processed our queued restore yet) took the
            // "not layered ⇒ Restored" branch and was declared proven-visible.
            //
            // The landing rescue believes that verdict: it drops the only visible copy and
            // stops retrying. Measured on an Electron window whose queue was draining:
            // `reveal … still not visible after 6 restores` →
            // rescue → ONE attempt, no retry line, copy gone, desktop visible for a second —
            // and when the app finally painted, its window was at the old band position with
            // nobody left to raise it. That is the whole "闪现 + 层级不对 + 跳出来" report.
            if (!NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd))
            {
                Log.Debug($"force restore 0x{hwnd:X}: alpha is clear but the window is "
                          + $"not on screen (visible={NativeMethods.IsWindowVisible(hwnd)} "
                          + $"iconic={NativeMethods.IsIconic(hwnd)}) → STILL HIDDEN");
                return RestoreOutcome.StillHidden;
            }

            // "Not layered" is a proof, not a guess: an unlayered window cannot carry our
            // alpha. "Layered but unreadable" is the opposite — that is Unknown, and the
            // caller must keep its copy up.
            var ex2 = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
            if ((ex2 & NativeMethods.WS_EX_LAYERED) == 0) return RestoreOutcome.Restored;
            if (!NativeMethods.GetLayeredWindowAttributes(hwnd, out _, out var a, out var f))
            {
                Log.Debug($"force restore 0x{hwnd:X}: layered but attributes unreadable → UNKNOWN");
                return RestoreOutcome.Unknown;
            }
            var visible = (f & NativeMethods.LWA_ALPHA) == 0 || a > 8;
            Log.Debug($"force restore 0x{hwnd:X}: layered alpha={a} flags=0x{f:X} → {(visible ? "visible" : "STILL HIDDEN")}");
            return visible ? RestoreOutcome.Restored : RestoreOutcome.StillHidden;
        }
        catch (Exception ex)
        {
            Log.Debug($"force restore 0x{hwnd:X}: read-back threw: {ex.Message}");
            return RestoreOutcome.Unknown;
        }
    }

    public static void RescueRestore(IntPtr hwnd)
    {
        var now = Environment.TickCount64;
        for (var slot = 0; slot < RescueBeat.Length; slot++)
        {
            var beat = Interlocked.Read(ref RescueBeat[slot]);
            var free = beat == 0 || now - beat > RescueSlotStaleMs;
            if (!free || Interlocked.CompareExchange(ref RescueBeat[slot], now, beat) != beat) continue;
            try
            {
                var s = slot;
                var claim = now; // this generation's slot value — every later write CASes
                var t = new Thread(() =>
                {
                    try
                    {
                        var deadline = Environment.TickCount64 + 25_000;
                        var ledgerClaimed = false;
                        while (Environment.TickCount64 < deadline && NativeMethods.IsWindow(hwnd))
                        {
                            // heartbeat with CAS: a watchdog-recycled slot now belongs to
                            // a newer rescue — this stale thread exits, never clobbers
                            var nb = Environment.TickCount64;
                            if (Interlocked.CompareExchange(ref RescueBeat[s], nb, claim) != claim) break;
                            claim = nb;
                            // claim the ledger ONCE: re-running TryRemove+persist every
                            // 250ms made the disk ledger flip-flop for the whole freeze —
                            // a hard kill in a "clean" instant then lost the dim forever
                            if (!ledgerClaimed && Dimmed.ContainsKey(hwnd))
                            {
                                RestoreCore(hwnd);
                                ledgerClaimed = true;
                            }
                            else if (!Dimmed.ContainsKey(hwnd)
                                     && NativeMethods.GetLayeredWindowAttributes(hwnd, out var crKey, out var alpha, out var flags)
                                     && alpha <= 8) // only OUR residue is this dark — an app's own
                                                    // 128-alpha window must never be stomped to 255
                            {
                                // pass through the app's own colour key and flags; alpha only
                                _ = NativeMethods.SetLayeredWindowAttributes(hwnd, crKey, 255, flags);
                            }
                            else break; // landed, or hung-owner re-add: the watchdog's posted
                                        // restore finishes when the owner thaws
                            Thread.Sleep(250);
                        }
                        Log.Debug($"rescue 0x{hwnd:X}: done (ledger={Dimmed.ContainsKey(hwnd)})");
                    }
                    catch (Exception ex) { Log.Debug($"rescue 0x{hwnd:X} failed: {ex.Message}"); }
                    finally { Interlocked.CompareExchange(ref RescueBeat[s], 0, claim); }
                })
                { IsBackground = true, Name = "WinMotion-Rescue" };
                t.Start();
                return;
            }
            catch
            {
                Interlocked.Exchange(ref RescueBeat[slot], 0); // out of threads — leak sweep retries
                return;
            }
        }
        // every slot busy and fresh: too many frozen owners right now — the leak
        // sweep retries next tick
    }

    public static void LiftTransitionsAsync(IntPtr hwnd)
        => CrossProc.Post(hwnd, CrossProc.Op.LiftTransitions);

    /// <summary>
    /// Give every dimmed window its style back, off-thread. Disable/exit/crash path:
    /// a hung target can no longer stall the caller — the window's own lane may take
    /// a while, but the ledger on disk keeps the dim until it truly lands, which is
    /// exactly what RecoverFromDisk exists to finish.
    /// </summary>
    public static void RestoreAllAsync()
    {
        foreach (var hwnd in Dimmed.Keys.ToArray())
            CrossProc.Post(hwnd, CrossProc.Op.Restore);
        FlushPendingTransitionsAsync();
    }

    /// <summary>Lifts EVERY pending transition suppression immediately, off-thread.</summary>
    public static void FlushPendingTransitionsAsync()
    {
        if (PendingTransitionRestore.IsEmpty) return;
        foreach (var (hwnd, _) in PendingTransitionRestore.ToArray())
        {
            if (!PendingTransitionRestore.TryRemove(hwnd, out _)) continue;
            CrossProc.Post(hwnd, CrossProc.Op.LiftTransitions);
        }
    }

    // ---------------------------------------------------------- sync predicates

    public static bool IsDimmed(IntPtr hwnd) => Dimmed.ContainsKey(hwnd);

    /// <summary>
    /// The only predicate a SHOW decision may use: the entry exists AND its alpha write
    /// has COMPLETED. <see cref="IsDimmed"/> is not enough — a write-ahead entry is
    /// visible to readers before the window is actually dark.
    /// </summary>
    public static bool IsReady(IntPtr hwnd)
        => Dimmed.TryGetValue(hwnd, out var s) && !s.Writing && s.ReadyMs != 0;

    /// <summary>When the alpha write was confirmed. Compare THIS with dwmsEventTime.</summary>
    public static long ReadyAt(IntPtr hwnd) => Dimmed.TryGetValue(hwnd, out var s) ? s.ReadyMs : 0;

    /// <summary>A ledger entry exists but its write has not completed yet.</summary>
    public static bool IsWriting(IntPtr hwnd) => Dimmed.TryGetValue(hwnd, out var s) && s.Writing;

    /// <summary>True while at least one dim is still held (exit-path retry loop).</summary>
    public static bool HasDimmed => !Dimmed.IsEmpty;

    /// <summary>Snapshot of currently-held hwnds (watchdog sweep for dims that have
    /// no WindowRecord — crash-recovery restores and probe windows).</summary>
    public static IEnumerable<IntPtr> DimmedKeys => Dimmed.Keys;

    public static long DimmedAt(IntPtr hwnd) => Dimmed.TryGetValue(hwnd, out var s) ? s.AtMs : 0;

    /// <summary>True while a Hide for this window is queued or mid-write on its lane.</summary>
    public static bool IsHideInProgress(IntPtr hwnd) => HideInProgress.ContainsKey(hwnd);

    /// <summary>
    /// Start-up sweep for windows that a previous session (or a crashed run) left
    /// stranded at alpha 0. Narrow on purpose: only VISIBLE, not-iconic, TITLED
    /// top-level windows — an application's own window always has a caption, while the
    /// helper windows that legitimately sit at alpha 0 (IME candidate, VS Code's 1px
    /// mouse hider, document hosts) do not.
    /// </summary>
    public static int RepairStrandedAtStartup()
    {
        var repaired = 0;
        try
        {
            _ = NativeMethods.EnumWindows((h, lParam) =>
            {
                try
                {
                    if (Dimmed.ContainsKey(h)) return true;
                    if (!NativeMethods.IsWindowVisible(h) || NativeMethods.IsIconic(h)) return true;
                    if (NativeMethods.GetClassName(h).Length == 0) return true;
                    if (NativeMethods.GetTitle(h).Length == 0) return true;   // no caption: not an app window
                    if ((NativeMethods.GetWindowLong(h, NativeMethods.GWL_EXSTYLE)
                         & NativeMethods.WS_EX_LAYERED) == 0) return true;
                    if (!NativeMethods.GetLayeredWindowAttributes(h, out var crKey, out var alpha, out var flags))
                        return true;
                    if ((flags & NativeMethods.LWA_ALPHA) == 0 || alpha > 8) return true;
                    _ = NativeMethods.SetLayeredWindowAttributes(h, crKey, 255, flags);
                    repaired++;
                    Log.Info($"start-up: released a stranded dim on 0x{h:X} "
                             + $"[{NativeMethods.GetClassName(h)}] '{NativeMethods.GetTitle(h)}' (alpha {alpha} → 255)");
                }
                catch { /* a dead hwnd mid-walk must not stop the sweep */ }
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception ex) { Log.Debug($"start-up stranded sweep failed: {ex.Message}"); }
        return repaired;
    }

    /// <summary>
    /// Makes one window visible again if it is stranded at an invisible alpha that we do
    /// not own. Called right before a gesture that is about to hand a window back to the
    /// user: "the restore animation could not run" must never mean "and the window stays
    /// invisible".
    /// </summary>
    public static bool RepairIfStranded(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || Dimmed.ContainsKey(hwnd)) return false;
        if (!NativeMethods.IsWindow(hwnd)) return false;
        var ex = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
        if ((ex & NativeMethods.WS_EX_LAYERED) == 0) return false;
        if (!NativeMethods.GetLayeredWindowAttributes(hwnd, out var crKey, out var alpha, out var flags))
            return false;
        // Only a fully invisible stranded window is repaired. alpha <= 8 also matched
        // apps' own fade-ins and HUDs (a 5%-opaque overlay is a designed state, not a
        // leak), so the narrow condition is exactly zero.
        if ((flags & NativeMethods.LWA_ALPHA) == 0 || alpha != 0) return false;
        _ = NativeMethods.SetLayeredWindowAttributes(hwnd, crKey, 255, flags);
        Log.Info($"repaired a stranded dim on 0x{hwnd:X} (alpha {alpha} → 255) before showing it");
        return true;
    }

    // ------------------------------------------------------------- sync bookkeeping

    /// <summary>
    /// Drops a ledger entry whose window no longer matches the identity it was dimmed
    /// under (HWND recycled after a lost DESTROY event). Restoring from a foreign
    /// snapshot would write window A's ExStyle into unrelated window B.
    /// </summary>
    public static void PruneIfForeign(IntPtr hwnd)
    {
        if (!Dimmed.TryGetValue(hwnd, out var saved)) return;
        var (pid, cls) = Fingerprint(hwnd);
        // an UNREADABLE live fingerprint (pid 0 / empty class) must mean "keep": dropping
        // the entry without restoring would strand the window at alpha 4 with no ledger
        // entry — invisible to every watchdog. Only a complete, differing fingerprint
        // proves recycling.
        if (pid == 0 || string.IsNullOrEmpty(cls)) return;
        if (WindowIdentity.Matches(saved.Pid, saved.Class, pid, cls)) return;
        Log.Debug($"dim ledger 0x{hwnd:X}: hwnd recycled out from under us — entry dropped, alpha handed back");
        Dimmed.TryRemove(hwnd, out _);
        EnqueuePersist();
        // The foreign fingerprint is proof the write went to a DIFFERENT window than the
        // one this snapshot describes — and that window may be carrying our alpha with no
        // entry left to restore it (the entry is gone as of the line above). Nothing else
        // can find it: the watchdog walks records and ledger entries, and this handle is
        // now in neither. Hand it back visible. RepairIfStranded is narrow by construction
        // (per-pixel layering and alpha > 8 are refused), so an app's own fade survives.
        RepairIfStranded(hwnd);
    }

    /// <summary>Set by the orchestrator: true while this window has an active flight or
    /// landing that owns its dim. The global exception handler uses it to restore only
    /// ORPHANED dims instead of tearing every running animation down.</summary>
    public static volatile Func<IntPtr, bool>? ActiveProbe;

    public static void RestoreOrphansAsync()
    {
        foreach (var hwnd in Dimmed.Keys)
        {
            var probe = ActiveProbe;
            if (probe != null && probe(hwnd)) continue;
            RestoreAsync(hwnd);
        }
    }

    /// <summary>Drop entries for windows that no longer exist (in-memory + persist only).</summary>
    public static void CleanupDead()
    {
        var removed = false;
        foreach (var hwnd in Dimmed.Keys)
        {
            if (NativeMethods.IsWindow(hwnd)) continue;
            Dimmed.TryRemove(hwnd, out _);
            removed = true;
        }
        if (removed) EnqueuePersist();
        // the refuse log is added to on every late-write refusal and was never
        // pruned — one entry per refused hwnd for the life of the process
        if (!RefuseLogged.IsEmpty)
            foreach (var hwnd in RefuseLogged.Keys)
                if (!NativeMethods.IsWindow(hwnd)) RefuseLogged.TryRemove(hwnd, out _);
    }

    // --------------------------------------------------- sender-lane cores

    /// <summary>Sender lane only. Must never be called from the watcher thread.</summary>
    internal static bool HideCore(IntPtr hwnd, bool allowVisible)
    {
        if (Dimmed.ContainsKey(hwnd)) return true; // already hidden by us
        if (HideInProgress.ContainsKey(hwnd)) return false; // another Hide owns this window
        if (!NativeMethods.IsWindow(hwnd)) return false;
        if (!HideInProgress.TryAdd(hwnd, 0)) return false;
        try
        {
            return HideSingleFlight(hwnd, allowVisible);
        }
        finally
        {
            HideInProgress.TryRemove(hwnd, out _);
        }
    }

    private static readonly ConcurrentDictionary<IntPtr, byte> RefuseLogged = new();

    private static bool HideSingleFlight(IntPtr hwnd, bool allowVisible)
    {
        if (Dimmed.ContainsKey(hwnd)) return true; // re-check inside the single-flight
        // NOTE: visibility is intentionally not required at POST time — the whole point
        // of dimming at CREATE time is to be invisible before the window ever shows.
        // But a write that LANDS after the window is already on screen (lane congestion,
        // owner stall, retries) dims a visible window for a frame or two — the blink-out
        // flash. Refuse it unless the caller explicitly dimmed a shown window (SHOW
        // takeover paths re-check their takeover budget at landing; minimize dim owns
        // the window). Cloaked-but-"visible" UWP hosts are pre-show, not on screen.
        if (NativeMethods.IsWindowVisible(hwnd) && !allowVisible
            && !MotionOrchestrator.IsCloaked(hwnd))
        {
            if (RefuseLogged.TryAdd(hwnd, 0))
                Log.Debug($"dim skipped 0x{hwnd:X}: window already on screen (late write)");
            return false;
        }
        // We are on a sender lane, so even a genuinely frozen target can only stall
        // this lane — but skipping a hung window avoids that stall for free, so keep
        // asking the OS for its own verdict (a window that has not pumped for ~5s).
        if (NativeMethods.IsHungAppWindow(hwnd))
        {
            Log.Debug($"dim skipped 0x{hwnd:X}: owner thread is hung");
            return false;
        }

        // The owner may still be inside CreateWindowEx, where a synchronous style write
        // blocks for hundreds of ms (measured 1000ms on an explorer helper) and stalls
        // every window queued behind it. Probe with a 20ms WM_NULL first; if the owner
        // does not answer, skip this attempt and let the caller's backoff retry.
        if (NativeMethods.SendMessageTimeoutW(hwnd, 0 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero,
                NativeMethods.SMTO_NORMAL | NativeMethods.SMTO_ABORTIFHUNG, 20, out _) == IntPtr.Zero)
        {
            if (RefuseLogged.TryAdd(hwnd, 0))
                Log.Debug($"dim skipped 0x{hwnd:X}: owner did not answer WM_NULL within 20ms");
            return false;
        }

        var (pid, cls) = Fingerprint(hwnd);
        var ex = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
        var alreadyLayered = (ex & NativeMethods.WS_EX_LAYERED) != 0;

        // write-ahead ledger: the snapshot is durable BEFORE the first cross-process
        // write. A crash between write and the old post-write persist left a permanent
        // alpha-4 window no recovery knew about; recovering an entry that was persisted
        // but never written just restores a window to exactly what it already has.
        var saved = new Saved
        {
            ExStyle = ex,
            AtMs = Environment.TickCount64,
            AddedLayered = !alreadyLayered,
            SavedAlpha = 255,
            SavedCrKey = 0,
            SavedFlags = NativeMethods.LWA_ALPHA,
            Pid = pid,
            Class = cls,
        };

        if (alreadyLayered)
        {
            // Borrow the app's own layering: remember every layered attribute, not just
            // the alpha. A layered window whose attributes cannot even be READ is
            // per-pixel (UpdateLayeredWindow-driven): refusing outright is the only
            // safe move — driving its alpha would permanently break the app's own ULW
            // rendering, and no restore path can bring that mode back.
            if (!NativeMethods.GetLayeredWindowAttributes(hwnd, out var crKey, out var prevAlpha, out var flags))
                return false;
            saved.SavedAlpha = prevAlpha;
            saved.SavedCrKey = crKey;
            saved.SavedFlags = flags;
            saved.Writing = true;   // set BEFORE the entry becomes readable
            Dimmed[hwnd] = saved;
            if (!EnqueuePersist(sync: true, hwnd)) // WAL: durable before the first borrow-mode write
            {
                Dimmed.TryRemove(hwnd, out _);
                return false;   // no recovery record ⇒ do not touch the window
            }
            if (!allowVisible && NativeMethods.IsWindowVisible(hwnd) && !MotionOrchestrator.IsCloaked(hwnd))
            {
                // The window became visible between the pre-check and the write: never
                // write alpha 0 on an on-screen window. Hand the ledger back untouched.
                Dimmed.TryRemove(hwnd, out _);
                EnqueuePersist();
                return false;
            }
            if (!NativeMethods.SetLayeredWindowAttributes(hwnd, 0, DimAlpha, NativeMethods.LWA_ALPHA))
            {
                Dimmed.TryRemove(hwnd, out _);
                EnqueuePersist();
                return false;
            }
            SetTransitions(hwnd, disable: true);
            // Only now is the window actually dark. Stamping this AFTER the write (and
            // not at ledger time) is what makes the SHOW comparison honest.
            saved.ReadyMs = Environment.TickCount64;
            saved.Writing = false;
            return !UndoIfVisibleNow(hwnd, allowVisible);
        }

        saved.Writing = true;
        Dimmed[hwnd] = saved;
        var ledgerAt = Environment.TickCount64;
        if (!EnqueuePersist(sync: true, hwnd)) // WAL: durable before the style write
        {
            Dimmed.TryRemove(hwnd, out _);
            return false;   // no recovery record ⇒ do not touch the window
        }
        var ledgerMs = Environment.TickCount64 - ledgerAt;
        var styleAt = Environment.TickCount64;
        var previous = NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE, ex | NativeMethods.WS_EX_LAYERED);
        var writeErr = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
        var styleMs = Environment.TickCount64 - styleAt;
        // Where does a lane's time actually go? The retry budget is set by this answer:
        // if the WAL write dominates, the fix is batching; if SetWindowLong does, only
        // fewer attempts help. Guessing produced two wrong tunings already.
        if (ledgerMs + styleMs >= 100)
            Log.Info($"dim slow 0x{hwnd:X} [{cls}]: ledger={ledgerMs}ms setWindowLong={styleMs}ms");
        var now = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
        if ((now & NativeMethods.WS_EX_LAYERED) == 0)
        {
            Dimmed.TryRemove(hwnd, out _);
            EnqueuePersist();
            if (RefuseLogged.TryAdd(hwnd, 0))
                Log.Debug($"dim refused 0x{hwnd:X}: WS_EX_LAYERED rejected "
                          + $"(before=0x{ex:X} prev=0x{previous.ToInt64():X} now=0x{now:X} err={writeErr})");
            return false; // refused (UIPI etc.)
        }

        // The visibility check is not atomic with SetWindowLongPtr (30-390ms measured on
        // a busy cold start): the window can become visible INSIDE the style write. Check
        // again before writing alpha 0 and undo ONLY the layered bit, never alpha.
        if (!allowVisible && NativeMethods.IsWindowVisible(hwnd) && !MotionOrchestrator.IsCloaked(hwnd))
        {
            Log.Debug($"dim 0x{hwnd:X}: became visible during the style write — layered bit removed, alpha never written");
            NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE, ex);
            Dimmed.TryRemove(hwnd, out _);
            EnqueuePersist();
            Interlocked.Increment(ref _visibleUndone);
            return false;
        }
        if (!NativeMethods.SetLayeredWindowAttributes(hwnd, 0, DimAlpha, NativeMethods.LWA_ALPHA))
        {
            Log.Debug($"dim refused 0x{hwnd:X}: alpha rejected (err={System.Runtime.InteropServices.Marshal.GetLastWin32Error()})");
            NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE, ex);
            Dimmed.TryRemove(hwnd, out _);
            EnqueuePersist();
            return false;
        }

        SetTransitions(hwnd, disable: true);
        saved.ReadyMs = Environment.TickCount64;
        saved.Writing = false;
        return !UndoIfVisibleNow(hwnd, allowVisible);
    }

    /// <summary>
    /// Sender lane only. The visibility check at the TOP of the write is not atomic with
    /// the write itself: SetWindowLongPtr is a synchronous inter-thread message that this
    /// log measured at 30-390ms on a busy cold start, and the window can become visible
    /// INSIDE it. Dimming a window the user can already see is the one thing this tool
    /// must never do — but the cure is not to hand it to the watcher, because that restore
    /// queues behind this lane (measured 100-700ms) and the user gets "vanishes, then a
    /// beat of nothing, then reappears".
    ///
    /// Undoing HERE costs one extra style write on a lane that is already blocked by this
    /// window, and lands microseconds after the dim — usually inside the same composition
    /// interval, so the dimmed frame is never composited at all. Returns true when it
    /// undid, in which case the caller must report "not dimmed".
    /// </summary>
    /// <remarks>
    /// Every successful undo is counted because this path never reaches NativeSkip: the
    /// window was DIMMED and then handed back, which is the pure-first trade failing, and
    /// the summary could still print reasons[none]. Measured 53 such undos in one session
    /// while the summary read clean.
    /// </remarks>
    public static long VisibleUndone => Interlocked.Read(ref _visibleUndone);
    private static long _visibleUndone;

    private static bool UndoIfVisibleNow(IntPtr hwnd, bool allowVisible)
    {
        if (allowVisible) return false;
        if (!NativeMethods.IsWindowVisible(hwnd)) return false;
        if (MotionOrchestrator.IsCloaked(hwnd)) return false;   // UWP pre-show, not on screen
        if (RefuseLogged.TryAdd(hwnd, 0))
            Log.Debug($"dim 0x{hwnd:X}: became visible during the write — undone on the lane");
        if (RestoreCore(hwnd))
        {
            Interlocked.Increment(ref _visibleUndone);
            return true;
        }
        // the undo itself was deferred (owner frozen): the dim stands. Reporting "not
        // dimmed" here would hand a dark window to the native path with nobody looking.
        Log.Debug($"dim 0x{hwnd:X}: visible during the write, restore deferred — dim stands");
        return false;
    }

    /// <summary>Sender lane only.</summary>
    internal static bool RestoreCore(IntPtr hwnd)
    {
        if (!Dimmed.TryGetValue(hwnd, out var saved)) return false;
        // A window that no longer carries WS_EX_LAYERED has no alpha of ours left to
        // write back — the entry is a stale ledger artifact, and dropping it is the
        // only correct state. Chrome message windows leave exactly such entries behind
        // (CreateWindowEx refused the style write), and because their owner is
        // permanently "hung" by the OS's definition, the old code deferred the restore
        // and re-added the entry forever: one watchdog retry and one log line every 5s
        // for the rest of the session.
        if (NativeMethods.IsWindow(hwnd)
            && (NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE) & NativeMethods.WS_EX_LAYERED) == 0)
        {
            Dimmed.TryRemove(hwnd, out _);
            EnqueuePersist();
            // The transition we switched off belongs to the WINDOW, not to the style. A
            // window that dropped WS_EX_LAYERED on its own still has DWM's restore
            // transition suppressed, and leaving it that way is the "maximizing has no
            // animation" report — permanent, because nothing else knows we set it.
            if (NativeMethods.IsWindow(hwnd)) SetTransitions(hwnd, disable: false);
            Log.Debug($"dim ledger 0x{hwnd:X}: window is not layered any more — stale entry dropped");
            return true;
        }
        // hung pre-check BEFORE touching the ledger: the old remove→defer→re-add cycle
        // flip-flopped the on-disk ledger twice per retry — for a permanently frozen
        // owner that meant continuous disk IO for the whole freeze, and a hard kill in
        // a "clean" instant (ledger momentarily empty) lost the dim's recovery entry.
        if (NativeMethods.IsWindow(hwnd) && NativeMethods.IsHungAppWindow(hwnd)) return false;
        if (!SavedMatches(hwnd, saved))
        {
            // recycled hwnd: write nothing, and the entry belongs to a window that no
            // longer exists
            Dimmed.TryRemove(hwnd, out _);
            EnqueuePersist();
            return true;
        }
        RestoreStyle(hwnd, saved);
        // A restore that is only "posted" is not a restore. The caller of this path is
        // usually about to remove the copy that is the only visible thing on screen, so
        // the write has to be READ BACK before it may be believed:
        //   · add-mode: our WS_EX_LAYERED must be gone (the window is a plain window
        //     again, therefore fully opaque);
        //   · borrow-mode: the app's own alpha must be back to the exact value we stole.
        if (VerifyRestored(hwnd, saved))
        {
            // The entry leaves the ledger LAST, after the window is proven visible.
            // Removing it before the write (as this used to) left a crash window in
            // which the window was still at alpha 0 and nothing anywhere recorded that
            // it might be: no entry to retry from, nothing for the next start to repair.
            Dimmed.TryRemove(hwnd, out _);
            EnqueuePersist();
            return true;
        }
        // The write did not take. Put the entry BACK: dropping it here would leave a
        // window the user cannot see with nobody left to fix it (the watchdog only
        // retries entries that still exist, and the next process start only recovers
        // what the ledger still holds).
        saved.AtMs = Environment.TickCount64;
        Dimmed[hwnd] = saved;
        EnqueuePersist();
        Log.Debug($"dim restore 0x{hwnd:X}: read-back did not confirm — entry kept for retry");
        return false;
    }

    /// <summary>Read back what a restore actually achieved. Never throws.</summary>
    private static bool VerifyRestored(IntPtr hwnd, Saved saved)
    {
        if (!NativeMethods.IsWindow(hwnd)) return true;
        var ex = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
        if (saved.AddedLayered) return (ex & NativeMethods.WS_EX_LAYERED) == 0;
        if ((ex & NativeMethods.WS_EX_LAYERED) == 0) return true; // app dropped its own layering
        if (!NativeMethods.GetLayeredWindowAttributes(hwnd, out _, out var alpha, out var flags)) return false;
        // A window that never had LWA_ALPHA has no meaningful alpha: the OS leaves it at
        // whatever it likes while SavedAlpha holds our recording of it. Demanding equality
        // there made every colorkey-only window fail verification, and RestoreCore then
        // retried a window that was already correct — measured as a dim that would not go
        // away on WPS's layered splash panels.
        if ((saved.SavedFlags & NativeMethods.LWA_ALPHA) == 0)
            return (flags & NativeMethods.LWA_ALPHA) == 0;
        return (flags & NativeMethods.LWA_ALPHA) != 0 && alpha == saved.SavedAlpha;
    }

    /// <summary>A destroyed window's hwnd can be recycled mid-dwell (DESTROY+CREATE
    /// both missed) — writing window A's saved style into window B is permanent
    /// pollution. Re-verify the fingerprint before every restore-side write.</summary>
    private static bool SavedMatches(IntPtr hwnd, Saved saved)
    {
        var (p, c) = Fingerprint(hwnd);
        return p == saved.Pid && c == saved.Class;
    }

    private static bool PruneIfRecycled(IntPtr hwnd, Saved saved)
    {
        if (SavedMatches(hwnd, saved)) return false;
        Dimmed.TryRemove(hwnd, out _);
        EnqueuePersist();
        Log.Debug($"dim ledger pruned 0x{hwnd:X}: hwnd was recycled");
        return true;
    }

    /// <summary>Sender lane only.</summary>
    internal static bool LiftTransitionsCore(IntPtr hwnd)
    {
        if (!NativeMethods.IsWindow(hwnd)) return false;
        SetTransitions(hwnd, disable: false);
        return true;
    }

    private static void RestoreStyle(IntPtr hwnd, Saved saved)
    {
        if (!NativeMethods.IsWindow(hwnd)) return;
        if (NativeMethods.IsHungAppWindow(hwnd))
        {
            // The owner thread is frozen; the write would stall this lane. The entry is
            // still in the ledger (removal happens only after a verified restore), so the
            // watchdog's leak check and the next process start both keep it in view.
            // Restart its leak clock and let the owner thaw.
            saved.AtMs = Environment.TickCount64;
            Dimmed[hwnd] = saved;
            EnqueuePersist();
            return;
        }

        // style/alpha first, transitions STILL suppressed — see PendingTransitionRestore
        if (saved.AddedLayered)
        {
            // Clear ONLY the bit we added. Writing saved.ExStyle back wholesale reverts
            // every style bit the application itself set while we held the dim — a window
            // that became tool-window / no-activate / owned in the meantime silently lost
            // those flags, which is a change no restore has the right to make.
            var cur = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
            NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE,
                cur & ~NativeMethods.WS_EX_LAYERED);
            RefreshFrame(hwnd);
        }
        else
        {
            NativeMethods.SetLayeredWindowAttributes(hwnd, saved.SavedCrKey, saved.SavedAlpha, saved.SavedFlags);
        }

        PendingTransitionRestore[hwnd] = Environment.TickCount64 + TransitionRestoreDelayMs;
    }

    /// <summary>
    /// The landing lifted the suppression itself — cancel the deferred 400ms lift that
    /// <see cref="RestoreCore"/> armed for the same window.
    ///
    /// Both used to run: the landing wrote DWMWA_TRANSITIONS_FORCEDISABLED=false 160ms
    /// after the reveal, and the sweep wrote it again ~400ms after the restore, on a
    /// window that had been on screen for a quarter of a second. Two writers for one
    /// attribute means "who owns this flag" has no answer, and it is the kind of
    /// redundancy that turns into a flash the day one of them changes.
    /// </summary>
    public static bool ForgetPendingTransitionRestore(IntPtr hwnd)
        => PendingTransitionRestore.TryRemove(hwnd, out _);

    /// <summary>Lift the suppression once the copy that covered the window is gone.
    /// Watchdog safety net; a late lift is harmless, an early one flashes.</summary>
    public static void SweepPendingTransitions()
    {
        if (PendingTransitionRestore.IsEmpty) return;
        var now = Environment.TickCount64;
        foreach (var (hwnd, due) in PendingTransitionRestore)
        {
            if (now < due) continue;
            if (!PendingTransitionRestore.TryRemove(hwnd, out _)) continue;
            CrossProc.Post(hwnd, CrossProc.Op.LiftTransitions);
        }
    }

    /// <summary>
    /// Lifts the transition suppression on every top-level window we are not currently
    /// dimming.
    ///
    /// This used to run automatically 3s after start, gated by
    /// <c>DwmGetWindowAttribute(DWMWA_TRANSITIONS_FORCEDISABLED)</c>. That read does not
    /// exist: measured on Windows 11 26200 it returns <c>E_INVALIDARG (0x80070057)</c> and
    /// leaves the out-param at -1, so the guard was never true and the whole repair was
    /// dead code (the value is asserted in <see cref="SelfTest"/>'s diagnostics).
    ///
    /// Since the state cannot be read, the only way to repair a leak is to write
    /// unconditionally — which would also stomp on an application that set the flag on
    /// purpose (full-screen games use it to suppress transition flicker). That is not a
    /// decision to make on every launch, so this is now an explicit maintenance action
    /// (<c>--repair-transitions</c>) instead of a silent startup step. Ordinary recovery
    /// already lifts the flag for every window it restores (RestoreCore and the
    /// PendingTransitionRestore sweep), and a window that is recreated by its app starts
    /// with a clean slate anyway.
    /// </summary>
    public static void RepairAllTransitions()
    {
        try
        {
            _ = NativeMethods.EnumWindows((h, l) =>
            {
                try
                {
                    if (Dimmed.ContainsKey(h)) return true;
                    // a layered window is either currently dimmed by a running instance
                    // (our own style, invisible) or an app that layers itself — lifting
                    // the suppression there buys nothing and can disturb its composition
                    var ex = NativeMethods.GetWindowLong(h, NativeMethods.GWL_EXSTYLE);
                    if ((ex & NativeMethods.WS_EX_LAYERED) != 0) return true;
                    SetTransitions(h, disable: false);
                }
                catch { /* a dead hwnd mid-enum must not stop the sweep */ }
                return true;
            }, IntPtr.Zero);
        }
        catch { /* the sweep is best-effort by definition */ }
    }

    /// <summary>
    /// Forces DWM to rebuild the window's frame after we remove WS_EX_LAYERED. A window
    /// that uses a DWM system backdrop (Mica/acrylic — WinUI3 apps like the Store) loses
    /// that backdrop while it is layered, and its XAML chrome (left nav, header) has no
    /// background of its own: it renders BLACK. Re-evaluating the frame makes DWM attach
    /// the backdrop again instead of leaving the black chrome behind for the rest of the
    /// window's life.
    /// </summary>
    private static void RefreshFrame(IntPtr hwnd)
    {
        _ = NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE
            | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE
            | NativeMethods.SWP_FRAMECHANGED);
    }

    private static void SetTransitions(IntPtr hwnd, bool disable)
    {
        var v = disable ? 1 : 0;
        _ = NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_TRANSITIONS_FORCEDISABLED, ref v, 4);
    }

    /// <summary>
    /// Stops DWM's own minimize/restore transition for one window, RIGHT NOW, on the
    /// calling thread.
    ///
    /// Unlike every other write in this class this one is safe on the hot path: it is a
    /// direct DWM attribute write (measured 0.01ms across processes), not an inter-thread
    /// send, so it cannot block on a busy or frozen app. It exists so a minimize can kill
    /// the genie in the same millisecond the click is noticed instead of waiting for the
    /// dim to land on its sender lane — that wait is what the user sees as the native
    /// shrink happening first.
    /// </summary>
    public static void SuppressTransitionsNow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd)) return;
        SetTransitions(hwnd, disable: true);
    }

    /// <summary>Gives one window its native transitions back, on the calling thread.
    /// Same safety argument as <see cref="SuppressTransitionsNow"/>.</summary>
    public static void LiftTransitionsNow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd)) return;
        SetTransitions(hwnd, disable: false);
    }

    // ------------------------------------------------------- crash safety net

    /// <summary>
    /// The ledger write must never sit on the watcher thread. The snapshot is built on
    /// the caller (cheap); the disk write happens on a dedicated writer thread. Crash
    /// safety is unchanged: a write either lands complete or not at all, and a stale
    /// ledger is re-applied harmlessly.
    /// </summary>
    private static readonly Queue<(long Seq, string Json)> PendingWrites = new();
    private static Thread? _writer;
    private static int _pendingCount;
    private static readonly object WriteGate = new();
    private static long _snapshotSeq;
    private static long _lastWrittenSeq;
    private static long _ledgerFailures;
    public static long LedgerFailures => Interlocked.Read(ref _ledgerFailures);

    private static bool EnqueuePersist(bool sync = false, IntPtr hwnd = default)
    {
        string json;
        lock (PendingWrites)
        {
            try
            {
                // Identity comes from the SAVED snapshot, never from a live query. A live
                // Fingerprint() here answers "who owns this HWND number NOW", and HWNDs are
                // recycled: window A is dimmed, destroyed, and its handle reissued to window
                // B between two writes. The ledger then records B's identity against A's
                // style, and crash recovery restores A's ex-style onto B (or the reverse),
                // which is the one thing Saved.Pid/Class exist to make impossible. Same
                // discipline as the in-memory path — the comment there says it outright.
                var snapshot = Dimmed.Select(kv =>
                {
                    return new PersistedDim(
                        kv.Key.ToInt64(), kv.Value.ExStyle, kv.Value.AddedLayered,
                        kv.Value.SavedAlpha, kv.Value.SavedCrKey, kv.Value.SavedFlags,
                        kv.Value.Pid, kv.Value.Class);
                }).ToList();

                // nothing dimmed → no ledger at all: a clean exit is distinguishable
                // from a crash when you look at the disk
                json = snapshot.Count == 0 ? "" : JsonSerializer.Serialize(snapshot);
            }
            catch (Exception ex)
            {
                Log.Debug($"dim ledger snapshot failed: {ex.Message}");
                return false;
            }

            var seq = ++_snapshotSeq;
            if (sync)
            {
                // true write-ahead: the ledger is on disk BEFORE the cross-process
                // style write runs. Serialised by sequence: an older snapshot already
                // dequeued by the writer thread must never overwrite this newer one.
                lock (WriteGate)
                {
                    if (seq < _lastWrittenSeq) return true;
                    var ok = WriteLedger(json, hwnd);
                    if (ok) _lastWrittenSeq = seq;
                    return ok;
                }
            }
            if (_writer == null && !StartWriterLocked())
            {
                lock (WriteGate)
                {
                    if (seq < _lastWrittenSeq) return true;
                    var ok = WriteLedger(json, hwnd);
                    if (ok) _lastWrittenSeq = seq;
                    return ok;
                }
            }
            PendingWrites.Enqueue((seq, json));
            _pendingCount++;
            Monitor.Pulse(PendingWrites);
            return true;
        }
    }

    private static bool StartWriterLocked()
    {
        try
        {
            _writer = new Thread(WriterLoop) { IsBackground = true, Name = "WinMotion-DimLedger" };
            _writer.Start();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void WriterLoop()
    {
        while (true)
        {
            long seq;
            string json;
            lock (PendingWrites)
            {
                while (PendingWrites.Count == 0) Monitor.Wait(PendingWrites);
                (seq, json) = PendingWrites.Dequeue();
            }
            lock (WriteGate)
            {
                if (seq >= _lastWrittenSeq)
                {
                    if (WriteLedger(json, default)) _lastWrittenSeq = seq;
                }
            }
            lock (PendingWrites)
            {
                _pendingCount--;
                if (_pendingCount == 0) Monitor.PulseAll(PendingWrites);
            }
        }
    }

    /// <summary>Blocks until queued ledger writes reached disk (bounded). Exit-path use.</summary>
    public static void FlushWrites(int timeoutMs = 1500)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        lock (PendingWrites)
        {
            while (_pendingCount > 0 && sw.ElapsedMilliseconds < timeoutMs)
                Monitor.Wait(PendingWrites, 50);
        }
    }

    /// <summary>
    /// Returns FALSE if the ledger did not reach the disk. The caller MUST NOT dim a
    /// window on a false: the ledger is the only record that this window is at alpha 0,
    /// so a crash (or a kill, or a GPU reset) without it leaves the window permanently
    /// invisible with nothing on disk to say who did it or how to undo it.
    ///
    /// "dim ledger write failed: Access to the path is denied" is in the field log four
    /// times (2026-11-02 11:29, 11:53 ×2, 11:55) — those dims were written anyway. This
    /// is not a theoretical hole.
    /// </summary>
    private static bool WriteLedger(string json, IntPtr hwnd)
    {
        try
        {
            if (json.Length == 0)
            {
                AtomicFile.Delete(StatePath);
                return true;
            }
            AtomicFile.WriteAllText(StatePath, json);
            return true;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _ledgerFailures);
            var cls = hwnd != IntPtr.Zero ? NativeMethods.GetClassName(hwnd) : "?";
            Log.Error($"dim ledger write failed (hwnd=0x{hwnd:X} class={cls} attempts={AtomicFile.WriteAttempts} "
                      + $"err={ex.Message}) — refusing to dim without a recovery record");
            return false;
        }
    }

    private static (uint Pid, string Class) Fingerprint(IntPtr hwnd)
    {
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        return (pid, NativeMethods.GetClassName(hwnd));
    }

    /// <summary>
    /// Called once at startup: restore windows dimmed by a previous run that died
    /// before it could clean up. Every restore is posted to a sender lane — a hung
    /// target cannot stall startup; its entry simply stays in the ledger for the next
    /// attempt (the deferred-entry semantics of RestoreStyle).
    /// </summary>
    public static void RecoverFromDisk()
    {
        if (!File.Exists(StatePath))
        {
            Log.Info("dim recovery: no leftover state from a previous run");
            return;
        }
        if (!AtomicFile.TryReadAllText(StatePath, out var json))
        {
            Log.Error("dim recovery: ledger file exists but could not be read — leaving it for manual inspection");
            return;
        }

        List<PersistedDim>? list = null;
        try
        {
            list = JsonSerializer.Deserialize<List<PersistedDim>>(json);
        }
        catch (Exception ex)
        {
            Log.Error($"dim ledger unreadable ({ex.Message}) — discarding it");
        }

        var restored = 0;
        var skipped = 0;
        if (list != null)
        {
            foreach (var d in list)
            {
                var hwnd = new IntPtr(d.Hwnd);
                if (!NativeMethods.IsWindow(hwnd)) { skipped++; continue; }

                // no fingerprint (ledger written by an older build) → we cannot prove
                // this is still the window we touched, so we must not write into it
                var (pid, cls) = Fingerprint(hwnd);
                if (!WindowIdentity.Matches(d.Pid, d.Class, pid, cls))
                {
                    skipped++; // recycled handle — a different window owns it now
                    continue;
                }

                // Materialise the persisted snapshot into the live map FIRST: the
                // sender lane's RestoreCore works exclusively off that map, and a
                // fresh process starts with it empty — posting without this step
                // made every recovery restore a silent no-op and left the window at
                // alpha 4 forever (the exact legacy the ledger exists to prevent).
                Dimmed[hwnd] = new Saved
                {
                    ExStyle = d.ExStyle,
                    AtMs = Environment.TickCount64,
                    AddedLayered = d.AddedLayered,
                    SavedAlpha = d.SavedAlpha,
                    SavedCrKey = d.CrKey,
                    SavedFlags = d.Flags,
                    Pid = d.Pid,
                    Class = d.Class,
                };
                restored++;
                Log.Info($"recovered dimmed window 0x{hwnd:X} [{d.Class}] from a previous crash");
                CrossProc.Post(hwnd, CrossProc.Op.Restore);
            }
        }

        // hung owners keep their entries (RestoreStyle defers them back into Dimmed);
        // rewrite the file so the disk reflects the materialised state either way
        EnqueuePersist();
        FlushWrites(1200);
        Log.Info($"dim recovery: {restored} posted, {skipped} skipped (dead, recycled or unverifiable handles)");
    }
}
