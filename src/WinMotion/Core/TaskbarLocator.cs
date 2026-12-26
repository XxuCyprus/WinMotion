using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;

namespace WinMotion;

/// <summary>
/// Locates a window's own taskbar button (the minimize/restore target).
///
/// Three sources, in order of certainty:
///  1. SNAPSHOT — a whole-taskbar UIA pass (background thread, every 600ms, plus a
///     kick 180ms after any window SHOW/HIDE/DESTROY) that pairs every button with a
///     window. This is the live source: Win11 re-centres the taskbar on every window
///     open/close, so anything remembered is stale within minutes. The hook reads it
///     as a flat array (see TryGetButtonAt) because it must answer in nanoseconds.
///  2. LEARNED POINT — the click that launched the window landed ON its button
///     (RememberLaunch). Exact at that moment; used when the snapshot has no entry yet.
///  3. UIA WALK — a fresh tree walk, done off the animation path (foreground warm-up).
///
/// There is deliberately NO geometric fallback. Projecting a window's centre onto the
/// taskbar lands on whichever icon happens to sit at that x — that is exactly the
/// "微信最小化飞到了 QQ 的图标" bug. When the button cannot be identified, the honest
/// outcome is the native animation, not a confident-looking flight to the wrong place.
/// </summary>
internal static class TaskbarLocator
{
    private sealed record CacheEntry(DRect Rect, long ExpiresAtMs, long SnapshotAtMs = 0);

    private static readonly object Gate = new();
    /// <summary>Per window (process|title). Titles change with every document/tab.</summary>
    private static readonly Dictionary<string, CacheEntry> Cache = new();
    /// <summary>Per app (process) fallback rectangle (learned click or last walk).</summary>
    private static readonly Dictionary<string, CacheEntry> AppRects = new();
    /// <summary>Buttons the pointer has physically rested on, keyed by their UIA label.
    /// This is the map that makes a window restored from the taskbar resolvable even
    /// though it was never foregrounded while we were running.</summary>
    private static readonly Dictionary<string, CacheEntry> NameRects = new();
    /// <summary>Snapshot-derived and launch-click rectangles keyed by HWND, tied to the
    /// snapshot generation they came from. The old process-wide AppRects map let two
    /// windows of one process, or a UWP host's many frames, share one rectangle.</summary>
    private static readonly Dictionary<IntPtr, CacheEntry> ByHwnd = new();

    private const int CacheLimit = 256;
    private const long LearnedTtlMs = 10 * 60_000;

    /// <summary>
    /// A taskbar button and the window it belongs to.
    ///
    /// This snapshot exists because the click hook has to answer "which window is this?"
    /// in MICROSECONDS. Everything expensive — the UIA walk, GetWindowText, the
    /// FileVersionInfo read behind the display name — is cross-process, and doing any of
    /// it on the hook thread stalls the system's entire mouse input (Windows serialises
    /// all pointer events behind that callback). Worse, it made the hook non-deterministic
    /// under load, which is exactly where the reported "sometimes it runs, sometimes it
    /// doesn't" came from.
    ///
    /// So one background pass builds this table; the hook only does array lookup.
    /// </summary>
    public readonly record struct Button(DRect Rect, string Name, IntPtr Hwnd,
        int WindowCount = 0, IntPtr[]? Members = null);

    /// <summary>Replaced wholesale by a background pass; the hook reads it without
    /// locking. volatile: the hook thread must see the new array, not a stale one —
    /// otherwise a click right after a taskbar reflow matches yesterday's rectangles.</summary>
    /// <summary>Below this title/process similarity a button has no identifiable owner.
    /// Named because it is also the line between "we animate this window" and "we must not
    /// touch this click": an uncertain match is not a weak answer, it is no answer.</summary>
    private const double MinMatchScore = 0.6;

    private sealed record SnapshotBundle(Button[] Buttons, long AtMs);
    private static volatile SnapshotBundle _bundle = new(Array.Empty<Button>(), 0);

    /// <summary>When the current snapshot was built (TickCount64). The hook compares its
    /// age against the freshness budget and passes the click to the shell when stale.</summary>
    public static long SnapshotAtMs => _bundle.AtMs;
    public static long SnapshotAgeMs => Environment.TickCount64 - _bundle.AtMs;

    /// <summary>Buttons and generation read as one immutable pair, so routing rows can
    /// never be built from one snapshot and stamped with another's generation.</summary>
    public static Button[] SnapshotWithAt(out long atMs)
    {
        var b = _bundle;
        atMs = b.AtMs;
        return b.Buttons;
    }

    /// <summary>Hook-thread safe: pure memory, no allocation on the hit path.</summary>
    public static bool TryGetButtonAt(DPoint pt, out Button button)
    {
        var snap = _bundle.Buttons;
        for (var i = 0; i < snap.Length; i++)
        {
            var b = snap[i];
            if (pt.X < b.Rect.X || pt.X >= b.Rect.Right) continue;
            if (pt.Y < b.Rect.Y || pt.Y >= b.Rect.Bottom) continue;
            button = b;
            return true;
        }
        button = default;
        return false;
    }

    /// <summary>Every mapped button, for diagnostics and for the watcher's own use.</summary>
    public static Button[] Snapshot() => _bundle.Buttons;

    /// <summary>
    /// Rebuild the snapshot. Runs on a background thread only.
    ///
    /// One UIA walk over the taskbar (30-80ms) plus one title/process read per top-level
    /// window, then a score-based pairing. A button with no match keeps IntPtr.Zero and is
    /// still usable as a rectangle — that is what lets an unpaired window's minimize fly
    /// to the right icon.
    /// </summary>
    private static int _refreshing;
    private static long _refreshGen;

