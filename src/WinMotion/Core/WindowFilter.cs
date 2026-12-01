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
        if ((style & NativeMethods.WS_CAPTION) != 0) return true;
        if ((exStyle & NativeMethods.WS_EX_APPWINDOW) != 0) return true;
        // Frameless app windows (kiosk-style, some launchers): thick-framed, non-popup.
        if ((style & NativeMethods.WS_THICKFRAME) != 0 && (style & NativeMethods.WS_POPUP) == 0) return true;
        return false;
    }

    public static bool IsIgnoredClass(IntPtr hwnd) => IsIgnoredClassName(WindowHelpers.GetClassName(hwnd));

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
    public static DRect GetRestoreRect(IntPtr hwnd)
    {
        try
        {
            var p = new NativeMethods.WINDOWPLACEMENT
            {
                length = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>(),
            };
            if (!NativeMethods.GetWindowPlacement(hwnd, ref p)) return default;
            var r = p.rcNormalPosition;
            var d = DRect.From(r);
            if (!d.IsValid || d.W < 60 || d.H < 40) return default;
            if (d.X < -20000 || d.Y < -20000) return default;
            return d;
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

    /// <summary>
    /// The process's AUMID, or "" when it has none (most plain Win32 apps do — the shell
    /// then falls back to the exe path). Cached per pid: it costs an OpenProcess and two
    /// calls, and the answer never changes for the life of the process.
    ///
    /// This is the identity the taskbar button exposes as
    /// "Appid: Microsoft.WindowsNotepad_8wekyb3d8bbwe!App"; matching on it is exact,
    /// language-independent, and works for packaged apps whose visible name has nothing
    /// to do with their exe.
    /// </summary>
    public static string GetAppUserModelId(IntPtr hwnd)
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

    private static readonly ConcurrentDictionary<uint, string> ProcessNames = new();

    public static string GetProcessName(IntPtr hwnd)
    {
        var pid = GetProcessId(hwnd);
        if (pid == 0) return string.Empty;
        if (ProcessNames.Count > 512) ProcessNames.Clear(); // pids recycle; keep it bounded
        return ProcessNames.GetOrAdd(pid, static id =>
        {
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById((int)id);
                return p.ProcessName;
            }
            catch
            {
                return string.Empty;
            }
        });
    }

    private static readonly ConcurrentDictionary<uint, string> DisplayNames = new();

    /// <summary>
    /// The name the taskbar labels this app with ("微信", "WPS Office"), taken from the
    /// executable's FileDescription. Matching the taskbar button against the PROCESS
    /// name never worked for apps whose binary is English while their button is Chinese
    /// (WeChat.exe → "微信"), which is how a window ended up minimising to a different
    /// app's icon. Empty when the executable cannot be inspected.
    /// </summary>
    public static string GetAppDisplayName(IntPtr hwnd)
    {
        var pid = GetProcessId(hwnd);
        if (pid == 0) return string.Empty;
        if (DisplayNames.Count > 512) DisplayNames.Clear();
        return DisplayNames.GetOrAdd(pid, static id =>
        {
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById((int)id);
                var path = p.MainModule?.FileName;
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
}
