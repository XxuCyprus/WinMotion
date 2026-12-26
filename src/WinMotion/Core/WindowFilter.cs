using System.Collections.Concurrent;

namespace WinMotion;

/// <summary>Decides which windows get animated and which are left alone.</summary>
internal static class WindowFilter
{
    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "#32768",                 // menus
        "tooltips_class32",
        "SysShadow",
        "MSCTFIME UI",
        "Default IME",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Progman",
        "WorkerW",
        "Windows.UI.Core.CoreWindow",     // UWP content window + Start menu/search hosts
        "XamlExplorerHostIslandWindow",   // Win11 shell hosts
        "TaskListThumbnailWnd",
        "MultitaskingViewFrame",          // Win10/11 Alt-Tab + Task View host — dimming
                                          // this makes the switcher itself invisible
        "TaskSwitcherWnd",                // older Alt-Tab host
        "Shell_InputSwitchTopLevelWindow",// Win+Space input switcher
        "ForegroundStaging",
        "ApplicationFrameInputSinkWindow",
        "SHELLDLL_DefView",
        "KAccountWnd_Kso_classname_qingSdk",      // WPS account-SDK popup plumbing
        "__#_ACCOUNTSDK WINIPC CHANNEL NAME_#__", // WPS account IPC channel window
        "Shell Preview Extension Temporary Parent", // preview-handler temp host (prevhost)
        "Windows.Internal.Shell.TabProxyWindow",  // explorer tab proxy
        "Microsoft.IME.UIManager.CandidateWindow.Host", // IME candidate-bar host: shows/hides
                                                          // on every typing burst (116 SHOWs/day
                                                          // measured) — pure log noise
        "EdgeUiInputWndClass",                    // shell input-UI hosts (touch keyboard/IME)
        "EdgeUiInputTopWndClass",
        "URL Moniker Notification Window",        // explorer plumbing — CreateWindowEx storms on every folder open
        "WinUI_urlmonMessageWindow",              // explorer WinUI plumbing
        "ShellHandwritingWorkerWindowClass",      // explorer ink helper
        "TopLevelWindowForOverflowXamlIsland",    // taskbar tray overflow flyout (shell helper)
        "SystemUserAdapterWindowClass",           // shell system-user adapter helper

        // Pure plumbing that LOOKS like a captioned window and used to take the full dim
        // budget and sender lanes away from the real window during cold starts
        // (measured: OfficePowerManagerWindow ~220-400ms each, Chrome_MessageWindow
        // 1985ms, urlmonMessageWindow 1015ms, XAMLMessageWindowClass, DcppUserAdapter...).
        "urlmonMessageWindow",
        "Chrome_MessageWindow",
        "OfficePowerManagerWindow",
        "XAMLMessageWindowClass",
        "DcppUserAdapterWindowClass",

