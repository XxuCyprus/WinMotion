using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WinMotion;

/// <summary>
/// `WinMotion --probe`: answers the empirical questions the engine design depends on,
/// writing results to %LOCALAPPDATA%\WinMotion\probe.log. Runs headless-ish (creates
/// a few small test windows bottom-right) and exits by itself.
/// </summary>
internal static class ProbeRunner
{
    private static readonly string ProbeLog = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinMotion", "probe.log");

    private static readonly List<string> Results = new();

    /// <summary>GC root for T5's global WinEvent hook — a method-local delegate dies
    /// after the hook call and a GC during the pump window frees the callback.</summary>
    private static NativeMethods.WinEventDelegate? _destroyProc;

    public static void Run(bool auditDesktop)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ProbeLog)!);
        File.WriteAllText(ProbeLog, $"probe start {DateTime.Now:HH:mm:ss.fff}{Environment.NewLine}");
        Log.Verbose = true;

        OverlayHost? host = null;
        System.Diagnostics.Process? ext = null;
        var preExisting = new HashSet<int>(
            System.Diagnostics.Process.GetProcessesByName("mspaint").Select(p => p.Id));
        try
        {
            host = new OverlayHost();
            _ = host.Handle;
            host.ShowForFlight(IntPtr.Zero, true);

            var source = MakeTestWindow("WinMotion-Probe-Source", out var sourceRect);
            var vx = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
            var vy = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);

            // ---- T1: static thumbnail over colorkeyed host
            var hr = NativeMethods.DwmRegisterThumbnail(host.Handle, source.Handle, out var thumb);
            var t1 = new DRect(sourceRect.X - 40, sourceRect.Y, sourceRect.W / 2, sourceRect.H / 2);
            UpdateThumb(thumb, t1, vx, vy, 255);
            Pump(250);
            var bg = Sample((int)t1.CenterX, (int)t1.CenterY);
            var after = Sample((int)t1.CenterX, (int)t1.CenterY);
            // note: bg sampled after is intentional (same pixel); compare against the source color instead
            var t1Pass = IsBright(after);
            Add($"T1 colorkey-host thumbnail visible: {(t1Pass ? "PASS" : "FAIL")} (pixel {after}, registerHr=0x{hr:X8})");

            // ---- T2: animated update (smaller rect + half opacity) from "another thread"
            var t2 = new DRect(t1.X, t1.Y, t1.W * 0.5, t1.H * 0.5);
            var worker = new Thread(() => UpdateThumb(thumb, t2, vx, vy, 128));
            worker.Start();
            worker.Join();
            Pump(200);
            var mixed = Sample((int)t2.CenterX, (int)t2.CenterY);
            var t2Pass = IsBright(mixed) && mixed.B < 250; // half opacity over desktop = not pure white
            Add($"T2 cross-thread thumbnail update: {(t2Pass ? "PASS" : "FAIL")} (pixel {mixed})");

            // ---- T3: thumbnail of a MINIMIZED window
            _ = NativeMethods.SendMessageW(source.Handle, NativeMethods.WM_SYSCOMMAND, NativeMethods.SC_MINIMIZE, IntPtr.Zero);
            Pump(400);
            UpdateThumb(thumb, t1, vx, vy, 255);
            Pump(200);
            var iconicPixel = Sample((int)t1.CenterX, (int)t1.CenterY);
            var t3Pass = IsBright(iconicPixel);
            Add($"T3 thumbnail of minimized window: {(t3Pass ? "PASS" : "FAIL")} (pixel {iconicPixel})");

            // ---- T4: cloak hides a visible window
            _ = NativeMethods.SendMessageW(source.Handle, NativeMethods.WM_SYSCOMMAND, NativeMethods.SC_RESTORE, IntPtr.Zero);
            Pump(300);
            var cloakRect = sourceRect;
            var beforeCloak = Sample((int)cloakRect.CenterX, (int)cloakRect.CenterY);
            var one = 1;
            var cloakHr = NativeMethods.DwmSetWindowAttribute(source.Handle, NativeMethods.DWMWA_CLOAK, ref one, 4);
            Pump(250);
            var duringCloak = Sample((int)cloakRect.CenterX, (int)cloakRect.CenterY);
            var zero = 0;
            _ = NativeMethods.DwmSetWindowAttribute(source.Handle, NativeMethods.DWMWA_CLOAK, ref zero, 4);
            Pump(250);
            var afterUncloak = Sample((int)cloakRect.CenterX, (int)cloakRect.CenterY);
            var t4Pass = cloakHr == 0 && IsBright(beforeCloak) && !IsBright(duringCloak) && IsBright(afterUncloak);
            Add($"T4 cloak round-trip: {(t4Pass ? "PASS" : "FAIL")} (hr=0x{cloakHr:X8}, before {beforeCloak}, during {duringCloak}, after {afterUncloak})");

            // ---- T5: EVENT_OBJECT_DESTROY timing — is the hwnd still alive in the callback?
            DestroyProbeResult? destroyResult = null;
            // field root: a method-local delegate is dead after the hook call in
            // Release — a GC during the ~800ms pump window frees the thunk and the
            // next DESTROY event calls freed memory
            _destroyProc = (h, evt, hwnd, idObject, idChild, thread, time) =>
            {
                if (idObject != 0 || evt != NativeMethods.EVENT_OBJECT_DESTROY) return;
                var alive = NativeMethods.IsWindow(hwnd);
                NativeMethods.GetWindowRect(hwnd, out var r);
                var tHr = NativeMethods.DwmRegisterThumbnail(host.Handle, hwnd, out var tThumb);
                if (tHr == 0) _ = NativeMethods.DwmUnregisterThumbnail(tThumb);
                destroyResult = new DestroyProbeResult(alive, r.Right - r.Left, tHr);
            };
            var dHook = NativeMethods.SetWinEventHook(NativeMethods.EVENT_OBJECT_DESTROY,
                NativeMethods.EVENT_OBJECT_DESTROY, IntPtr.Zero, _destroyProc, 0, 0, NativeMethods.WINEVENT_OUTOFCONTEXT);
            var doomed = MakeTestWindow("WinMotion-Probe-Doomed", out _);
            Pump(300);
            doomed.Close();
            doomed.Dispose();
            Pump(500);
            if (dHook != IntPtr.Zero) NativeMethods.UnhookWinEvent(dHook);
            var dr = destroyResult;
            Add(dr == null
                ? "T5 destroy-event timing: FAIL (no event received)"
                : $"T5 destroy-event timing: hwndAlive={dr.Alive}, rectW={dr.Width}, thumbnailHr=0x{dr.ThumbHr:X8}");

            _ = NativeMethods.DwmUnregisterThumbnail(thumb);
            source.Dispose();

            // ---- T7: live desktop audit — which REAL windows on the user's desktop
            // refuse the dim right now (class + process + why)?
            // OFF BY DEFAULT. This dims every visible top-level window on the machine
            // (alpha 8) one by one; a crash halfway through leaves the desktop nearly
            // invisible. Only reachable via the explicit --probe-audit switch.
            if (auditDesktop)
            {
                Add("T7 live desktop dim audit (--probe-audit):");
                EnumDesktopWindowsAudit();
            }
            else
            {
                Add("T7 live desktop dim audit: skipped (pass --probe-audit to run it)");
            }

            // ---- T6: can we toggle DWM transitions on ANOTHER process's window?
            // (cloaking is denied cross-process; if transitions toggling works, the
            // native show/hide transition can be suppressed during our animation)
            // NOTE: only ever kill mspaint instances WE started — the user may have
            // one open with unsaved work.
            try
            {
                ext = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "mspaint.exe",
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                // A missing mspaint is a skipped test, not a crashed probe — the old code
                // let Start() throw straight into the outer catch, which abandoned every
                // remaining test AND skipped the state hand-back below.
                Add($"T6 could not start mspaint: {ex.Message}");
            }
            IntPtr extHwnd = IntPtr.Zero;
            for (var i = 0; i < 40 && extHwnd == IntPtr.Zero; i++)
            {
                Pump(100);
                try
                {
                    if (ext == null) break;      // Start() failed above — nothing to wait for
                    ext.Refresh();
                    extHwnd = ext.MainWindowHandle;
                }
                catch { /* process may have exited */ }
            }
            if (extHwnd != IntPtr.Zero)
            {
                var one1 = 1;
                var tHr = NativeMethods.DwmSetWindowAttribute(extHwnd, NativeMethods.DWMWA_TRANSITIONS_FORCEDISABLED, ref one1, 4);
                var zero1 = 0;
                var fHr = NativeMethods.DwmSetWindowAttribute(extHwnd, NativeMethods.DWMWA_TRANSITIONS_FORCEDISABLED, ref zero1, 4);
                Add($"T6 cross-process TRANSITIONS_FORCEDISABLED: {(tHr == 0 && fHr == 0 ? "PASS" : "FAIL")} (set=0x{tHr:X8} clear=0x{fHr:X8})");
            }
            else
            {
                Add("T6 cross-process TRANSITIONS_FORCEDISABLED: SKIP (mspaint window not found)");
            }
        }
        catch (Exception ex)
        {
            Add($"probe crashed: {ex}");
        }
        finally
        {
            // State hand-back has to survive a throw. The probe dims REAL windows and
            // toggles DWM attributes on OTHER processes' windows; this block used to sit
            // at the end of the try, so any exception above — a missing mspaint was enough
            // — left the user's desktop dimmed until the next start's ledger recovery.
            try
            {
                // Only the instance THIS probe started. Killing by name difference also
                // killed a mspaint the user opened themselves while the probe was running,
                // with whatever they had drawn in it.
                if (ext != null && !preExisting.Contains(ext.Id)) ext.Kill();
            }
            catch { /* best-effort cleanup */ }
            try { WindowDimmer.RestoreAllAsync(); } catch { }
            try { WindowDimmer.FlushWrites(1500); } catch { }
            try { host?.Dispose(); } catch { }
        }

        Add("PROBE-DONE");
        File.AppendAllLines(ProbeLog, Results);
    }

    /// <summary>
    /// `--measure &lt;hwnd&gt;`: what rectangle does a DWM thumbnail of this window actually
    /// represent? GetWindowRect includes the invisible resize borders (11px/side at
    /// 150% DPI), the visible frame does not. The animation aims the copy at a
    /// destination rectangle, so this one answer decides whether the landing rect must
    /// be GetWindowRect or DWMWA_EXTENDED_FRAME_BOUNDS — guessing it wrong puts a
    /// visible 11px snap at every hand-over.
    /// </summary>
    public static void Measure(IntPtr hwnd)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ProbeLog)!);
        var lines = new List<string>();
        void W(string s) => lines.Add(s);

        try
        {
            if (!NativeMethods.IsWindow(hwnd))
            {
                W($"MEASURE-FAIL: 0x{hwnd:X} is not a window");
            }
            else
            {
                var full = WindowHelpers.GetRect(hwnd);
                var visible = WindowHelpers.GetVisibleRect(hwnd);
                W($"window 0x{hwnd:X} [{WindowHelpers.GetProcessName(hwnd)}|{WindowHelpers.GetClassName(hwnd)}]");
                W($"  GetWindowRect         : {full.X:F0},{full.Y:F0} {full.W:F0}x{full.H:F0}");
                W($"  EXTENDED_FRAME_BOUNDS : {visible.X:F0},{visible.Y:F0} {visible.W:F0}x{visible.H:F0}");
                W($"  inset                 : L{visible.X - full.X:F0} T{visible.Y - full.Y:F0} "
                  + $"R{full.Right - visible.Right:F0} B{full.Bottom - visible.Bottom:F0}");

                using var host = new OverlayHost();
                _ = host.Handle;
                var hr = NativeMethods.DwmRegisterThumbnail(host.Handle, hwnd, out var thumb);
                if (hr != 0)
                {
                    W($"  thumbnail register    : FAILED 0x{hr:X8}");
                }
                else
                {
                    var qhr = NativeMethods.DwmQueryThumbnailSourceSize(thumb, out var size);
                    W($"  thumbnail source size : hr=0x{qhr:X8} {size.cx}x{size.cy}");
                    W($"  matches full rect     : {(size.cx == (int)full.W && size.cy == (int)full.H ? "YES" : "no")}");
                    W($"  matches visible rect  : {(size.cx == (int)visible.W && size.cy == (int)visible.H ? "YES" : "no")}");
                    _ = NativeMethods.DwmUnregisterThumbnail(thumb);
                }
            }
        }
        catch (Exception ex)
        {
            W($"MEASURE-CRASH: {ex}");
        }

        W("MEASURE-DONE");
        File.WriteAllLines(ProbeLog, lines);
        Console.WriteLine(ProbeLog);
    }

    /// <summary>
    /// `--taskbar-dump`: read-only. Prints every button-shaped taskbar element and, for
    /// every visible top-level window, which button the resolver picks. This is how the
    /// "微信最小化飞到了 QQ" class of bug is checked against reality instead of guessed.
    /// </summary>
    public static void TaskbarDump()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ProbeLog)!);
        var lines = new List<string> { $"taskbar dump {DateTime.Now:HH:mm:ss.fff}" };

        lines.Add("taskbar buttons:");
        lines.AddRange(TaskbarLocator.DumpButtons());

        // Build the real snapshot first, then read its pairing — this dump is how the
        // pairing the hook actually uses is checked against the desktop.
        TaskbarLocator.RefreshSnapshot();
        var snap = TaskbarLocator.SnapshotWithAt(out var snapAt);
        lines.Add($"snapshot: {snap.Length} button(s), paired={snap.Count(b => b.Hwnd != IntPtr.Zero)}, at={snapAt}");
        lines.Add("windows:");
        NativeMethods.EnumWindows((h, _) =>
        {
            try
            {
                if (!NativeMethods.IsWindowVisible(h) || NativeMethods.IsIconic(h)) return true;
                if (NativeMethods.GetAncestor(h, NativeMethods.GA_ROOT) != h) return true;
                var title = WindowHelpers.GetTitle(h);
                if (title.Length == 0) return true;
                var process = WindowHelpers.GetProcessName(h);
                var display = WindowHelpers.GetAppDisplayName(h);
                var appId = WindowHelpers.GetAppUserModelId(h);
                var exe = WindowHelpers.GetExePath(h);
                var matched = default(TaskbarLocator.Button);
                var found = false;
                foreach (var b in snap)
                {
                    if (b.Hwnd != h || !b.Rect.IsValid) continue;
                    matched = b;
                    found = true;
                    break;
                }
                var rect = matched.Rect;
                var ok = found || TaskbarLocator.TryGetIconForWindow(h, out rect);
                lines.Add($"  0x{h.ToInt64():X} [{process} | '{display}' | '{title}' | appid='{appId}' | exe='{exe}'] → "
                          + (ok ? $"({rect.X:F0},{rect.Y:F0} {rect.W:F0}x{rect.H:F0}) button='{matched.Name}' snap={snapAt}" : "UNKNOWN"));
                if (!ok)
                {
                    var uia = TaskbarLocator.TryGetByUiaPublic(h, out var u);
                    var why = process.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase) ? "helper (TextInputHost)"
                        : process.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) ? "UWP frame host"
                        : WindowFilter.IsIgnoredClass(h) ? "ignored class"
                        : "no button pair";
                    lines.Add($"      reason: {why}; UIA walk: {(uia ? $"({u.X:F0},{u.Y:F0} {u.W:F0}x{u.H:F0})" : "no match")}");
                }
            }
            catch { }
            return true;
        }, IntPtr.Zero);

        lines.Add("TASKBAR-DUMP-DONE");
        File.WriteAllLines(ProbeLog, lines);
        Console.WriteLine(ProbeLog);
    }

    /// <summary>
    /// Read-only: what rectangles does the shell report for the desktop's items?
    /// Answers "why did the seed have the wrong size" without guessing at IconSize — the
    /// registry stores a preference, UIA stores what is actually on screen.
    /// </summary>
    /// <summary>Visible top-level windows in z-order (top first). Read-only.</summary>
    public static void ZOrder()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ProbeLog)!);
        var lines = new List<string> { $"zorder {DateTime.Now:HH:mm:ss.fff}" };
        var idx = 0;
        NativeMethods.EnumWindows((h, _) =>
        {
            if (!NativeMethods.IsWindowVisible(h)) return true;
            var t = NativeMethods.GetTitle(h);
            if (string.IsNullOrWhiteSpace(t)) return true;
            var c = NativeMethods.GetClassName(h);
            lines.Add($"  {idx,3} 0x{h.ToInt64():X8} [{c}] {t}");
            idx++;
            return true;
        }, IntPtr.Zero);
        lines.Add("zorder-done");
        File.WriteAllLines(ProbeLog, lines);
        Console.WriteLine(string.Join(Environment.NewLine, lines));
    }

    public static void DesktopDump()
    {
        var lines = new List<string>();
        try
        {
            lines.Add($"desktop dump {DateTime.Now:HH:mm:ss.fff}");
            foreach (var (name, rect) in TaskbarLocator.DesktopItems())
                lines.Add($"  '{name}' ({rect.X:F0},{rect.Y:F0} {rect.W:F0}x{rect.H:F0})");
            if (lines.Count == 1) lines.Add("  (no items exposed by the shell)");
            // the SINGLE-call hit test the open path uses, exercised against the first item
            var first = TaskbarLocator.DesktopItems().FirstOrDefault();
            var lv = TaskbarLocator.DesktopListViewHwnd();
            lines.Add($"listview 0x{lv.ToInt64():X}");
            if (first.Rect.IsValid)
            {
                // Both paths with their own timings: MSAA (COM proxy, preferred) and the
                // native ListView messages (fallback). A disagreement is a bug in one.
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var mHit = DesktopAccessible.TryGetItemAt(lv, first.Rect.Center, out var mr, out var mn, out var mWhy);
                var mMs = sw.ElapsedMilliseconds;
                sw.Restart();
                var lHit = TaskbarLocator.TryGetDesktopItemAtLvm(lv, first.Rect.Center, out var lr, out var ln, out var lWhy);
                var lMs = sw.ElapsedMilliseconds;
                lines.Add($"hit test at '{first.Name}' centre:");
                lines.Add($"  msaa: {(mHit ? $"'{mn}' {mr.W:F0}x{mr.H:F0}" : "miss")} ({mWhy}, {mMs}ms)");
                lines.Add($"  lvm : {(lHit ? $"'{ln}' {lr.W:F0}x{lr.H:F0}" : "miss")} ({lWhy}, {lMs}ms)");
                var hit = TaskbarLocator.TryGetDesktopItemAt(first.Rect.Center, out var hr, out var hn, out var why);
                lines.Add($"  path: {(hit ? $"'{hn}' {hr.W:F0}x{hr.H:F0} via {why}" : $"none ({why})")}");
            }
        }
        catch (Exception ex)
        {
            lines.Add($"FAILED: {ex.GetType().Name}: {ex.Message}");
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ProbeLog)!);
            File.WriteAllLines(ProbeLog, lines);
        }
        catch { /* the console below is the fallback channel */ }
        try { Console.WriteLine(string.Join(Environment.NewLine, lines)); } catch { }
    }

    private static void EnumDesktopWindowsAudit()
    {
        NativeMethods.EnumWindows((hWnd, lParam) =>
        {
            try
            {
                if (!NativeMethods.IsWindowVisible(hWnd) || NativeMethods.IsIconic(hWnd)) return true;
                if (NativeMethods.GetAncestor(hWnd, NativeMethods.GA_ROOT) != hWnd) return true;
                var cls = NativeMethods.GetClassName(hWnd);
                var title = NativeMethods.GetTitle(hWnd);
                var proc = WindowHelpers.GetProcessName(hWnd);
                var ex = NativeMethods.GetWindowLong(hWnd, NativeMethods.GWL_EXSTYLE);
                var layered = (ex & NativeMethods.WS_EX_LAYERED) != 0;

                var ok = WindowDimmer.HideCore(hWnd, allowVisible: true);
                var restored = WindowDimmer.RestoreCore(hWnd);
                // RestoreCore defers (false) on a hung owner — the entry stays and the
                // window rides dark. Retry a few times before reporting; the sweep
                // after the loop catches whatever a frozen owner still holds.
                for (var i = 0; !restored && i < 10; i++)
                {
                    Thread.Sleep(120);
                    restored = WindowDimmer.RestoreCore(hWnd);
                }
                var why = !ok ? (layered ? "already-layered (borrow failed: ULW?)"
                                         : "SetWindowLong refused (elevated?)")
                    : restored ? "OK"
                    : "DIM DEFERRED (owner hung — swept at end)";
                if (title.Length == 0 && !ok) return true; // hide noise unless it refused
                Add($"  [{proc}] {cls} '{(title.Length > 24 ? title[..24] : title)}' -> {why}");
            }
            catch { /* audit is best-effort */ }
            return true;
        }, IntPtr.Zero);
    }

    private sealed record DestroyProbeResult(bool Alive, int Width, int ThumbHr);

    private static Form MakeTestWindow(string title, out DRect rect)
    {
        var f = new Form
        {
            Text = title,
            StartPosition = FormStartPosition.Manual,
            BackColor = Color.White,
            FormBorderStyle = FormBorderStyle.Sizable,
            ShowInTaskbar = false,
        };
        var vsW = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
        var vsH = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);
        f.Bounds = new Rectangle(vsW - 460, vsH - 360, 400, 300);
        f.Show();
        Application.DoEvents();
        NativeMethods.GetWindowRect(f.Handle, out var r);
        rect = DRect.From(r);
        return f;
    }

    private static void UpdateThumb(IntPtr thumb, DRect rect, int vx, int vy, byte opacity)
    {
        var props = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = NativeMethods.DWM_TNP_RECTDESTINATION | NativeMethods.DWM_TNP_OPACITY
                      | NativeMethods.DWM_TNP_VISIBLE | NativeMethods.DWM_TNP_SOURCECLIENTAREAONLY,
            rcDestination = new NativeMethods.RECT
            {
                Left = (int)rect.X - vx,
                Top = (int)rect.Y - vy,
                Right = (int)rect.Right - vx,
                Bottom = (int)rect.Bottom - vy,
            },
            opacity = opacity,
            fVisible = 1,
            fSourceClientAreaOnly = 0,
        };
        _ = NativeMethods.DwmUpdateThumbnailProperties(thumb, ref props);
    }

    private static Color Sample(int x, int y)
    {
        using var bmp = new Bitmap(1, 1);
        using var g = Graphics.FromImage(bmp);
        g.CopyFromScreen(x, y, 0, 0, new Size(1, 1));
        return bmp.GetPixel(0, 0);
    }

    private static bool IsBright(Color c) => c.R > 180 && c.G > 180 && c.B > 180;

    private static void Pump(int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Application.DoEvents();
            Thread.Sleep(8);
        }
    }

    private static void Add(string line)
    {
        Results.Add(line);
        File.AppendAllText(ProbeLog, line + Environment.NewLine);
    }
}
