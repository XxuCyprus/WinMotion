namespace WinMotion;

/// <summary>
/// Window handles are recycled by the OS: a destroyed HWND value is handed out again
/// to a completely unrelated window. Any state we persisted against a handle — the dim
/// ledger above all — therefore has to be re-validated against an identity fingerprint
/// before it is applied, or a crash can end up writing a stale extended style into
/// somebody else's application.
///
/// The fingerprint is (owning process id, window class name). Neither is unique on its
/// own (pids recycle too, class names are generic), but the pair is stable for as long
/// as the window lives and effectively never coincides across recycling.
/// </summary>
internal static class WindowIdentity
{
    /// <summary>
    /// True only when the saved fingerprint is complete AND matches the live window.
    /// An incomplete fingerprint (ledger written by an older build) is a mismatch:
    /// unverifiable must mean untouched.
    /// </summary>
    public static bool Matches(uint savedPid, string? savedClass, uint livePid, string? liveClass)
    {
        if (savedPid == 0) return false;
        if (string.IsNullOrEmpty(savedClass)) return false;
        if (savedPid != livePid) return false;
        return string.Equals(savedClass, liveClass, StringComparison.OrdinalIgnoreCase);
    }
}