        // Screen-capture surfaces (Win+Shift+S and the standalone snipping tool). The
        // press path has its own guard, but the DIM does not: these windows are created
        // and shown exactly like an app, so a full-screen overlay that is already layered
        // (alpha 0 → it fades itself in) got its alpha rewritten to ours and the whole
        // selection surface turned invisible. Being wrong here costs an animation.
        "ScreenClippingHost",
        "SnippingTool",
        "ScreenClipper",
        "SnipOverlayRootWindow",
        "SnipOverlayHost",
        "ScreenClippingWindow",
    };

    /// <summary>Class-name prefixes of pure plumbing windows: never shown to the user,
    /// but dimming them blacks out their owner process's real popups for the 1.5s leak
    /// window and storms its threads with cross-process style writes (2485 measured
    /// watchdog restores for the Qt dispatcher widget alone).</summary>
    private static readonly string[] IgnoredClassPrefixes =
    {
        "QEventDispatcherWin32_Internal_Widget", // Qt message-dispatcher helper (numeric suffix per process)
        "EdgeUiInput",                            // shell input-UI family
        "SnipOverlay",                            // snipping overlay family (spelling varies by build)
        "SnippingOverlay",                        // older / Insider spelling
        "OfficePowerManagerWindow",               // Office power/message helper (suffix variants)
        "urlmonMessageWindow",                    // URL moniker plumbing window
        "Chrome_MessageWindow",                   // Chromium message-only plumbing
        "XAMLMessageWindow",                      // XAML message helper
        "DcppUserAdapterWindow",                  // shell adapter helper
        "Windows Terminal ",                      // per-instance Terminal IPC helper (space + GUID)
    };

    public static bool IsTopLevel(IntPtr hwnd)
    {
        if (NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT) != hwnd) return false;
        if (NativeMethods.GetAncestor(hwnd, NativeMethods.GA_PARENT) == NativeMethods.HWND_MESSAGE) return false;
        return true;
    }

    /// <summary>
    /// True for windows that behave like "real" app windows: they have a caption or an
    /// explicit taskbar presence. Popup menus, dropdowns and similar transient surfaces
    /// fail this test and are never cloaked or animated.
    /// </summary>
    public static bool LooksLikeAppWindow(IntPtr hwnd)
    {
        var style = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE);
        var exStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);

        if ((style & NativeMethods.WS_CHILD) != 0) return false;
        if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0) return false;
        if (IsExplorerHelper(hwnd)) return false;
        // Chromium/Electron helper windows are created like real windows but have no
        // taskbar identity and only consume dim lanes / ledger entries. Chrome_WidgetWin_0
        // is deliberately NOT excluded here: CEF apps (WeChatAppEx) publish their MAIN
        // window under that class, and excluding the whole class made every one of them
        // permanently unanimated. Style/owner checks below already reject the real
        // helpers (tool windows, owned popups); IsPrimeCreate gives the rest the low budget.
        var cls = WindowHelpers.GetClassName(hwnd);
        if (cls.Contains("Crashpad", StringComparison.OrdinalIgnoreCase)
            || cls.Contains("SessionEndWatcher", StringComparison.OrdinalIgnoreCase)) return false;
        if ((style & NativeMethods.WS_CAPTION) != 0) return true;
        if ((exStyle & NativeMethods.WS_EX_APPWINDOW) != 0) return true;
        // Frameless app windows (kiosk-style, some launchers): thick-framed, non-popup.
        if ((style & NativeMethods.WS_THICKFRAME) != 0 && (style & NativeMethods.WS_POPUP) == 0) return true;
        return false;
    }

    public static bool IsIgnoredClass(IntPtr hwnd) => IsIgnoredClassName(WindowHelpers.GetClassName(hwnd));

    /// <summary>Explorer hosts dozens of plumbing windows; only real folder windows may
    /// take part in dimming/animation. Without this, one folder open created 15 helper
    /// windows and 32 refused dims in a single burst.</summary>
    public static bool IsExplorerHelper(IntPtr hwnd)
    {
        var cls = WindowHelpers.GetClassName(hwnd);
        if (cls is "CabinetWClass" or "ExploreWClass") return false;
        var proc = WindowHelpers.GetProcessName(hwnd);
        return proc.Equals("explorer", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Is this create a "prime" app window that deserves the full retry budget?
    /// Tool/helper/popup windows get one low-priority attempt only.
    /// </summary>
    public static bool IsPrimeCreate(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd)) return false;
        if (IsIgnoredClass(hwnd)) return false;
        var style = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE);
        var ex = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
        if ((ex & NativeMethods.WS_EX_TOOLWINDOW) != 0) return false;
        if ((ex & NativeMethods.WS_EX_NOACTIVATE) != 0) return false;
        if (NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) != IntPtr.Zero) return false;
        if (IsExplorerHelper(hwnd)) return false;
        var cls = WindowHelpers.GetClassName(hwnd);
        if (cls.Contains("Crashpad", StringComparison.OrdinalIgnoreCase)
            || cls.Contains("SessionEndWatcher", StringComparison.OrdinalIgnoreCase)) return false;
        if ((style & NativeMethods.WS_CAPTION) == 0 && (ex & NativeMethods.WS_EX_APPWINDOW) == 0
            && !((style & NativeMethods.WS_THICKFRAME) != 0 && (style & NativeMethods.WS_POPUP) == 0))
            return false;
        // A bare WS_CAPTION with no system menu / minimize box / app-window bit is a
        // message or plumbing window (message-only hosts, power managers, update
        // helpers). Real top-level app windows almost always carry at least one of these;
        // without this test they took the FULL retry runway, each refused attempt
        // blocking a sender lane for hundreds of milliseconds during a cold start.
        return (style & NativeMethods.WS_SYSMENU) != 0
               || (style & NativeMethods.WS_MINIMIZEBOX) != 0
               || (ex & NativeMethods.WS_EX_APPWINDOW) != 0
               || ((style & NativeMethods.WS_THICKFRAME) != 0 && (style & NativeMethods.WS_POPUP) == 0);
    }

    /// <summary>
    /// Shell surfaces we must never touch. Split out from the handle overload so the rule
    /// is directly assertable (a dimmed Alt-Tab host is an invisible switcher).
    /// </summary>
    public static bool IsIgnoredClassName(string? className)
        => !string.IsNullOrEmpty(className)
           && (IgnoredClasses.Contains(className)
               || Array.Exists(IgnoredClassPrefixes,
                   p => className.StartsWith(p, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Full-screen borderless windows (games) are skipped entirely.
    ///
    /// The MAXIMIZED check is not a nicety, it is the only stable fact in this test.
    /// Everything else here is read from the instant the caller happens to ask, and an
    /// app resizing itself from a small frame to a maximized one passes through frames
    /// that genuinely are borderless and genuinely do cover the monitor. Judging those
    /// frames as "fullscreen" cancelled take-overs that had already succeeded: measured
    /// on PhotoCraft cold start, the window flipped True/False four times inside 158ms
    /// (t=877 borderless 2904x1824 → True, t=1002 caption → False, t=1035 → True,
    /// t=1053 settled 2904x1728 → False). A maximized window can never be a full-screen
    /// game — it lives in the working area of a monitor that still has a taskbar — and
    /// its zoom state is already set when the frame arrives, so asking it first turns a
    /// coin flip into a fact.
    /// </summary>
    public static bool IsFullscreen(IntPtr hwnd)
    {
        var rect = WindowHelpers.GetRect(hwnd);
        if (!rect.IsValid) return false;
        if (NativeMethods.IsZoomed(hwnd)) return false;   // maximized ≠ full-screen
        var mi = new NativeMethods.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfoW(NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST), ref mi))
            return false;
        var style = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE);
        if ((style & NativeMethods.WS_CAPTION) != 0) return false; // borderless check
        return rect.X <= mi.rcMonitor.Left && rect.Y <= mi.rcMonitor.Top
            && rect.Right >= mi.rcMonitor.Right && rect.Bottom >= mi.rcMonitor.Bottom;
    }
}

