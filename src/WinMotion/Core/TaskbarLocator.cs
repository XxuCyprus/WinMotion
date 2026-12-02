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
    private sealed record CacheEntry(DRect Rect, long ExpiresAtMs);

    private static readonly object Gate = new();
    /// <summary>Per window (process|title). Titles change with every document/tab.</summary>
    private static readonly Dictionary<string, CacheEntry> Cache = new();
    /// <summary>Per app (process) fallback rectangle (learned click or last walk).</summary>
    private static readonly Dictionary<string, CacheEntry> AppRects = new();
    /// <summary>Buttons the pointer has physically rested on, keyed by their UIA label.
    /// This is the map that makes a window restored from the taskbar resolvable even
    /// though it was never foregrounded while we were running.</summary>
    private static readonly Dictionary<string, CacheEntry> NameRects = new();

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
    public readonly record struct Button(DRect Rect, string Name, IntPtr Hwnd);

    /// <summary>Replaced wholesale by a background pass; the hook reads it without
    /// locking. volatile: the hook thread must see the new array, not a stale one —
    /// otherwise a click right after a taskbar reflow matches yesterday's rectangles.</summary>
    /// <summary>Below this title/process similarity a button has no identifiable owner.
    /// Named because it is also the line between "we animate this window" and "we must not
    /// touch this click": an uncertain match is not a weak answer, it is no answer.</summary>
    private const double MinMatchScore = 0.6;

    private static volatile Button[] _snapshot = Array.Empty<Button>();

    /// <summary>Hook-thread safe: pure memory, no allocation on the hit path.</summary>
    public static bool TryGetButtonAt(DPoint pt, out Button button)
    {
        var snap = _snapshot;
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
    public static Button[] Snapshot() => _snapshot;

    /// <summary>
    /// Rebuild the snapshot. Runs on a background thread only.
    ///
    /// One UIA walk over the taskbar (30-80ms) plus one title/process read per top-level
    /// window, then a score-based pairing. A button with no match keeps IntPtr.Zero and is
    /// still usable as a rectangle — that is what lets an unpaired window's minimize fly
    /// to the right icon.
    /// </summary>
    private static int _refreshing;

    public static int RefreshSnapshot()
    {
        // two callers exist (the periodic loop and a window-open/close kick); a UIA walk
        // is not re-entrant and doubling the traffic to Explorer would be worse than
        // letting one pass serve both
        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0) return -1;
        try { return RefreshSnapshotCore(); }
        finally { Interlocked.Exchange(ref _refreshing, 0); }
    }

    private static int RefreshSnapshotCore()
    {
        // The third field is the button's AUMID, taken from its UIA AutomationId
        // ("Appid: Microsoft.WindowsNotepad_8wekyb3d8bbwe!App"). It is the only identity
        // that joins a localised button label ("记事本") to an English packaged app
        // (Notepad.exe, title "… - Notepad", FileDescription "Notepad.exe").
        List<(string Name, DRect Rect, string AppId)> buttons = new();
        foreach (var tb in TaskbarWindows())
        {
            AutomationElement? root;
            try { root = AutomationElement.FromHandle(tb); }
            catch { continue; }
            if (root == null) continue;
            try
            {
                foreach (AutomationElement el in root.FindAll(TreeScope.Descendants, Condition.TrueCondition))
                {
                    string name, cls, autoId;
                    System.Windows.Rect b;
                    try
                    {
                        name = el.Current.Name ?? string.Empty;
                        cls = el.Current.ClassName ?? string.Empty;
                        autoId = el.Current.AutomationId ?? string.Empty;
                        b = el.Current.BoundingRectangle;
                    }
                    catch { continue; }
                    if (!cls.Contains("TaskListButton", StringComparison.OrdinalIgnoreCase)) continue;
                    if (name.Length == 0 || b.IsEmpty || b.Width <= 1) continue;
                    if (b.Width > 400 || b.Height > 120) continue;
                    buttons.Add((name, new DRect(b.X, b.Y, b.Width, b.Height), NormalizeAppId(autoId)));
                }
            }
            catch (Exception ex) { Log.Debug($"taskbar snapshot walk failed: {ex.Message}"); }
        }
        if (buttons.Count == 0) return 0;

        // candidate windows: everything that could own a button
        var windows = new List<(IntPtr Hwnd, string Title, string Process, string Display, string AppId)>(48);
        try
        {
            _ = NativeMethods.EnumWindows((h, lParam) =>
            {
                try
                {
                    // stop ADDING at the cap, never stop LOOKING: returning false aborted
                    // the whole enumeration, so on a busy desktop the windows after the
                    // 48th were invisible to every snapshot — their buttons stayed
                    // unpaired and their minimize fell back to the native animation.
                    if (windows.Count >= 48) return true;
                    if (!NativeMethods.IsWindowVisible(h) && !NativeMethods.IsIconic(h)) return true;
                    var title = WindowHelpers.GetTitle(h);
                    if (title.Length == 0) return true;
                    if (!WindowFilter.IsTopLevel(h) || WindowFilter.IsIgnoredClass(h)) return true;
                    windows.Add((h, title, WindowHelpers.GetProcessName(h),
                                 WindowHelpers.GetAppDisplayName(h),
                                 WindowHelpers.GetAppUserModelId(h)));
                }
                catch { /* a dying window mid-enum must not abort the sweep */ }
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception ex) { Log.Debug($"taskbar snapshot enum failed: {ex.Message}"); }

        // Score every (button, window) pair, then assign STRONGEST FIRST, each window to
        // at most one button.
        //
        // Two things were wrong with "take the best per button, keep whatever we got":
        //   - a button whose best match scored 0.1 still carried that window's handle, so a
        //     click on it restored the WRONG window: the failure mode is "I clicked A and
        //     B opened", not "the animation is imprecise";
        //   - two buttons could both claim the same window (two windows of one process are
        //     the normal case for a chat app), and whichever was evaluated last won.
        // A button we cannot identify must carry no handle at all: OnClickDown bails on
        // IntPtr.Zero, so the click goes to Explorer and the native path takes over.
        // Native is a downgrade. Restoring someone else's window is a bug.
        // How many windows claim each AUMID. An AUMID identifies an APPLICATION (a
        // taskbar group), not a window: two documents of one app share it, and pairing a
        // button with "the first window that has this AUMID" would restore an arbitrary
        // one of them. When the count is above one the AUMID carries no window-level
        // information, so it is dropped and the name heuristics decide — and if they
        // cannot, the button carries no handle and the click goes native.
        var aumidUsers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in windows)
        {
            if (w.AppId.Length == 0) continue;
            aumidUsers[w.AppId] = aumidUsers.TryGetValue(w.AppId, out var n) ? n + 1 : 1;
        }

        var scored = new List<(int Index, IntPtr Hwnd, double Score)>(buttons.Count);
        for (var i = 0; i < buttons.Count; i++)
        {
            var (name, rect, buttonAppId) = buttons[i];
            var idIsWindowLevel = buttonAppId.Length > 0
                                  && aumidUsers.TryGetValue(buttonAppId, out var users)
                                  && users == 1;
            // No per-button logging here: this runs every 600ms for every button on the
            // bar, and twenty lines a sweep turns the log into noise nobody reads. Only
            // the cases that COST something are recorded, below.
            var effectiveId = idIsWindowLevel ? buttonAppId : string.Empty;

            var best = 0.0;
            var second = 0.0;
            var hwnd = IntPtr.Zero;
            foreach (var w in windows)
            {
                var score = ScoreMatch(name, w.Title, w.Process, w.Display, effectiveId, w.AppId);
                if (score > best)
                {
                    second = best;
                    best = score;
                    hwnd = w.Hwnd;
                }
                else if (score > second)
                {
                    second = score;
                }
            }
            // A winner that is barely ahead of the runner-up is not an identification, it
            // is a coin flip between two windows of the same app. Refusing it costs an
            // animation; accepting it restores the wrong window.
            if (best > 0 && best - second < 0.05)
            {
                // Only worth a line when the tie would otherwise have been accepted:
                // a 1.00-vs-1.00 tie between two windows of one app is exactly the case
                // that would have restored the wrong one.
                if (best >= MinMatchScore)
                    Log.Debug($"taskbar pair '{name}': ambiguous ({best:F2} vs {second:F2}) — no window, click stays native");
                hwnd = IntPtr.Zero;
            }
            // A button labelled "N 个运行窗口" stands for a GROUP, not for one window.
            // Naming one of its windows is how the press gets swallowed and that specific
            // window restored while the user expected the shell's thumbnail picker —
            // reported as "点开的应用不对". The rect is still published below (NameRects),
            // so minimizing still has a destination; only the IDENTITY is withheld.
            var groupCount = ButtonWindowCount(name);
            if (hwnd != IntPtr.Zero && groupCount > 1)
            {
                Log.Debug($"taskbar pair '{name}': {groupCount} windows — group button, click stays native");
                hwnd = IntPtr.Zero;
            }
            scored.Add((i, hwnd, best));
        }

        var assigned = new IntPtr[buttons.Count];
        var taken = new HashSet<IntPtr>();
        var paired = 0;
        scored.Sort((a, b) => b.Score.CompareTo(a.Score));
        foreach (var c in scored)
        {
            if (c.Hwnd == IntPtr.Zero || c.Score < MinMatchScore) continue;
            if (!taken.Add(c.Hwnd)) continue;      // already owned by a better-scoring button
            assigned[c.Index] = c.Hwnd;
            paired++;
        }

        var snap = new Button[buttons.Count];
        for (var i = 0; i < buttons.Count; i++)
            snap[i] = new Button(buttons[i].Rect, buttons[i].Name, assigned[i]);
        _snapshot = snap;

        // the per-window rectangle cache is derived from the same data, so it can never
        // disagree with what the hook will decide
        var expires = Environment.TickCount64 + LearnedTtlMs;
        lock (Gate)
        {
            foreach (var b in snap)
            {
                // name -> rect is a property of the BUTTON, not of a window identity: the
                // label "微信 - 2 个运行窗口" sits at that rectangle whether or not we
                // could decide WHICH of the two windows it belongs to. Withholding it for
                // unpaired buttons is precisely what left every multi-window app without a
                // minimize destination — the flight had no icon to fly to even though the
                // icon was on screen. Pairing still refuses to name a window (restoring
                // the wrong one is the failure we must never have); it just stops
                // withholding geometry it actually knows.
                if (NameRects.Count >= CacheLimit) TrimLocked(NameRects);
                NameRects[b.Name] = new CacheEntry(b.Rect, expires);
                if (b.Hwnd == IntPtr.Zero) continue;
                AppRects[WindowHelpers.GetProcessName(b.Hwnd).ToLowerInvariant()] = new CacheEntry(b.Rect, expires);
            }
        }
        return paired;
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
    public static bool TryGetDesktopItemAt(DPoint pt, out DRect rect, out string name)
    {
        rect = default;
        name = string.Empty;
        try
        {
            var el = AutomationElement.FromPoint(new System.Windows.Point(pt.X, pt.Y));
            // the hit may be the list itself or a child of an item; climb to the item
            for (var depth = 0; el != null && depth < 4; depth++)
            {
                System.Windows.Automation.ControlType ct;
                try { ct = el.Current.ControlType; } catch { return false; }
                if (ct == ControlType.ListItem)
                {
                    System.Windows.Rect b;
                    string n;
                    try
                    {
                        b = el.Current.BoundingRectangle;
                        n = el.Current.Name ?? string.Empty;
                    }
                    catch { return false; }
                    if (b.IsEmpty || b.Width < 8 || b.Height < 8) return false;
                    rect = new DRect(b.X, b.Y, b.Width, b.Height);
                    name = n;
                    return true;
                }
                try { el = TreeWalker.ControlViewWalker.GetParent(el); }
                catch { return false; }
            }
        }
        catch (Exception ex) { Log.Debug($"desktop item hit test failed: {ex.Message}"); }
        return false;
    }

    /// <summary>
    /// The click that launched this window landed on its taskbar button: record that
    /// button's rectangle. Exact at launch time, and the only mapping that works for
    /// apps whose button label is Chinese while the binary is English (Weixin.exe →
    /// "微信"), where no name score can pair the two.
    /// </summary>
    public static void RememberLaunch(IntPtr hwnd, DPoint click)
    {
        if (!TryGetBarRectForPoint(click, out var bar)) return;
        var horizontal = bar.H <= bar.W;
        var thickness = horizontal ? bar.H : bar.W;
        var size = Math.Clamp(thickness * 0.9, 36, 128);

        var x = Math.Clamp(click.X - size / 2, bar.X, Math.Max(bar.X, bar.Right - size));
        var y = Math.Clamp(click.Y - size / 2, bar.Y, Math.Max(bar.Y, bar.Bottom - size));
        var rect = new DRect(x, y, size, size);

        var process = WindowHelpers.GetProcessName(hwnd);
        if (process.Length == 0) return;
        var key = process.ToLowerInvariant();
        var expires = Environment.TickCount64 + LearnedTtlMs;
        lock (Gate)
        {
            if (AppRects.Count >= CacheLimit) TrimLocked(AppRects);
            AppRects[key] = new CacheEntry(rect, expires);
            var title = WindowHelpers.GetTitle(hwnd);
            if (title.Length > 0) Cache[$"{process}|{title}"] = new CacheEntry(rect, expires);
        }
        Log.Debug($"taskbar icon: learned from launch click for {process} "
                  + $"({rect.X:F0},{rect.Y:F0} {rect.W:F0}x{rect.H:F0})");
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
            lock (Gate)
            {
                if (title.Length > 0 && Cache.TryGetValue($"{process}|{title}", out var exact)
                    && exact.Rect.IsValid && exact.ExpiresAtMs > now)
                {
                    rect = exact.Rect;
                    return true;
                }
                if (AppRects.TryGetValue(key, out var app) && app.Rect.IsValid && app.ExpiresAtMs > now)
                {
                    rect = app.Rect;
                    return true;
                }
            }
            // last resort before the native fallback: a button the pointer has physically
            // been on. Exact rectangle, matched by label — no geometry guessing anywhere.
            if (TryFromNameMap(title, process, WindowHelpers.GetAppDisplayName(hwnd), out var named, out var hit))
            {
                rect = named;
                Log.Debug($"taskbar icon: pointer-visited button '{hit}' for {process}");
                return true;
            }
        }
        catch { /* a dead hwnd mid-lookup must not take the caller down */ }
        return false;
    }



    /// <summary>Best button this window's label matches, from the pointer-visited map.</summary>
    private static bool TryFromNameMap(string title, string process, string display,
        out DRect rect, out string name)
    {
        rect = default;
        name = string.Empty;
        var best = 0.0;
        var now = Environment.TickCount64;
        lock (Gate)
        {
            foreach (var kv in NameRects)
            {
                if (kv.Value.ExpiresAtMs <= now) continue;
                var score = ScoreMatch(kv.Key, title, process, display);
                if (score <= best) continue;
                best = score;
                rect = kv.Value.Rect;
                name = kv.Key;
            }
        }
        return best >= 0.6;
    }


    /// <summary>UIA walk (slow, 30-80ms) — run on a background task, retarget later.</summary>
    public static bool TryGetByUiaPublic(IntPtr hwnd, out DRect iconRect)
        => TryGetByUia(hwnd, out iconRect);


    /// <summary>Diagnostics only (`--taskbar-dump`).</summary>
    public static List<string> DumpButtons()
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
                    if (b.Width > 400 || b.Height > 120) continue;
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

    private static bool TryGetByUia(IntPtr hwnd, out DRect rect)
    {
        rect = default;
        try
        {
            var title = WindowHelpers.GetTitle(hwnd);
            var process = WindowHelpers.GetProcessName(hwnd);
            var key = $"{process}|{title}";
            var processKey = process.ToLowerInvariant();

            lock (Gate)
            {
                if (Cache.TryGetValue(key, out var hit) && hit.ExpiresAtMs > Environment.TickCount64)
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
                Cache[key] = new CacheEntry(r, Environment.TickCount64 + ttl);
                if (found && process.Length > 0)
                {
                    if (AppRects.Count >= CacheLimit) TrimLocked(AppRects);
                    AppRects[processKey] = new CacheEntry(r, Environment.TickCount64 + LearnedTtlMs);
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
    private static void TrimLocked(Dictionary<string, CacheEntry> map)
    {
        var now = Environment.TickCount64;
        var expired = new List<string>();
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
                    string name, cls;
                    System.Windows.Rect bounds;
                    try
                    {
                        name = el.Current.Name ?? string.Empty;
                        cls = el.Current.ClassName ?? string.Empty;
                        bounds = el.Current.BoundingRectangle;
                    }
                    catch { continue; }

                    // Only real task buttons. This is what makes short CJK names safe:
                    // "微信" can never match the Start button or a tray flyout.
                    if (!cls.Contains("TaskListButton", StringComparison.OrdinalIgnoreCase)) continue;
                    if (name.Length == 0 || bounds.IsEmpty || bounds.Width <= 1) continue;
                    if (bounds.Width > 400 || bounds.Height > 120) continue;

                    var score = ScoreMatch(name, title, process, display);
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

        if (best < 0.6) match = null;
        return match != null;
    }

    /// <summary>
    /// The window count a taskbar button advertises, or 0 when it advertises none.
    /// "微信 - 2 个运行窗口" / "Chrome - 3 running windows". Parsed without a regex:
    /// this runs for every button on every snapshot.
    /// </summary>
    private static int ButtonWindowCount(string name)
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
        string buttonAppId = "", string windowAppId = "")
    {
        // IDENTITY BEFORE NAMING. When both sides expose an AUMID, equality is the answer:
        // it is exact, language-independent, and unaffected by the user renaming a window.
        // The name heuristics below stay as the fallback for plain Win32 windows.
        if (buttonAppId.Length > 0 && windowAppId.Length > 0
            && string.Equals(buttonAppId, windowAppId, StringComparison.OrdinalIgnoreCase))
            return 1.0;

        var stem = ButtonStem(buttonName);
        if (stem.Length == 0) return 0;

        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        // CJK names are 2-3 characters; the old ">= 4 chars" guard is why "微信" never
        // matched anything. Two characters inside a real task button are unambiguous.
        static bool Contains(string haystack, string needle) => haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);

        // a 1-character stem ("Q", "微") would match half the taskbar; require 2
        var loose = stem.Length >= 2;

        var pn = process.Trim();
        if (pn.Length > 0)
        {
            if (Same(stem, pn)) return 1.0;
            if (loose && (Contains(stem, pn) || Contains(pn, stem))) return 0.85;
        }

        var dn = display.Trim();
        if (dn.Length > 0)
        {
            if (Same(stem, dn)) return 1.0;
            if (loose && (Contains(stem, dn) || Contains(dn, stem))) return 0.9;
        }

        var t = title.Trim();
        if (t.Length > 0)
        {
            if (Same(stem, t)) return 0.95;
            if (loose && (Contains(stem, t) || Contains(t, stem))) return 0.8;
        }
        return 0.0;
    }
}
