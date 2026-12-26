namespace WinMotion;

/// <summary>
/// How long the landing cover is held before the real window is revealed.
///
/// The old "first paint detection" sampled the SCREEN at nine points while the cover
/// itself was the topmost surface there — it compared the cover with the cover (with a
/// 1px coordinate offset), so the result was a content-dependent random signal that
/// uncovered blank Electron surfaces or waited the full ceiling. Screen sampling is
/// therefore gone from the decision path: the hold is a fixed, class-based budget and
/// the reveal additionally requires the window to be non-iconic, visible and aligned
/// with the covered rectangle. The proper endgame (Windows.Graphics.Capture + D3D11
/// frame comparison) is a separate change; nothing here pretends to detect a frame.
/// </summary>
internal static class FirstPaint
{
    public const int MinHoldMs = 48;
    public const int MaxHoldMs = 280;
    public const int PollMs = 16;

    /// <summary>Fixed hold by window family: ordinary Win32 48ms, Chromium/Electron/WinUI/UWP
    /// 64ms and untitled cold starts 96ms (the faster landing capture no longer adds a
    /// full-screen readback to this budget).</summary>
    public static int HoldMsFor(IntPtr hwnd)
    {
        var cls = WindowHelpers.GetClassName(hwnd);
        if (cls.Contains("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase)
            || cls.Contains("CefWebViewWnd", StringComparison.OrdinalIgnoreCase)
            || cls.Contains("WebViewHost", StringComparison.OrdinalIgnoreCase)
            || cls.Contains("ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase)
            || cls.Contains("WinUIDesktopWin32WindowClass", StringComparison.OrdinalIgnoreCase)
            || cls.Contains("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase)
            || cls.Contains("XamlWindow", StringComparison.OrdinalIgnoreCase)
            || cls.Contains("Microsoft.UI.Content.DesktopChildSiteBridge", StringComparison.OrdinalIgnoreCase))
            return 64;
        if (WindowHelpers.GetTitle(hwnd).Length == 0) return 96;
        return 48;
    }
}