internal static class WindowHelpers
{
    public static string GetClassName(IntPtr hwnd) => NativeMethods.GetClassName(hwnd);
    public static string GetTitle(IntPtr hwnd) => NativeMethods.GetTitle(hwnd);

    public static DRect GetRect(IntPtr hwnd)
    {
        if (!NativeMethods.GetWindowRect(hwnd, out var r)) return default;
        return DRect.From(r);
    }

    /// <summary>
    /// The rectangle the user actually sees. GetWindowRect includes the invisible
    /// resize borders (measured 11px per side at 150% DPI), and a DWM thumbnail is a
    /// picture of the visible window — aiming it at GetWindowRect stretches the copy
    /// outward, so the real window appears to shrink by that margin at hand-over.
    /// Falls back to GetWindowRect when DWM has nothing to say (cloaked/destroyed).
    /// </summary>
    public static DRect GetVisibleRect(IntPtr hwnd)
    {
        var size = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.RECT>();
        if (NativeMethods.DwmGetWindowAttributeRect(
                hwnd, NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS, out var r, size) == 0)
        {
            var d = DRect.From(r);
            if (d.IsValid) return d;
        }
        return GetRect(hwnd);
    }

    /// <summary>
    /// Where an ICONIC window will reappear. Once a window is minimized, every live query
    /// — GetWindowRect, DWMWA_EXTENDED_FRAME_BOUNDS — answers the -32000 sentinel, and a
    /// minimize that cannot name its starting rectangle falls back to the native genie.
    /// That is the whole "有的窗口最小化没有动画" family: a window we never saw on screen
    /// (it was already minimized when WinMotion started) has no cached rect either.
    ///
    /// WINDOWPLACEMENT.rcNormalPosition is the documented answer for exactly this case.
    /// Caveat it cannot avoid: for a window that was MAXIMIZED before being minimized the
    /// placement reports the restore-state rectangle, which is smaller than what the user
    /// saw. It is still a far better origin than "give up".
    /// </summary>
    /// <summary>
    /// Pure restore-rect decision. When a window was MAXIMIZED before being minimized,
    /// GetWindowPlacement reports showCmd = SW_SHOWMINIMIZED and flag
    /// WPF_RESTORETOMAXIMIZED (0x2) — the old check for showCmd == SW_SHOWMAXIMIZED was
    /// never true for an iconic window, so every "maximize → minimize → restore" flew
    /// the copy to the old normal rectangle and snapped at hand-over.
    /// </summary>
    public static DRect ResolveRestoreRect(int showCmd, int flags, NativeMethods.RECT normal,
        NativeMethods.RECT work, NativeMethods.RECT monitor)
    {
        const int SW_SHOWMAXIMIZED = 3;
        const int WPF_RESTORETOMAXIMIZED = 0x2;
        var d = DRect.From(normal);
        var normalValid = d.IsValid && d.W >= 60 && d.H >= 40 && d.X > -20000 && d.Y > -20000;
        var workRect = DRect.From(work);
        var fullRect = DRect.From(monitor);
        var maximized = (flags & WPF_RESTORETOMAXIMIZED) != 0 || showCmd == SW_SHOWMAXIMIZED;

        // Fullscreen-before-minimize: a borderless normal rectangle that covers the
        // monitor. Judged from the placement data, because IsFullscreen on an iconic
        // window reads the -32000 sentinel and always answered false.
        var fullscreen = normalValid && !maximized
                         && d.X <= fullRect.X && d.Y <= fullRect.Y
                         && d.Right >= fullRect.Right && d.Bottom >= fullRect.Bottom;

        if (maximized && workRect.IsOnScreen) return workRect;
        if (fullscreen && fullRect.IsOnScreen) return fullRect;
        if (!normalValid) return default;
        return d;
    }