    public static int RefreshSnapshot()
    {
        // Single-flight per pass generation. Uia.Run follows a RETIRED worker (a stuck
        // provider makes the thread retire), so the job cannot be lost with the old
        // worker; and the generation check inside the job guarantees an obsolete pass
        // can never overwrite a newer snapshot even though the latch is released on
        // timeout. (Previously a retired worker left _refreshing latched forever and
        // every later snapshot returned -1 -> all dock clicks went native.)
        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0) return -1;
        var gen = Interlocked.Increment(ref _refreshGen);
        try
        {
            return Uia.Run(() =>
            {
                if (gen != Volatile.Read(ref _refreshGen)) return -2;
                try { return RefreshSnapshotCore(); }
                catch (Exception ex) { Log.Debug($"taskbar snapshot pass failed: {ex.Message}"); return -1; }
            }, -1, 1500);
        }
        finally { Interlocked.Exchange(ref _refreshing, 0); }
    }

    private static int RefreshSnapshotCore()
    {
        var passSw = System.Diagnostics.Stopwatch.StartNew();
        // The snapshot's time is when the walk STARTED: stamping it at the end opened a
        // 120-290ms window in which a click could look fresh by timestamp while the
        // table it uses was already being made stale by a layout event.
        var passStartedAt = Environment.TickCount64;
        // Whole-taskbar UIA walk. The third field is the button's AutomationId
        // ("Appid: Microsoft.WindowsNotepad_8wekyb3d8bbwe!App" or, for plain Win32,
        // the executable path), which is the only identity that survives localisation.
        List<(string Name, DRect Rect, string AppId)> buttons = new();
        foreach (var tb in TaskbarWindows())
        {
            if (!NativeMethods.IsWindowVisible(tb)) continue;
            AutomationElement? root;
            try { root = AutomationElement.FromHandle(tb); }
            catch { continue; }
            if (root == null) continue;
            try
            {
                // Narrow to buttons instead of walking every descendant element; the
                // taskbar tree holds hundreds of non-button nodes.
                var buttonCond = new PropertyCondition(
                    AutomationElement.ControlTypeProperty, ControlType.Button);
                // Batched property cache + server-side AND filter: every el.Current.* read
                // used to be its own cross-process call (4 per button, including every
                // non-taskbar Button on the bar). One CacheRequest returns Name/Class/
                // AutomationId/BoundingRectangle in a single round trip, and the class
                // condition lets the provider skip everything that is not a taskbar button.
                var cache = new CacheRequest();
                cache.Add(AutomationElement.NameProperty);
                cache.Add(AutomationElement.ClassNameProperty);
                cache.Add(AutomationElement.AutomationIdProperty);
                cache.Add(AutomationElement.BoundingRectangleProperty);
                using (cache.Activate())
                {
                    AutomationElementCollection? found = null;
                    try
                    {
                        // Exact class as measured by --taskbar-dump on this build:
                        // "Taskbar.TaskListButtonAutomationPeer". The fallback keeps the
                        // Contains pass for a build that renames it.
                        var exact = new AndCondition(buttonCond,
                            new PropertyCondition(AutomationElement.ClassNameProperty,
                                "Taskbar.TaskListButtonAutomationPeer"));
                        found = root.FindAll(TreeScope.Descendants, exact);
                    }
                    catch { found = null; }
                    if (found == null || found.Count == 0)
                    {
                        // Some builds expose a derived class name; keep the Contains pass.
                        try { found = root.FindAll(TreeScope.Descendants, buttonCond); }
                        catch (Exception ex) { Log.Debug($"taskbar snapshot walk failed: {ex.Message}"); continue; }
                    }
                    foreach (AutomationElement el in found)
                    {
                        string name, cls, autoId;
                        System.Windows.Rect b;
                        try
                        {
                            var c = el.Cached;
                            name = c.Name ?? string.Empty;
                            cls = c.ClassName ?? string.Empty;
                            autoId = c.AutomationId ?? string.Empty;
                            b = c.BoundingRectangle;
                        }
                        catch { continue; }
                        if (!cls.Contains("TaskListButton", StringComparison.OrdinalIgnoreCase)) continue;
                        if (name.Length == 0 && autoId.Length == 0) continue;
                        if (b.IsEmpty || b.Width <= 1) continue;
                        // relative sanity only: 300% scaling makes a 40px logical button
                        // 120px+ tall; the old 120px ceiling emptied the whole taskbar.
                        if (b.Width > 1000 || b.Height > 600) continue;
                        buttons.Add((name, new DRect(b.X, b.Y, b.Width, b.Height), NormalizeAppId(autoId)));
                    }
                }
            }
            catch (Exception ex) { Log.Debug($"taskbar snapshot walk failed: {ex.Message}"); }
        }
        if (buttons.Count == 0)
        {
            // A transient empty walk (Explorer restarting, RDP blip) must not replace a
            // good snapshot with nothing and refresh its timestamp as if it were current.
            if (_bundle.Buttons.Length == 0)
                _bundle = new SnapshotBundle(Array.Empty<Button>(), Environment.TickCount64);
            return 0;
        }

        // Candidate windows: real app windows only. Owned/helper/tool/cloaked windows
        // cannot own a taskbar button, and letting them into the score list is how a
        // pinned button was paired with an unrelated window whose title merely contained
        // the app's name.
        // Buttons whose identity is a concrete exe path (or AUMID): a window that process
        // identity matches MUST be a candidate even if its style fails LooksLikeAppWindow
        // (elevated WinUI apps like 小米电脑管家 were excluded there and their taskbar
        // button could never pair).
        var pathAppIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var aumidButtons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in buttons)
        {
            if (LooksLikePath(b.AppId))
            {
                pathAppIds.Add(NormPath(b.AppId));
                // AppIds such as "{6D809377-...}\MI\...\XiaomiPcManager.exe" carry a
                // known-folder GUID prefix: the window's exe path never equals the raw
                // string, so the expanded form must be in the admission set too.
                pathAppIds.Add(NormPath(ExpandKnownFolderPath(b.AppId)));
            }
            else if (b.AppId.Length > 0) aumidButtons.Add(b.AppId);
        }
        var windows = new List<(IntPtr Hwnd, string Title, string Process, string Display, string AppId, string Exe, bool Selectable)>(128);
        try
        {
            _ = NativeMethods.EnumWindows((h, lParam) =>
            {
                try
                {
                    if (windows.Count >= 256) return true;
                    // HIDDEN top-level windows are candidates too: an app that hides
                    // itself (tray-only / close=hide) keeps its taskbar button, and
                    // excluding invisible windows left that button unpaired forever so
                    // the "show a hidden window" pre-cover path could never fire.
                    if (!WindowFilter.IsTopLevel(h) || WindowFilter.IsIgnoredClass(h)) return true;
                    if (NativeMethods.IsWindowVisible(h) && MotionOrchestrator.IsCloaked(h)) return true;
                    if (!WindowFilter.LooksLikeAppWindow(h))
                    {
                        var exeEarly = WindowHelpers.GetExePath(h);
                        var ident = exeEarly.Length > 0 && pathAppIds.Contains(NormPath(exeEarly));
                        if (!ident && aumidButtons.Count > 0)
                        {
                            var aid = WindowHelpers.GetAppUserModelId(h);
                            ident = aid.Length > 0 && aumidButtons.Contains(aid);
                        }
                        if (!ident) return true;
                    }
                    var exStyle = NativeMethods.GetWindowLong(h, NativeMethods.GWL_EXSTYLE);
                    var owner = NativeMethods.GetWindow(h, NativeMethods.GW_OWNER);
                    if (owner != IntPtr.Zero && (exStyle & NativeMethods.WS_EX_APPWINDOW) == 0) return true;
                    var title = WindowHelpers.GetTitle(h);
                    var selectable = NativeMethods.IsWindowVisible(h) && !NativeMethods.IsIconic(h);
                    windows.Add((h, title, WindowHelpers.GetProcessName(h),
                                 WindowHelpers.GetAppDisplayName(h),
                                 WindowHelpers.GetAppUserModelId(h),
                                 WindowHelpers.GetExePath(h), selectable));
                }
                catch { /* a dying window mid-enum must not abort the sweep */ }
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception ex) { Log.Debug($"taskbar snapshot enum failed: {ex.Message}"); }

        var counts = new int[buttons.Count];
        var groups = new IntPtr[buttons.Count][];
        var candidates = new List<(IntPtr Hwnd, double Score, bool Selectable)>[buttons.Count];
        var paired = 0;

        for (var i = 0; i < buttons.Count; i++)
        {
            var (name, rect, buttonAppId) = buttons[i];
            var count = ButtonWindowCount(name);
            groups[i] = Array.Empty<IntPtr>();
            candidates[i] = new List<(IntPtr, double, bool)>();

            var matches = new List<(IntPtr Hwnd, double Score, bool Selectable)>();
            foreach (var w in windows)
            {
                var score = ScoreMatch(name, w.Title, w.Process, w.Display, buttonAppId, w.AppId, w.Exe);
                if (score >= 0.9) matches.Add((w.Hwnd, score, w.Selectable));
            }
            if (count == 0 && matches.Count > 0) count = 1; // button advertised no count but has identity
            counts[i] = count;

            if (count > 1)
            {
                // Group button: collect the members that really belong to this app, never
                // bind the button to one window (the click stays native unless every
                // member is iconic and one unique candidate can be chosen).
                var members = new List<IntPtr>();
                foreach (var w in windows)
                    if (MemberMatches(buttonAppId, name, w.Display, w.Process, w.AppId, w.Exe))
                        members.Add(w.Hwnd);
                if (members.Count == 0)
                    foreach (var m in matches) members.Add(m.Hwnd);
                groups[i] = members.ToArray();
                continue;
            }

            candidates[i] = matches
                .OrderByDescending(m => m.Score)
                .ThenByDescending(m => m.Selectable)
                .ToList();
            if (candidates[i].Count == 0)
            {
                // No single match: keep whatever members identity can find for diagnostics.
                var members = new List<IntPtr>();
                foreach (var w in windows)
                    if (MemberMatches(buttonAppId, name, w.Display, w.Process, w.AppId, w.Exe))
                        members.Add(w.Hwnd);
                groups[i] = members.ToArray();
            }
        }

        // Assign windows to single-window buttons without letting two buttons claim the
        // same window: buttons with the strongest evidence choose first, then a button
        // that lost its first choice falls to its next candidate.
        var order = Enumerable.Range(0, buttons.Count)
            .Where(i => counts[i] <= 1 && candidates[i] is { Count: > 0 })
            .OrderByDescending(i => candidates[i][0].Score)
            .ThenByDescending(i => candidates[i][0].Selectable)
            .ToList();
        var assigned = new IntPtr[buttons.Count];
        var taken = new HashSet<IntPtr>();
        foreach (var i in order)
        {
            var list = candidates[i];
            var pick = list.FirstOrDefault(c => !taken.Contains(c.Hwnd));
            if (pick.Hwnd == IntPtr.Zero)
            {
                Log.Debug($"taskbar pair '{buttons[i].Name}': all candidates already taken — no window, click stays native");
                continue;
            }
            if (list.Count > 1)
            {
                var desc = string.Join(", ", list.Select(c =>
                    $"0x{c.Hwnd:X}({c.Score:F2}{(c.Selectable ? ",visible" : "")})"));
                Log.Debug($"taskbar pair '{buttons[i].Name}': candidates [{desc}] -> 0x{pick.Hwnd:X}");
            }
            assigned[i] = pick.Hwnd;
            taken.Add(pick.Hwnd);
            paired++;
        }

        // Unpaired buttons that ADVERTISE running windows are the dangerous case: the
        // click stays native while the cover logic used to treat "no hwnd" as "launch".
        // Report the concrete candidates (bounded: once a minute per name) so a failed
        // pairing can be diagnosed from one session's log. --taskbar-dump shows the same
        // table in full.
        for (var i = 0; i < buttons.Count; i++)
        {
            // A grouped button (count > 1) is never bound to a single window by design:
            // reporting it as "pair miss" only produced false alarms for VS Code/Edge.
            if (assigned[i] != IntPtr.Zero || counts[i] <= 0 || counts[i] > 1) continue;
            LogUnpairedButton(buttons[i].Name, buttons[i].AppId, counts[i], windows);
        }

        var snap = new Button[buttons.Count];
        for (var i = 0; i < buttons.Count; i++)
            snap[i] = new Button(buttons[i].Rect, buttons[i].Name, assigned[i], counts[i], groups[i]);
        var snapAt = passStartedAt;
        _bundle = new SnapshotBundle(snap, snapAt);

        // the per-window rectangle cache is derived from the same data, so it can never
        // disagree with what the hook will decide
        var expires = snapAt + LearnedTtlMs;
        lock (Gate)
        {
            foreach (var b in snap)
            {
                if (NameRects.Count >= CacheLimit) TrimLocked(NameRects);
                NameRects[b.Name] = new CacheEntry(b.Rect, expires, snapAt);
                if (b.Hwnd == IntPtr.Zero) continue;
                if (ByHwnd.Count >= CacheLimit) TrimLocked(ByHwnd);
                ByHwnd[b.Hwnd] = new CacheEntry(b.Rect, expires, snapAt);
                AppRects[WindowHelpers.GetProcessName(b.Hwnd).ToLowerInvariant()] =
                    new CacheEntry(b.Rect, expires, snapAt);
            }
        }
        LastPassMs = passSw.ElapsedMilliseconds;
        // Slow-pass evidence, throttled: the old 100ms threshold fired on every single
        // pass on this machine (287,000+ lines = 97% of the log) and rotated away the
        // events that matter. One line per minute is enough to notice a regression.
        if (passSw.ElapsedMilliseconds > SlowSnapshotMs && Environment.TickCount64 - _lastSlowLogAt > 60_000)
        {
            _lastSlowLogAt = Environment.TickCount64;
            Log.Info($"taskbar snapshot slow: {passSw.ElapsedMilliseconds}ms, {snap.Length} button(s), {paired} paired");
        }
        return paired;
    }

    private const long SlowSnapshotMs = 150;
    private static long _lastSlowLogAt;
    /// <summary>Duration of the most recent completed snapshot pass (ms).</summary>
    public static long LastPassMs;
    /// <summary>Window the pointer was last sampled over — unused placeholder to keep
    /// diagnostics stable; see TaskbarLocator.DumpButtons.</summary>
    public static long LastSlowLogAt => _lastSlowLogAt;

    private static bool MemberMatches(string buttonAppId, string buttonName, string display, string process,
        string appId, string exe)
    {
        if (buttonAppId.Length > 0 && KeyMatches(buttonAppId, appId, exe)) return true;
        if (buttonAppId.Length > 0 && !IsOpaqueAppId(buttonAppId)) return false;
        var stem = ButtonStem(buttonName);
        if (stem.Length == 0) return false;
        if (IsExplorerAlias(stem, process) || IsExplorerAlias(buttonAppId, process)) return true;
        return string.Equals(stem, display, StringComparison.OrdinalIgnoreCase)
               || string.Equals(stem, process, StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikePath(string s)
        => s.IndexOf('\\') >= 0 || s.IndexOf(':') > 0;

    private static bool IsOpaqueAppId(string appId)
        => appId.Length > 0 && !LooksLikePath(appId) && !appId.Contains('!')
           && appId != "Microsoft.Windows.Explorer";

    private static bool IsExplorerAlias(string value, string process)
    {
        if (!process.Equals("explorer", StringComparison.OrdinalIgnoreCase)) return false;
        return value is "Microsoft.Windows.Explorer" or "文件资源管理器" or "Windows 资源管理器"
                   or "资源管理器" or "explorer" or "explorer.exe";
    }

    private static bool KeyMatches(string buttonAppId, string appId, string exe)
    {
        if (appId.Length > 0 && string.Equals(buttonAppId, appId, StringComparison.OrdinalIgnoreCase))
            return true;
        if (exe.Length > 0 && LooksLikePath(buttonAppId)
            && PathIdentityMatches(buttonAppId, exe))
            return true;
        // "应用接力" style second buttons: an opaque AppId may be the executable stem or
        // a package fragment contained in the image path.
        if (exe.Length > 0 && buttonAppId.Length >= 4 && !LooksLikePath(buttonAppId)
            && exe.IndexOf(buttonAppId, StringComparison.OrdinalIgnoreCase) >= 0)
            return true;
        return false;
    }

    private static string NormPath(string s)
        => s.Trim().Trim('"').Replace('/', '\\').ToLowerInvariant();

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint flags, IntPtr token, out IntPtr path);

    /// <summary>Expands a known-folder GUID prefix ("{6D809377-...}\MI\...\app.exe") to
    /// its real filesystem path; returns the input unchanged when it is not such a path.</summary>
    internal static string ExpandKnownFolderPath(string appId)
    {
        if (appId.Length < 4 || appId[0] != '{') return appId;
        var close = appId.IndexOf('}');
        if (close <= 1) return appId;
        try
        {
            var guid = new Guid(appId[1..close]);
            var hr = SHGetKnownFolderPath(ref guid, 0, IntPtr.Zero, out var ptr);
            if (hr != 0 || ptr == IntPtr.Zero) return appId;
            var basePath = Marshal.PtrToStringUni(ptr) ?? "";
            Marshal.FreeCoTaskMem(ptr);
            if (basePath.Length == 0) return appId;
            var rest = appId[(close + 1)..].TrimStart('\\', '/');
            return rest.Length == 0 ? basePath : Path.Combine(basePath, rest);
        }
        catch { return appId; }
    }

    /// <summary>Does a path-style taskbar AppId (possibly known-folder GUID prefixed)
    /// identify the same executable as <paramref name="windowExe"/>? Compares the expanded
    /// full path first, then the tail after "{GUID}\" against the window path's ending —
    /// elevated WinUI apps expose an AppId whose GUID prefix the window's exe path never
    /// carries, which used to score 0 despite being the same executable.</summary>
    internal static bool PathIdentityMatches(string buttonAppId, string windowExe)
    {
        if (buttonAppId.Length == 0 || windowExe.Length == 0) return false;
        var exe = NormPath(windowExe);
        var expanded = NormPath(ExpandKnownFolderPath(buttonAppId));
        if (expanded.Length > 0 && string.Equals(expanded, exe, StringComparison.OrdinalIgnoreCase))
            return true;
        var tail = buttonAppId;
        if (tail[0] == '{')
        {
            var close = tail.IndexOf('}');
            if (close < 0 || close + 1 >= tail.Length) return false;
            tail = tail[(close + 1)..].TrimStart('\\', '/');
        }
        var normTail = NormPath(tail).TrimStart('\\');
        if (normTail.Length == 0) return false;
        return string.Equals(exe, normTail, StringComparison.OrdinalIgnoreCase)
               || exe.EndsWith("\\" + normTail, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The taskbar rect containing this point, if any (launch-origin clamp).</summary>
    public static bool TryGetBarRectForPoint(DPoint pt, out DRect bar)
    {
        bar = default;
        foreach (var tb in TaskbarWindows())
        {
            if (!NativeMethods.IsWindowVisible(tb)) continue;
            if (!NativeMethods.GetWindowRect(tb, out var r)) continue;
            var tr = DRect.From(r);
            if (pt.X >= tr.X && pt.X <= tr.Right && pt.Y >= tr.Y && pt.Y <= tr.Bottom)
            {
                bar = tr;
                return true;
            }
        }
        return false;
    }

    /// <summary>True when a screen point sits on any taskbar.</summary>
    public static bool IsOnTaskbar(DPoint point)
    {
        foreach (var tb in TaskbarWindows())
        {
            if (!NativeMethods.IsWindowVisible(tb)) continue;
            if (!NativeMethods.GetWindowRect(tb, out var r)) continue;
            if (point.X >= r.Left && point.X <= r.Right && point.Y >= r.Top && point.Y <= r.Bottom)
                return true;
        }
        return false;
    }

    // ------------------------------------------------------------ desktop items

    /// <summary>
    /// The desktop's icons as UIA reports them.
    ///
    /// This is the answer to "how big was the thing I clicked" that the registry cannot
    /// give: IconSize is a preference, not a rectangle, and it is wrong under mixed DPI,
    /// a different view mode, or a third-party shell. A UIA ListItem's bounding box IS
    /// what is on screen — including the label area beneath the icon, which is why the
    /// caller reports the source as "desktop-item" and not "the icon image".
    ///
    /// Read-only and best-effort: a shell that does not expose its list simply yields
    /// nothing, and the caller falls back to an explicitly-estimated seed.
    /// </summary>
    public static List<(string Name, DRect Rect)> DesktopItems()
        => Uia.Run(DesktopItemsCore, new List<(string, DRect)>(), 2000);

    // ---- desktop item index (cached, refreshed off the hook thread) ----------------
    private static volatile List<(string Name, DRect Rect)> _desktopCache = new();
    private static long _desktopCacheAt;
    private static long _desktopCacheTriedAt;
    private static int _desktopRefreshing;

    /// <summary>Refresh the desktop item index off-thread (bounded single-flight). A
    /// press can then be attributed to a real desktop item SYNCHRONOUSLY on the hook
    /// thread by rectangle containment, without waiting for the async hit-test probe
    /// (which used to decide, as a single point of failure, whether a desktop launch
    /// got any animation at all).</summary>
    public static void RefreshDesktopCacheAsync()
    {
        if (Interlocked.CompareExchange(ref _desktopRefreshing, 1, 0) != 0) return;
        Interlocked.Exchange(ref _desktopCacheTriedAt, Environment.TickCount64);
        _ = Task.Run(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var why = "";
            try
            {
                // MSAA child enumeration: the UIA ListItem walk returns 0 items on this
                // shell build, so the cache was permanently empty and every press had
                // to wait for the async probe before it could even start its capture.
                var items = new List<(string Name, DRect Rect)>();
                var lv = DesktopListView();
                if (DesktopAccessible.EnumerateItems(lv, out var msaa, out var msaaWhy))
                {
                    items = msaa;
                    why = "msaa";
                }
                else
                {
                    why = $"msaa:{msaaWhy}";
                    var viaUia = DesktopItems();
                    if (viaUia.Count > 0) { items = viaUia; why = "uia"; }
                }
                if (items.Count > 0)
                {
                    _desktopCache = items;
                    _desktopCacheAt = Environment.TickCount64;
                }
                Log.Info($"desktop cache items={items.Count} ms={sw.ElapsedMilliseconds} via={why}");
            }
            catch (Exception ex)
            {
                Log.Debug($"desktop cache refresh failed: {ex.Message}");
            }
            finally { Interlocked.Exchange(ref _desktopRefreshing, 0); }
        });
    }

    /// <summary>Fixed 5s cadence regardless of success (a failed walk used to re-run a
    /// high-priority UIA pass on every 1.2s idle tick because the age stayed MaxValue).</summary>
    public static bool DesktopCacheRefreshDue
        => _desktopCacheTriedAt == 0 || Environment.TickCount64 - _desktopCacheTriedAt > 5000;

    public static long DesktopCacheAgeMs
        => _desktopCacheAt == 0 ? long.MaxValue : Environment.TickCount64 - _desktopCacheAt;

    /// <summary>Hook-thread safe: pure memory containment over the cached desktop
    /// item list. Returns the cached item rect + name under the point.</summary>
    public static bool TryHitDesktopCached(DPoint pt, out DRect rect, out string name)
    {
        var items = _desktopCache;
        for (var i = 0; i < items.Count; i++)
        {
            var r = items[i].Rect;
            if (pt.X < r.X || pt.X >= r.Right || pt.Y < r.Y || pt.Y >= r.Bottom) continue;
            rect = r;
            name = items[i].Name;
            return true;
        }
        rect = default;
        name = "";
        return false;
    }

    /// <summary>Selects the desktop ListView physically under <paramref name="pt"/>
    /// (multiple SHELLDLL_DefView hosts exist on some desktops; picking the first
    /// found could query a hidden one not on this monitor).</summary>
    public static IntPtr DesktopListViewAtPoint(DPoint pt)
    {
        try
        {
            var h = NativeMethods.WindowFromPoint(new NativeMethods.POINT
            {
                X = (int)Math.Round(pt.X),
                Y = (int)Math.Round(pt.Y),
            });
            for (var i = 0; i < 12 && h != IntPtr.Zero; i++)
            {
                if (WindowHelpers.GetClassName(h) == "SysListView32") return h;
                var parent = NativeMethods.GetAncestor(h, 1 /* GA_PARENT */);
                if (parent == IntPtr.Zero || parent == h) break;
                h = parent;
            }
        }
        catch { }
        return DesktopListViewHwnd();
    }

    // ---- learned button -> exe (from a native click that launched the app) ----------
    private static readonly Dictionary<string, string> LearnedExe = new();
    private static bool _learnedLoaded;
    private static string PairingPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WinMotion", "pairing.json");

    private static void EnsureLearnedLoaded()
    {
        if (_learnedLoaded) return;
        _learnedLoaded = true;
        try
        {
            var path = PairingPath;
            if (!File.Exists(path)) return;
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            if (map == null) return;
            foreach (var kv in map)
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    LearnedExe[kv.Key] = kv.Value;
        }
        catch { /* corrupt file: start empty, rewrite on next learn */ }
    }

    private static string? LearnedExeFor(string buttonName)
    {
        var key = ButtonStem(buttonName);
        if (key.Length == 0) return null;
        lock (Gate)
        {
            EnsureLearnedLoaded();
            return LearnedExe.TryGetValue(key, out var exe) ? exe : null;
        }
    }

    /// <summary>Records that clicking a button named <paramref name="buttonName"/>
    /// brought <paramref name="exe"/> to the foreground (a native launch we could not
    /// pair by identity). Persisted so later sessions pair it immediately.</summary>
    public static void LearnButtonExe(string buttonName, string exe)
    {
        if (string.IsNullOrWhiteSpace(exe)) return;
        var key = ButtonStem(buttonName);
        if (key.Length == 0) return;
        lock (Gate)
        {
            EnsureLearnedLoaded();
            if (LearnedExe.TryGetValue(key, out var old)
                && string.Equals(NormPath(old), NormPath(exe), StringComparison.OrdinalIgnoreCase))
                return;
            LearnedExe[key] = exe;
            try
            {
                var path = PairingPath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(LearnedExe));
            }
            catch { /* persistence is best effort */ }
        }
        Log.Debug($"taskbar pairing learned: '{key}' -> {exe}");
    }

    private static readonly Dictionary<string, long> UnpairedLoggedAt = new();
    private static void LogUnpairedButton(string name, string appId, int advertisedCount,
        List<(IntPtr Hwnd, string Title, string Process, string Display, string AppId, string Exe, bool Selectable)> windows)
    {
        var now = Environment.TickCount64;
        lock (Gate)
        {
            if (UnpairedLoggedAt.TryGetValue(name, out var last) && now - last < 60_000) return;
            UnpairedLoggedAt[name] = now;
        }
        var top = windows
            .Select(w => (w, Score: ScoreMatch(name, w.Title, w.Process, w.Display, appId, w.AppId, w.Exe)))
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.w.Selectable)
            .Take(3)
            .Select(x => $"0x{x.w.Hwnd:X} title='{x.w.Title}' proc='{x.w.Process}' display='{x.w.Display}' "
                         + $"exe='{x.w.Exe}' score={x.Score:F2}")
            .ToList();
        Log.Info($"taskbar pair miss '{name}' count={advertisedCount} appId='{appId}' "
                 + $"candidates=[{(top.Count > 0 ? string.Join("; ", top) : "none")}]");
    }

    private static List<(string Name, DRect Rect)> DesktopItemsCore()
    {
        var items = new List<(string, DRect)>();
        var listView = DesktopListView();
        if (listView == IntPtr.Zero) return items;
        try
        {
            AutomationElement? list;
            try { list = AutomationElement.FromHandle(listView); }
            catch { return items; }
            if (list == null) return items;
            var itemCond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem);
            AutomationElementCollection children;
            try { children = list.FindAll(TreeScope.Children, itemCond); }
            catch { return items; }
            foreach (AutomationElement item in children)
            {
                System.Windows.Rect b;
                string name;
                try
                {
                    b = item.Current.BoundingRectangle;
                    name = item.Current.Name ?? string.Empty;
                }
                catch { continue; }
                if (b.IsEmpty || b.Width < 8 || b.Height < 8) continue;
                items.Add((name, new DRect(b.X, b.Y, b.Width, b.Height)));
            }
        }
        catch (Exception ex) { Log.Debug($"desktop item walk failed: {ex.Message}"); }
        return items;
    }

    /// <summary>
    /// The desktop's SysListView32, found by walking the two shells that can host it:
    /// Progman normally, a WorkerW when wallpaper rotation is active. Scoping UIA to that
    /// one handle matters — a RootElement descendant walk enumerates every element of
    /// every window on the desktop and is both slow and fragile.
    /// </summary>
    private static IntPtr DesktopListView()
    {
        var progman = NativeMethods.FindWindowW("Progman", null);
        var defView = progman == IntPtr.Zero
            ? IntPtr.Zero
            : NativeMethods.FindWindowExW(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        if (defView == IntPtr.Zero)
        {
            IntPtr worker = IntPtr.Zero;
            while ((worker = NativeMethods.FindWindowExW(IntPtr.Zero, worker, "WorkerW", null)) != IntPtr.Zero)
            {
                var dv = NativeMethods.FindWindowExW(worker, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (dv != IntPtr.Zero) { defView = dv; break; }
            }
        }
        return defView == IntPtr.Zero
            ? IntPtr.Zero
            : NativeMethods.FindWindowExW(defView, IntPtr.Zero, "SysListView32", null);
    }

    /// <summary>
    /// The desktop item whose bounding box contains <paramref name="pt"/>, via a SINGLE
    /// UIA point query.
    ///
    /// It must not enumerate the list: the desktop here exposes ~80 items, and reading
    /// each one's BoundingRectangle is a separate cross-process call — measured at
    /// hundreds of milliseconds, which loses the race against a window's first SHOW and
    /// silently degrades every desktop launch to an estimated seed. FromPoint is one call.
    /// </summary>
    public static IntPtr DesktopListViewHwnd() => DesktopListView();

    public static bool TryGetDesktopItemAt(DPoint pt, out DRect rect, out string name)
        => TryGetDesktopItemAt(DesktopListView(), pt, out rect, out name, out _);

    public static bool TryGetDesktopItemAt(DPoint pt, out DRect rect, out string name, out string reason)
        => TryGetDesktopItemAt(DesktopListView(), pt, out rect, out name, out reason);

    public static bool TryGetDesktopItemAt(IntPtr listView, DPoint pt, out DRect rect, out string name)
        => TryGetDesktopItemAt(listView, pt, out rect, out name, out _);

    /// <summary>
    /// Finds the desktop item under <paramref name="pt"/> inside the list view captured at
    /// PRESS time using the ListView's own messages — no UI Automation.
    ///
    /// UIA's point query never matched a desktop icon on this Windows build (the desktop
    /// ListView reports 77 items via LVM_GETITEMCOUNT while FindAll(ListItem) over the same
    /// window returns 0), so every probe missed and every desktop launch fell back to an
    /// estimated seed with no name. The native messages are exact and O(1):
    ///   LVM_HITTEST      — the item index under the click;
    ///   LVM_GETITEMRECT  — the item's LVIR_ICON square (not icon+label);
    ///   LVM_GETITEMTEXTW — the item's display name.
    /// The two rect/text messages need a buffer in the list view's process, hence the
    /// bounded remote allocation. Every failure returns a concrete reason for the log.
    /// </summary>
    public static bool TryGetDesktopItemAt(IntPtr listView, DPoint pt, out DRect rect, out string name, out string reason)
    {
        // MSAA proxy only: COM calls, no handle opened and no memory written in
        // explorer.exe (the LVM fallback uses VirtualAllocEx/WriteProcessMemory in
        // explorer — the same primitive shellcode injection uses, which AV heuristics
        // may flag or block). LVM stays available to --desktop-dump as a reference.
        if (DesktopAccessible.TryGetItemAt(listView, pt, out rect, out name, out var msaaWhy))
        {
            reason = "msaa";
            return true;
        }
        rect = default;
        name = string.Empty;
        reason = $"msaa:{msaaWhy}";
        return false;
    }

    /// <summary>Native ListView-message hit test (LVM_HITTEST / LVM_GETITEMRECT /
    /// LVM_GETITEMTEXTW) with a bounded remote buffer in explorer.exe. Fallback for
    /// MSAA; also the reference geometry --desktop-dump compares against.</summary>
    public static bool TryGetDesktopItemAtLvm(IntPtr listView, DPoint pt, out DRect rect, out string name, out string reason)
    {
        rect = default;
        name = string.Empty;
        reason = string.Empty;
        if (listView == IntPtr.Zero || !NativeMethods.IsWindow(listView))
        {
            reason = "no-listview";
            return false;
        }
        NativeMethods.GetWindowThreadProcessId(listView, out var pid);
        var proc = NativeMethods.OpenProcess(
            NativeMethods.PROCESS_VM_OPERATION | NativeMethods.PROCESS_VM_READ | NativeMethods.PROCESS_VM_WRITE,
            false, pid);
        if (proc == IntPtr.Zero)
        {
            reason = $"open-process({pid})";
            return false;
        }
        const int BufSize = 1024;
        const int TextOffset = 256;
        var remote = NativeMethods.VirtualAllocEx(proc, IntPtr.Zero, (UIntPtr)BufSize,
            NativeMethods.MEM_COMMIT | NativeMethods.MEM_RESERVE, NativeMethods.PAGE_READWRITE);
        if (remote == IntPtr.Zero)
        {
            NativeMethods.CloseHandle(proc);
            reason = "virtual-alloc";
            return false;
        }
        try
        {
            // 1) screen -> client, then LVM_HITTEST (LVHITTESTINFO: POINT + flags + iItem + iSubItem + iGroup)
            var p = new NativeMethods.POINT { X = (int)Math.Round(pt.X), Y = (int)Math.Round(pt.Y) };
            if (!NativeMethods.ScreenToClient(listView, ref p))
            {
                reason = "screen-to-client";
                return false;
            }
            var hit = new byte[24];
            BinaryPrimitives.WriteInt32LittleEndian(hit.AsSpan(0), p.X);
            BinaryPrimitives.WriteInt32LittleEndian(hit.AsSpan(4), p.Y);
            if (!WriteRemote(proc, remote, hit, out reason)) return false;
            if (!SendMsg(listView, NativeMethods.LVM_HITTEST, IntPtr.Zero, remote, out var hitRes, 250))
            {
                reason = "hittest-timeout";
                return false;
            }
            var index = unchecked((int)hitRes.ToInt64());
            if (index < 0)
            {
                reason = $"hittest={index}";
                return false;
            }

            // 2) LVIR_ICON square of that item (the icon itself, not the icon+label cell)
            var rq = new byte[16];
            BinaryPrimitives.WriteInt32LittleEndian(rq.AsSpan(0), NativeMethods.LVIR_ICON);
            if (!WriteRemote(proc, remote, rq, out reason)) return false;
            if (!SendMsg(listView, NativeMethods.LVM_GETITEMRECT, (IntPtr)index, remote, out var rcRes, 250)
                || rcRes == IntPtr.Zero)
            {
                reason = "getitemrect-icon";
                return false;
            }
            var rb = new byte[16];
            if (!ReadRemote(proc, remote, rb, out reason)) return false;
            var c1 = new NativeMethods.POINT
            {
                X = BinaryPrimitives.ReadInt32LittleEndian(rb.AsSpan(0)),
                Y = BinaryPrimitives.ReadInt32LittleEndian(rb.AsSpan(4)),
            };
            var c2 = new NativeMethods.POINT
            {
                X = BinaryPrimitives.ReadInt32LittleEndian(rb.AsSpan(8)),
                Y = BinaryPrimitives.ReadInt32LittleEndian(rb.AsSpan(12)),
            };
            if (!NativeMethods.ClientToScreen(listView, ref c1)
                || !NativeMethods.ClientToScreen(listView, ref c2))
            {
                reason = "client-to-screen";
                return false;
            }
            rect = new DRect(c1.X, c1.Y, c2.X - c1.X, c2.Y - c1.Y);
            if (!rect.IsValid || rect.W < 8 || rect.H < 8)
            {
                reason = "icon-rect-invalid";
                return false;
            }

            // 3) item text (best effort — a nameless item is still a valid icon rect,
            //    but it can never match a window name or drive an activation ghost)
            name = ReadItemText(proc, listView, remote, TextOffset, index, out var textWhy);
            reason = name.Length > 0 ? "ok" : textWhy;
            return true;
        }
        catch (Exception ex)
        {
            reason = $"exception:{ex.GetType().Name}";
            rect = default;
            name = string.Empty;
            return false;
        }
        finally
        {
            NativeMethods.VirtualFreeEx(proc, remote, UIntPtr.Zero, NativeMethods.MEM_RELEASE);
            NativeMethods.CloseHandle(proc);
        }
    }

    private static string ReadItemText(IntPtr proc, IntPtr listView, IntPtr remote, int textOffset,
        int index, out string why)
    {
        why = "";
        // LVITEMW (x64): mask@0 iItem@4 iSubItem@8 pszText@24 cchTextMax@32.
        // The remote block is zeroed first so the returned string is always terminated.
        const int ItemSize = 96;
        const int MaxChars = 192;
        var buf = new byte[textOffset + MaxChars * 2];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0), NativeMethods.LVIF_TEXT);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4), index);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(24), (remote + textOffset).ToInt64());
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(32), MaxChars);
        _ = ItemSize;
        if (!WriteRemote(proc, remote, buf, out why)) return string.Empty;
        if (!SendMsg(listView, NativeMethods.LVM_GETITEMTEXTW, (IntPtr)index, remote, out _, 250))
        {
            why = "getitemtext";
            return string.Empty;
        }
        var text = new byte[MaxChars * 2];
        if (!ReadRemote(proc, remote + textOffset, text, out why)) return string.Empty;
        var s = System.Text.Encoding.Unicode.GetString(text);
        var nul = s.IndexOf('\0');
        if (nul >= 0) s = s[..nul];
        s = s.Trim();
        if (s.Length == 0) { why = "empty-name"; return string.Empty; }
        why = "ok";
        return s;
    }

    private static bool SendMsg(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, out IntPtr result, uint timeoutMs)
    {
        result = IntPtr.Zero;
        var ok = NativeMethods.SendMessageTimeoutW(hwnd, msg, wParam, lParam,
            NativeMethods.SMTO_ABORTIFHUNG | NativeMethods.SMTO_NORMAL, timeoutMs, out result);
        return ok != IntPtr.Zero;
    }

    private static bool WriteRemote(IntPtr proc, IntPtr remote, byte[] data, out string why)
    {
        why = "";
        if (NativeMethods.WriteProcessMemory(proc, remote, data, data.Length, out var written)
            && written.ToInt64() == data.Length) return true;
        why = $"write-remote({System.Runtime.InteropServices.Marshal.GetLastWin32Error()})";
        return false;
    }

    private static bool ReadRemote(IntPtr proc, IntPtr remote, byte[] data, out string why)
    {
        why = "";
        if (NativeMethods.ReadProcessMemory(proc, remote, data, data.Length, out var read)
            && read.ToInt64() == data.Length) return true;
        why = $"read-remote({System.Runtime.InteropServices.Marshal.GetLastWin32Error()})";
        return false;
    }

    /// <summary>
    /// The click that launched this window landed on its taskbar button: record that
    /// button's rectangle keyed by HWND + snapshot generation. Never writes a
    /// process-wide entry — two windows of one process must not share one icon.
    /// </summary>
    public static void RememberLaunch(IntPtr hwnd, DRect buttonRect, long snapshotAtMs)
    {
        if (hwnd == IntPtr.Zero || !buttonRect.IsValid) return;
        var expires = Environment.TickCount64 + LearnedTtlMs;
        lock (Gate)
        {
            if (ByHwnd.Count >= CacheLimit) TrimLocked(ByHwnd);
            ByHwnd[hwnd] = new CacheEntry(buttonRect, expires, snapshotAtMs);
        }
        Log.Debug($"taskbar icon: learned from launch click for 0x{hwnd:X} "
                  + $"({buttonRect.X:F0},{buttonRect.Y:F0} {buttonRect.W:F0}x{buttonRect.H:F0}) snap={snapshotAtMs}");
    }

    /// <summary>
    /// The window's taskbar button, or false when it is not known.
    ///
    /// CACHES ONLY — this runs on the watcher thread, in the middle of a minimize, and a
    /// UI Automation property read is a synchronous cross-process call with no timeout:
    /// against a busy Explorer it can block for seconds, and every window event, the
    /// watchdog and the flight accounting queue up behind it. That is the "最小化之后
    /// 直接卡死" failure mode. The cache is kept warm by the foreground warm-up (a full
    /// walk off-thread, 2s throttle) and by the post-flight retarget, so it is accurate
    /// to within one gesture — which is exactly what a moved taskbar icon needs.
    /// </summary>
    public static bool TryGetIconForWindow(IntPtr hwnd, out DRect rect)
    {
        rect = default;
        try
        {
            var process = WindowHelpers.GetProcessName(hwnd);
            var title = WindowHelpers.GetTitle(hwnd);
            var key = process.ToLowerInvariant();
            var now = Environment.TickCount64;
            var snapAt = SnapshotAtMs;
            lock (Gate)
            {
                // 1) hwnd-keyed entries (snapshot pair or launch click), generation checked
                if (ByHwnd.TryGetValue(hwnd, out var byHwnd) && byHwnd.Rect.IsValid
                    && byHwnd.ExpiresAtMs > now
                    && (snapAt == 0 || byHwnd.SnapshotAtMs == snapAt || byHwnd.ExpiresAtMs - now > LearnedTtlMs - 60_000))
                {
                    rect = byHwnd.Rect;
                    return true;
                }
                // 2) current snapshot's paired window
                foreach (var b in _bundle.Buttons)
                {
                    if (b.Hwnd != hwnd || !b.Rect.IsValid) continue;
                    rect = b.Rect;
                    return true;
                }
                // 3) title / app fallbacks, valid only while from the current snapshot
                if (title.Length > 0 && Cache.TryGetValue($"{process}|{title}", out var exact)
                    && exact.Rect.IsValid && exact.ExpiresAtMs > now
                    && (snapAt == 0 || exact.SnapshotAtMs == snapAt))
                {
                    rect = exact.Rect;
                    return true;
                }
                if (AppRects.TryGetValue(key, out var app) && app.Rect.IsValid && app.ExpiresAtMs > now
                    && (snapAt == 0 || app.SnapshotAtMs == snapAt))
                {
                    rect = app.Rect;
                    return true;
                }
            }
            // 4) last resort: a button the pointer has physically been on, matched by
            // label — never for Explorer (a folder titled "微信" must not map to the
            // WeChat button).
            if (TryFromNameMap(title, process, WindowHelpers.GetAppDisplayName(hwnd), out var named, out var hit))
            {
                rect = named;
                Log.Debug($"taskbar icon: button-name map '{hit}' for {process}");
                return true;
            }
        }
        catch { /* a dead hwnd mid-lookup must not take the caller down */ }
        return false;
    }

    /// <summary>Snapshot pair for a hwnd (used by warm-up before a UIA walk).</summary>
    public static bool TryGetSnapshotRect(IntPtr hwnd, out DRect rect)
    {
        rect = default;
        if (hwnd == IntPtr.Zero) return false;
        foreach (var b in _bundle.Buttons)
        {
            if (b.Hwnd != hwnd || !b.Rect.IsValid) continue;
            rect = b.Rect;
            return true;
        }
        return false;
    }

    /// <summary>Best button this window's label matches, from the pointer-visited map.</summary>
    private static bool TryFromNameMap(string title, string process, string display,
        out DRect rect, out string name)
    {
        rect = default;
        name = string.Empty;
        if (process.Equals("explorer", StringComparison.OrdinalIgnoreCase)) return false;
        var best = 0.0;
        var now = Environment.TickCount64;
        var snapAt = SnapshotAtMs;
        lock (Gate)
        {
            foreach (var kv in NameRects)
            {
                if (kv.Value.ExpiresAtMs <= now) continue;
                if (snapAt != 0 && kv.Value.SnapshotAtMs != snapAt) continue;
                var score = ScoreMatch(kv.Key, title, process, display);
                if (score <= best) continue;
                best = score;
                rect = kv.Value.Rect;
                name = kv.Key;
            }
        }
        // Accept only identity-grade matches (exact app display name or process name):
        // the 0.9 substring score can point at a neighbour button, and flying a window to
        // the wrong icon is worse than falling back to native.
        return best >= 1.0;
    }

    /// <summary>UIA walk (slow, 30-80ms) — runs on the single STA worker.</summary>
    public static bool TryGetByUiaPublic(IntPtr hwnd, out DRect iconRect)
    {
        var r = Uia.Run(() => TryGetByUiaCore(hwnd, out var rect) ? (true, rect) : (false, default(DRect)),
            (false, default(DRect)), 1200, highPriority: false);
        iconRect = r.Item2;
        return r.Item1;
    }


    /// <summary>Diagnostics only (`--taskbar-dump`).</summary>
    public static List<string> DumpButtons() => Uia.Run(DumpButtonsCore, new List<string>(), 5000);

    private static List<string> DumpButtonsCore()
    {
        var lines = new List<string>();
        foreach (var tb in TaskbarWindows())
        {
            AutomationElement? root;
            try { root = AutomationElement.FromHandle(tb); }
            catch { continue; }
            if (root == null) continue;
            try
            {
                var all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
                foreach (AutomationElement el in all)
                {
                    string name, cls, type, autoId;
                    int elPid;
                    System.Windows.Rect b;
                    try
                    {
                        name = el.Current.Name ?? "";
                        cls = el.Current.ClassName ?? "";
                        type = el.Current.ControlType?.ProgrammaticName ?? "";
                        autoId = el.Current.AutomationId ?? "";
                        elPid = el.Current.ProcessId;
                        b = el.Current.BoundingRectangle;
                    }
                    catch { continue; }
                    if (b.IsEmpty || b.Width < 8 || b.Height < 8) continue;
                    if (b.Width > 1000 || b.Height > 600) continue;
                    if (name.Length == 0 && cls.Length == 0) continue;
                    lines.Add($"   0x{tb.ToInt64():X} [{type}] name='{name}' class='{cls}' "
                              + $"id='{autoId}' pid={elPid} "
                              + $"({b.X:F0},{b.Y:F0} {b.Width:F0}x{b.Height:F0})");
                }
            }
            catch (Exception ex) { lines.Add($"   walk failed: {ex.Message}"); }
        }
        return lines;
    }

    private static IEnumerable<IntPtr> TaskbarWindows()
    {
        var primary = NativeMethods.FindWindowW("Shell_TrayWnd", null);
        if (primary != IntPtr.Zero) yield return primary;

        var secondary = IntPtr.Zero;
        while ((secondary = NativeMethods.FindWindowExW(IntPtr.Zero, secondary, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
            yield return secondary;
    }

    private static bool TryGetByUiaCore(IntPtr hwnd, out DRect rect)
    {
        rect = default;
        try
        {
            var title = WindowHelpers.GetTitle(hwnd);
            var process = WindowHelpers.GetProcessName(hwnd);
            var key = $"{process}|{title}";
            var processKey = process.ToLowerInvariant();
            var snapAt = SnapshotAtMs;

            lock (Gate)
            {
                if (Cache.TryGetValue(key, out var hit) && hit.ExpiresAtMs > Environment.TickCount64
                    && hit.SnapshotAtMs == snapAt)
                {
                    if (hit.Rect.IsValid)
                    {
                        rect = hit.Rect;
                        return true;
                    }
                    return false; // remembered miss
                }
            }

            var found = FindButtonRect(hwnd, title, process, out var r, out var element);
            lock (Gate)
            {
                if (Cache.Count >= CacheLimit) TrimLocked(Cache);
                var ttl = found ? 30_000L : 5_000L;
                Cache[key] = new CacheEntry(r, Environment.TickCount64 + ttl, snapAt);
                if (found && process.Length > 0)
                {
                    if (AppRects.Count >= CacheLimit) TrimLocked(AppRects);
                    AppRects[processKey] = new CacheEntry(r, Environment.TickCount64 + LearnedTtlMs, snapAt);
                    if (ByHwnd.Count >= CacheLimit) TrimLocked(ByHwnd);
                    ByHwnd[hwnd] = new CacheEntry(r, Environment.TickCount64 + LearnedTtlMs, snapAt);
                }
            }
            if (found)
            {
                rect = r;
                Log.Debug($"taskbar icon: UIA match ({r.X:F0},{r.Y:F0} {r.W:F0}x{r.H:F0})");
            }
            return found;
        }
        catch (Exception ex)
        {
            Log.Debug($"taskbar UIA failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Caller must hold <see cref="Gate"/>.</summary>
    private static void TrimLocked<TKey>(Dictionary<TKey, CacheEntry> map) where TKey : notnull
    {
        var now = Environment.TickCount64;
        var expired = new List<TKey>();
        foreach (var kv in map)
            if (kv.Value.ExpiresAtMs <= now) expired.Add(kv.Key);
        foreach (var key in expired) map.Remove(key);
        if (map.Count >= CacheLimit) map.Clear();
    }

    private static bool FindButtonRect(IntPtr hwnd, string title, string process, out DRect rect,
        out AutomationElement? match)
    {
        rect = default;
        match = null;
        var best = 0.0;

        var display = WindowHelpers.GetAppDisplayName(hwnd);
        var appId = WindowHelpers.GetAppUserModelId(hwnd);
        var exe = WindowHelpers.GetExePath(hwnd);
        var buttonCond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);

        foreach (var tb in TaskbarWindows())
        {
            AutomationElement? root;
            try { root = AutomationElement.FromHandle(tb); }
            catch { continue; }
            if (root == null) continue;

            try
            {
                var all = root.FindAll(TreeScope.Descendants, buttonCond);
                foreach (AutomationElement el in all)
                {
                    string name, cls, autoId;
                    System.Windows.Rect bounds;
                    try
                    {
                        name = el.Current.Name ?? string.Empty;
                        cls = el.Current.ClassName ?? string.Empty;
                        autoId = el.Current.AutomationId ?? string.Empty;
                        bounds = el.Current.BoundingRectangle;
                    }
                    catch { continue; }

                    // Only real task buttons.
                    if (!cls.Contains("TaskListButton", StringComparison.OrdinalIgnoreCase)) continue;
                    if (name.Length == 0 && autoId.Length == 0) continue;
                    if (bounds.IsEmpty || bounds.Width <= 1) continue;
                    if (bounds.Width > 1000 || bounds.Height > 600) continue;

                    var score = ScoreMatch(name, title, process, display,
                        NormalizeAppId(autoId), appId, exe);
                    if (score <= best) continue;
                    best = score;
                    rect = new DRect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
                    match = el;
                }
            }
            catch (Exception ex)
            {
                Log.Debug($"taskbar UIA walk failed: {ex.Message}");
            }
        }

        // 0.9 is identity grade: a weak name match must not steer a flight to a neighbour.
        if (best < 0.9) match = null;
        return match != null;
    }

    /// <summary>
    /// The window count a taskbar button advertises, or 0 when it advertises none.
    /// "微信 - 2 个运行窗口" / "Chrome - 3 running windows". Parsed without a regex:
    /// this runs for every button on every snapshot.
    /// </summary>
    public static int ButtonWindowCount(string name)
    {
        var at = name.IndexOf("个运行窗口", StringComparison.Ordinal);
        if (at < 0) at = name.IndexOf("个窗口", StringComparison.Ordinal);
        if (at < 0) at = name.IndexOf("running window", StringComparison.OrdinalIgnoreCase);
        if (at < 0) return 0;
        var i = at - 1;
        while (i >= 0 && char.IsWhiteSpace(name[i])) i--;
        var end = i;
        while (i >= 0 && char.IsDigit(name[i])) i--;
        if (end == i) return 0;
        return int.TryParse(name.AsSpan(i + 1, end - i), out var n) ? n : 0;
    }

    /// <summary>Win11 taskbar names look like "微信 - 1 个运行窗口" or
    /// "文件资源管理器 - 2 个运行窗口 已固定"; compare the stem.</summary>
    private static string ButtonStem(string name)
    {
        var stem = name.Trim();
        var dash = stem.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0) stem = stem[..dash].Trim();
        if (stem.EndsWith(" 已固定", StringComparison.Ordinal)) stem = stem[..^4].Trim();
        return stem;
    }

    /// <summary>
    /// Turns "Appid: Microsoft.WindowsNotepad_8wekyb3d8bbwe!App" into the bare AUMID.
    /// A button without an "Appid:" AutomationId is not a packaged-app button and keeps
    /// an empty identity, so it falls through to the (weaker) name heuristics.
    /// </summary>
    private static string NormalizeAppId(string automationId)
    {
        const string prefix = "Appid:";
        return automationId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? automationId[prefix.Length..].Trim()
            : string.Empty;
    }

    private static double ScoreMatch(string buttonName, string title, string process, string display,
        string buttonAppId = "", string windowAppId = "", string windowExe = "")
    {
        // Identity before naming: an AUMID or an executable path is exact. When the
        // window exposes no comparable identity (admin process, UWP frame whose own
        // property store is empty), fall through to names instead of returning 0 — the
        // old unconditional 0 made the documented name fallback unreachable.
        if (buttonAppId.Length > 0 && (LooksLikePath(buttonAppId) || buttonAppId.Contains('!')
                                       || buttonAppId == "Microsoft.Windows.Explorer"))
        {
            if (KeyMatches(buttonAppId, windowAppId, windowExe)) return 1.0;
            if (IsExplorerAlias(buttonAppId, process)
                || (process.Equals("explorer", StringComparison.OrdinalIgnoreCase)
                    && buttonAppId == "Microsoft.Windows.Explorer"))
                return 1.0;
            // Identity mismatch is NOT a zero: an unreadable/odd identity on a window
            // must still be allowed to fall through to the learned-exe and name rules
            // below (the early 0.0 veto made 小米电脑管家's exact title/process match
            // score 0.00 and stay permanently native).
        }
        else if (buttonAppId.Length > 0 && windowAppId.Length > 0
                 && string.Equals(buttonAppId, windowAppId, StringComparison.OrdinalIgnoreCase))
        {
            return 1.0;
        }

        // A button learned from a previous native click: the exe that actually came to
        // the foreground after clicking it. Exact identity beats every name heuristic.
        var learned = LearnedExeFor(buttonName);
        if (learned != null && windowExe.Length > 0
            && string.Equals(NormPath(learned), NormPath(windowExe), StringComparison.OrdinalIgnoreCase))
            return 1.0;

        var stem = ButtonStem(buttonName);
        if (stem.Length == 0) return 0.0;
        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        if (IsExplorerAlias(stem, process)) return 1.0;
        if (display.Trim().Length > 0)
        {
            if (Same(stem, display.Trim())) return 1.0;
            if (stem.Length >= 2 && display.Trim().Length >= 2
                && (stem.Contains(display.Trim(), StringComparison.OrdinalIgnoreCase)
                    || display.Trim().Contains(stem, StringComparison.OrdinalIgnoreCase))) return 0.9;
        }
        var pn = process.Trim();
        if (pn.Length > 0 && Same(stem, pn)) return 1.0;
        var t = title.Trim();
        if (t.Length > 0 && Same(stem, t)) return 0.95;
        return 0.0;
    }
}
