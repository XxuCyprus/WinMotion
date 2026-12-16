using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace WinMotion;

/// <summary>
/// EVENT_OBJECT_LOCATIONCHANGE is by far the noisiest window event — one hook thread
/// for it keeps the flood away from the watcher thread, whose queue must stay short
/// for CREATE/SHOW dimming to win the race against a window's first composition.
/// Maintains a rect cache for tracked windows and raises a lightweight Changed event.
/// </summary>
internal sealed class RectCache : IDisposable
{
    /// <summary>
    /// Both spaces, because they are NOT interchangeable and the animation contract is
    /// written in the second one.
    ///
    /// GetWindowRect includes the invisible resize border (measured 11px/side at 150%
    /// DPI). A DWM thumbnail's source is the VISIBLE rectangle — `--measure` on a
    /// WinForms window reports source 1324x920 for a 1346x931 GetWindowRect, i.e. the
    /// visible rect. Feeding the full rect into a flight therefore stretches the copy by
    /// that border for the whole gesture and then snaps it in at hand-over: a measured
    /// 22px jump on the last frame. This cache used to store only the full rect, so the
    /// common minimize (window already iconic by the time the event reaches us) always
    /// took that path.
    /// </summary>
    /// A CLASS, deliberately: `ConcurrentDictionary` writes to an EXISTING key in place,
    /// so a 32-byte record struct could be read half-updated (new Full, old Visible) by
    /// the open-animation thread while the app is still repositioning itself. A reference
    /// write is atomic, and the two fields are readonly — this is the same
    /// "four doubles must not tear" rule the WindowRecord accessors already follow.
    private sealed class Entry(DRect full, DRect visible)
    {
        public readonly DRect Full = full;
        public readonly DRect Visible = visible;
    }

    private readonly ConcurrentDictionary<IntPtr, Entry> _entries = new();
    private NativeMethods.WinEventDelegate? _proc; // GC root
    private Thread? _thread;
    private volatile bool _stop;
    private volatile int _threadId;
    private long _lastPruneMs;

    /// <summary>Raised on the cache thread for every tracked top-level window move/resize.</summary>
    public event Action<IntPtr>? Changed;

    /// <summary>The rectangle a thumbnail actually shows — the only space a flight may
    /// be expressed in. Falls back to the full rect when DWM had nothing to say.</summary>
    public bool TryGetVisible(IntPtr hwnd, out DRect rect)
    {
        if (_entries.TryGetValue(hwnd, out var e)) { rect = e.Visible; return rect.IsValid; }
        rect = default;
        return false;
    }

    public bool TryGetBoth(IntPtr hwnd, out DRect full, out DRect visible)
    {
        if (_entries.TryGetValue(hwnd, out var e))
        {
            full = e.Full;
            visible = e.Visible;
            return full.IsValid || visible.IsValid;
        }
        full = default;
        visible = default;
        return false;
    }

    /// <summary>Seeds the cache during the startup inventory so the first minimize of a
    /// window that was already open has a real rectangle instead of falling back native.</summary>
    public void Seed(IntPtr hwnd, DRect full, DRect visible)
    {
        if (hwnd == IntPtr.Zero) return;
        if (!full.IsValid && !visible.IsValid) return;
        _entries[hwnd] = new Entry(full, visible);
    }

    public void Start()
    {
        _thread = new Thread(ThreadMain) { Name = "WinMotion-RectCache", IsBackground = true };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    private void ThreadMain()
    {
        // A background thread with an unhandled exception terminates the WHOLE process
        // in .NET Core. For this app that means every window we dimmed stays at alpha 8.
        // This thread therefore has to be crash-proof no matter what the hook throws.
        _threadId = KernelGetCurrentThreadId();
        var hook = IntPtr.Zero;
        try
        {
            _proc = OnWinEvent;
            hook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_OBJECT_LOCATIONCHANGE,
                NativeMethods.EVENT_OBJECT_LOCATIONCHANGE,
                IntPtr.Zero,
                _proc,
                0, 0,
                NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
            if (hook == IntPtr.Zero)
                Log.Error($"RectCache SetWinEventHook failed (err={Marshal.GetLastWin32Error()})");

            // GetMessage's return is nonzero / 0 (WM_QUIT) / -1 (error) — marshaling it
            // as bool turns the documented -1 error into "success" and dispatches a
            // garbage (zero-inited) MSG. The int form is the docs' prescribed pattern.
            int r = 0;
            while (!_stop && (r = GetMessage(out var msg, IntPtr.Zero, 0, 0)) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
            if (!_stop && r == -1)
                Log.Error($"rect cache GetMessage failed (err={Marshal.GetLastWin32Error()})");
        }
        catch (Exception ex)
        {
            Log.Error($"rect cache thread crashed: {ex}");
        }
        finally
        {
            if (hook != IntPtr.Zero) NativeMethods.UnhookWinEvent(hook);
            _entries.Clear();
        }
    }

    private void OnWinEvent(IntPtr hHook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (_stop || idObject != NativeMethods.OBJID_WINDOW || hwnd == IntPtr.Zero) return;
        try
        {
            if (NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT) != hwnd) return; // top-level only
            if (NativeMethods.IsIconic(hwnd)) return;
            if (!NativeMethods.GetWindowRect(hwnd, out var r)) return;
            var full = DRect.From(r);
            if (!full.IsValid) return;
            // One DWM query per move — measured cheap, and it replaces the query the
            // watcher used to make for the same event, so this is a move, not an addition.
            var visible = WindowHelpers.GetVisibleRect(hwnd);
            if (!visible.IsValid) visible = full;

            _entries[hwnd] = new Entry(full, visible);
            if (_entries.Count > 2048) Prune();

            Changed?.Invoke(hwnd);
        }
        catch (Exception ex)
        {
            Log.Debug($"rect dispatch failed: {ex.Message}");
        }
    }

    private void Prune()
    {
        // Prune only ever removes dead windows, so running it on every single
        // LOCATIONCHANGE once the cache is full is pure overhead on the busiest thread
        // in the process. Once every few seconds is plenty.
        var now = Environment.TickCount64;
        if (now - _lastPruneMs < 5000) return;
        _lastPruneMs = now;

        foreach (var hwnd in _entries.Keys)
        {
            if (_entries.Count <= 1024) break;
            if (!NativeMethods.IsWindow(hwnd)) _entries.TryRemove(hwnd, out _);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetMessage(out NativeMethods.MSG msg, IntPtr hWnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref NativeMethods.MSG msg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref NativeMethods.MSG msg);

    [DllImport("kernel32.dll", EntryPoint = "GetCurrentThreadId")]
    private static extern int KernelGetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessageW(int threadId, uint msg, IntPtr wParam, IntPtr lParam);

    public void Dispose()
    {
        _stop = true;
        if (_threadId != 0)
            PostThreadMessageW(_threadId, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
        try { _thread?.Join(1000); } catch { /* ignore */ }
        _entries.Clear();
    }
}