    public static DRect GetRestoreRect(IntPtr hwnd)
    {
        try
        {
            var p = new NativeMethods.WINDOWPLACEMENT
            {
                length = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>(),
            };
            if (!NativeMethods.GetWindowPlacement(hwnd, ref p)) return default;
            // Monitor from the NORMAL rectangle, not from the window: an iconic window's
            // monitor lookup follows the -32000 icon position on some setups.
            var r = p.rcNormalPosition;
            var mon = NativeMethods.MonitorFromRect(ref r, NativeMethods.MONITOR_DEFAULTTONEAREST);
            var mi = new NativeMethods.MONITORINFO
            {
                cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>(),
            };
            if (mon == IntPtr.Zero || !NativeMethods.GetMonitorInfoW(mon, ref mi)) return default;
            // A fullscreen borderless window has no caption; a normal window's style is
            // checked so a maximized normal app is never mistaken for fullscreen.
            var style = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE);
            var normal = p.rcNormalPosition;
            var candidate = ResolveRestoreRect(p.showCmd, p.flags, normal, mi.rcWork, mi.rcMonitor);
            if ((style & NativeMethods.WS_CAPTION) == 0
                && (p.flags & 0x2) == 0 && p.showCmd != 3)
            {
                var monitor = DRect.From(mi.rcMonitor);
                var d = DRect.From(normal);
                if (monitor.IsOnScreen && d.IsValid
                    && d.X <= monitor.X && d.Y <= monitor.Y
                    && d.Right >= monitor.Right && d.Bottom >= monitor.Bottom)
                    return monitor;
            }
            return candidate;
        }
        catch { return default; }
    }

    public static uint GetProcessId(IntPtr hwnd)
    {
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        return pid;
    }

    /// <summary>Keyed by (pid, process creation time): a recycled pid must never inherit
    /// the previous owner's AUMID — that would pair a taskbar button with an unrelated
    /// window, which is the one failure mode worse than having no animation at all.</summary>
    private static readonly ConcurrentDictionary<(uint Pid, long Created), string> AppIds = new();
    private static readonly ConcurrentDictionary<IntPtr, (string Id, long AtMs)> WindowAppIds = new();

    /// <summary>
    /// Window AUMID from the window's own property store. Packaged apps hosted by
    /// ApplicationFrameHost (Settings, Photos, Calculator) carry their own AUMID on the
    /// frame window — reading the PROCESS AUMID returned ApplicationFrameHost's, which
    /// never matched the button's "Appid: ...!..." identity.
    /// </summary>
    private static string LookupWindowAppId(IntPtr hwnd)
    {
        try
        {
            var iid = typeof(NativeMethods.IPropertyStore).GUID;
            if (NativeMethods.SHGetPropertyStoreForWindow(hwnd, ref iid, out var store) != 0
                || store == null) return string.Empty;
            try
            {
                var key = new NativeMethods.PROPERTYKEY
                {
                    FormatId = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"),
                    PropertyId = 5, // PKEY_AppUserModel_ID
                };
                if (store.GetValue(ref key, out var pv) != 0) return string.Empty;
                try
                {
                    if (pv.VarType != 31 /* VT_LPWSTR */ || pv.Value1 == IntPtr.Zero) return string.Empty;
                    return System.Runtime.InteropServices.Marshal.PtrToStringUni(pv.Value1) ?? string.Empty;
                }
                finally
                {
                    NativeMethods.PropVariantClear(ref pv);
                }
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.ReleaseComObject(store);
            }
        }
        catch { return string.Empty; }
    }

    public static string GetAppUserModelId(IntPtr hwnd)
    {
        var now = Environment.TickCount64;
        if (WindowAppIds.TryGetValue(hwnd, out var cached) && now - cached.AtMs < 30_000)
            return cached.Id;
        var winId = LookupWindowAppId(hwnd);
        if (winId.Length == 0) winId = GetProcessAppUserModelId(hwnd);
        if (WindowAppIds.Count > 1024) WindowAppIds.Clear();
        WindowAppIds[hwnd] = (winId, now);
        return winId;
    }

    private static string GetProcessAppUserModelId(IntPtr hwnd)
    {
        var pid = GetProcessId(hwnd);
        if (pid == 0) return string.Empty;
        if (AppIds.Count > 512) AppIds.Clear();
        var h = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return string.Empty;
        try
        {
            var created = NativeMethods.GetProcessTimes(h, out var c, out _, out _, out _) ? c : 0L;
            return AppIds.GetOrAdd((pid, created), _ => LookupAppId(h));
        }
        finally
        {
            NativeMethods.CloseHandle(h);
        }
    }

    private static string LookupAppId(IntPtr process)
    {
        try
        {
            uint len = 0;
            var hr = NativeMethods.GetApplicationUserModelId(process, ref len, null);
            if (len is 0 or > 1024) return string.Empty;
            var sb = new System.Text.StringBuilder((int)len);
            hr = NativeMethods.GetApplicationUserModelId(process, ref len, sb);
            return hr == 0 ? sb.ToString() : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static readonly ConcurrentDictionary<(uint Pid, long Created), string> ExePaths = new();

    /// <summary>Process creation FILETIME (UTC) for the window's process, or 0 when the
    /// process cannot be queried (elevated/protected). Used by the causal launch-target
    /// test: a process that started after the press IS the app the shortcut launched.</summary>
    public static long GetProcessStartFileTime(IntPtr hwnd)
    {
        var pid = GetProcessId(hwnd);
        if (pid == 0) return 0;
        var h = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return 0;
        try
        {
            return NativeMethods.GetProcessTimes(h, out var c, out _, out _, out _) ? c : 0L;
        }
        finally { NativeMethods.CloseHandle(h); }
    }

    /// <summary>Full executable path of the window's process (cached per pid+creation).</summary>
    public static string GetExePath(IntPtr hwnd)
    {
        var pid = GetProcessId(hwnd);
        if (pid == 0) return string.Empty;
        var h = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return string.Empty;
        try
        {
            var created = NativeMethods.GetProcessTimes(h, out var c, out _, out _, out _) ? c : 0L;
            if (ExePaths.Count > 512) ExePaths.Clear();
            return ExePaths.GetOrAdd((pid, created), _ =>
            {
                try
                {
                    var sb = new System.Text.StringBuilder(1024);
                    uint len = (uint)sb.Capacity;
                    return NativeMethods.QueryFullProcessImageNameW(h, 0, sb, ref len) ? sb.ToString() : string.Empty;
                }
                catch { return string.Empty; }
            });
        }
        finally { NativeMethods.CloseHandle(h); }
    }

    private static readonly ConcurrentDictionary<(uint Pid, long Created), string> ProcessNames = new();

    private static (uint Pid, long Created) ProcessKey(IntPtr hwnd)
    {
        var pid = GetProcessId(hwnd);
        if (pid == 0) return (0, 0);
        var h = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return (pid, 0);
        try
        {
            var created = NativeMethods.GetProcessTimes(h, out var c, out _, out _, out _) ? c : 0L;
            return (pid, created);
        }
        finally { NativeMethods.CloseHandle(h); }
    }

    public static string GetProcessName(IntPtr hwnd)
    {
        var key = ProcessKey(hwnd);
        if (key.Pid == 0) return string.Empty;
        if (ProcessNames.Count > 512) ProcessNames.Clear();
        return ProcessNames.GetOrAdd(key, static k =>
        {
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById((int)k.Pid);
                return p.ProcessName;
            }
            catch
            {
                return string.Empty;
            }
        });
    }

    private static readonly ConcurrentDictionary<(uint Pid, long Created), string> DisplayNames = new();

    /// <summary>
    /// The name the taskbar labels this app with ("微信", "WPS Office"), taken from the
    /// executable's FileDescription. Keyed by (pid, creation time) — keyed by pid alone a
    /// recycled pid inherited the previous owner's display name.
    /// </summary>
    public static string GetAppDisplayName(IntPtr hwnd)
    {
        var key = ProcessKey(hwnd);
        if (key.Pid == 0) return string.Empty;
        if (DisplayNames.Count > 512) DisplayNames.Clear();
        return DisplayNames.GetOrAdd(key, static k =>
        {
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById((int)k.Pid);
                // QueryFullProcessImageName (via GetExePath) works across elevation; the
                // old Process.MainModule throws for elevated apps (小米电脑管家), leaving
                // their taskbar button with an empty display name and unpaired forever.
                var path = GetExePathForPid(k.Pid);
                if (string.IsNullOrEmpty(path)) return p.ProcessName;
                var desc = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileDescription;
                return string.IsNullOrWhiteSpace(desc) ? p.ProcessName : desc.Trim();
            }
            catch
            {
                return string.Empty;
            }
        });
    }

    private static string GetExePathForPid(uint pid)
    {
        var h = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return string.Empty;
        try
        {
            var sb = new System.Text.StringBuilder(1024);
            uint len = (uint)sb.Capacity;
            return NativeMethods.QueryFullProcessImageNameW(h, 0, sb, ref len) ? sb.ToString() : string.Empty;
        }
        catch { return string.Empty; }
        finally { NativeMethods.CloseHandle(h); }
    }
}
