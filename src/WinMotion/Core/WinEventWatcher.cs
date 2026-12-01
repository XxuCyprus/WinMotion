using System.Runtime.InteropServices;

namespace WinMotion;

/// <summary>
/// WinEvent hook host. Spins up a dedicated thread with a WinForms message loop
/// (the overlay window lives here, all WinEvents and the low-level mouse hook are
/// pumped here). Every dispatched event is raised on that thread.
/// </summary>
internal sealed class WinEventWatcher : IDisposable
{
    public sealed class EventHandlers
    {
        /// <summary>Second argument is the event's own dwmsEventTime (GetTickCount domain):
        /// comparing it with "now" measures how long the event sat in our queue, which is
        /// exactly the window of time in which the real window could have been composited
        /// before we could react.</summary>
        public Action<IntPtr, int>? ObjectCreate;
        public Action<IntPtr, int>? ObjectShow;
        public Action<IntPtr>? ObjectHide;
        public Action<IntPtr>? ObjectDestroy;
        public Action<IntPtr>? MinimizeStart;
        public Action<IntPtr>? MinimizeEnd;
        /// <summary>EVENT_OBJECT_UNCLOAKED — UWP content finished assembling; the
        /// deferred open animation takes off here.</summary>
        public Action<IntPtr>? ObjectUncloak;
        public Action<IntPtr>? Foreground;
        public Action? Ready;
    }

    private volatile OverlayHost? _host;
    /// <summary>Set on the watcher thread, polled from the caller thread — volatile so
    /// the wait loop cannot be hoisted.</summary>
    public OverlayHost? Host => _host;
    public EventHandlers Handlers { get; } = new();
    public ClickTracker Clicks { get; } = new();

    private Thread? _thread;
    private NativeMethods.WinEventDelegate? _winEventProc; // GC root — must stay referenced
    private readonly List<IntPtr> _hooks = new();
    private volatile bool _stop;
    private int _threadId;

    public void Start()
    {
        _thread = new Thread(ThreadMain)
        {
            Name = "WinMotion-Watcher",
            IsBackground = true,
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();

        // wait until the host window exists so callers can attach the engine right after
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Host == null && sw.ElapsedMilliseconds < 5000) Thread.Sleep(10);
        if (Host == null) throw new InvalidOperationException("watcher thread failed to start");
    }

    private void ThreadMain()
    {
        try
        {
            ThreadMainInner();
        }
        catch (Exception ex)
        {
            // if the watcher dies, its watchdog dies with it — never leave windows dimmed
            Log.Error($"watcher thread crashed: {ex}");
            WindowDimmer.RestoreAllAsync();
            WindowDimmer.FlushWrites(1500);
        }
    }

    private void ThreadMainInner()
    {
        _threadId = KernelGetCurrentThreadId();
        _host = new OverlayHost();
        var dummy = _host!.Handle; // force handle creation on this thread

        Handlers.Ready?.Invoke();

        _winEventProc = OnWinEvent;
        // Narrow ranges, not one huge 0x0003..0x8003 sweep. A WinEvent hook fires its
        // managed callback for EVERY event in [min,max] — the old single wide range
        // woke this thread for every menu, capture, move-size and switch event on the
        // system, pure latency on the path that must outrun a window's first frame.
        foreach (var (min, max) in new[]
                 {
                     (NativeMethods.EVENT_OBJECT_CREATE, NativeMethods.EVENT_OBJECT_HIDE),   // create/destroy/show/hide
                     (NativeMethods.EVENT_SYSTEM_FOREGROUND, NativeMethods.EVENT_SYSTEM_FOREGROUND),
                     (NativeMethods.EVENT_SYSTEM_MINIMIZESTART, NativeMethods.EVENT_SYSTEM_MINIMIZEEND),
                     (NativeMethods.EVENT_OBJECT_UNCLOAKED, NativeMethods.EVENT_OBJECT_UNCLOAKED),
                 })
        {
            var hook = NativeMethods.SetWinEventHook(
                min, max, IntPtr.Zero, _winEventProc, 0, 0,
                NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
            if (hook == IntPtr.Zero)
                Log.Error($"SetWinEventHook({min:X}..{max:X}) failed (err={System.Runtime.InteropServices.Marshal.GetLastWin32Error()})");
            else
                _hooks.Add(hook);
        }
        if (_hooks.Count == 0)
            Log.Error("no WinEvent hook could be installed — window events will not be seen");

        Clicks.Start();

        // blocks until WM_QUIT
        Application.Run();

        Clicks.Stop();
        foreach (var hook in _hooks) NativeMethods.UnhookWinEvent(hook);
        _hooks.Clear();
        _host!.Dispose();
    }

    public void Stop()
    {
        _stop = true;
        if (_threadId != 0)
            PostThreadMessageW(_threadId, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
        _thread?.Join(2000);
    }

    private void OnWinEvent(IntPtr hHook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (_stop) return;
        Guardian.Touch();
        if (idObject != NativeMethods.OBJID_WINDOW || hwnd == IntPtr.Zero) return;

        try
        {
            switch (evt)
            {
                case NativeMethods.EVENT_OBJECT_CREATE:
                    if (WindowFilter.IsTopLevel(hwnd)) Handlers.ObjectCreate?.Invoke(hwnd, unchecked((int)time));
                    break;

                case NativeMethods.EVENT_OBJECT_SHOW:
                    if (WindowFilter.IsTopLevel(hwnd)) Handlers.ObjectShow?.Invoke(hwnd, unchecked((int)time));
                    break;

                case NativeMethods.EVENT_OBJECT_HIDE:
                    if (WindowFilter.IsTopLevel(hwnd)) Handlers.ObjectHide?.Invoke(hwnd);
                    break;

                case NativeMethods.EVENT_OBJECT_DESTROY:
                    // every control on a dying window fires its own DESTROY — only the
                    // top-level one can ever be in our records or dim ledger
                    if (WindowFilter.IsTopLevel(hwnd)) Handlers.ObjectDestroy?.Invoke(hwnd);
                    break;

                case NativeMethods.EVENT_SYSTEM_MINIMIZESTART:
                    // the click age is the field evidence that separates "the user
                    // pressed something" from "the window toggled by itself", which is
                    // otherwise indistinguishable in a log full of minimize events
                    if (Log.Verbose)   // the interpolated reads are cross-process
                        Log.Debug($"minimize-start 0x{hwnd:X} "
                                  + $"[{WindowHelpers.GetProcessName(hwnd)}|{WindowHelpers.GetClassName(hwnd)}]"
                                  + ClickAge());
                    Handlers.MinimizeStart?.Invoke(hwnd);
                    break;

                case NativeMethods.EVENT_SYSTEM_MINIMIZEEND:
                    if (Log.Verbose)
                        Log.Debug($"minimize-end 0x{hwnd:X} [{WindowHelpers.GetProcessName(hwnd)}]" + ClickAge());
                    Handlers.MinimizeEnd?.Invoke(hwnd);
                    break;

                case NativeMethods.EVENT_SYSTEM_FOREGROUND:
                    if (WindowFilter.IsTopLevel(hwnd)) Handlers.Foreground?.Invoke(hwnd);
                    break;

                case NativeMethods.EVENT_OBJECT_UNCLOAKED:
                    if (idObject == NativeMethods.OBJID_WINDOW) Handlers.ObjectUncloak?.Invoke(hwnd);
                    break;

            }
        }
        catch (Exception ex)
        {
            Log.Error($"winevent dispatch failed (evt=0x{evt:X}): {ex.Message}");
        }
    }

    private string ClickAge()
        => Clicks.TryGetClickWithin(5000, out _, out var age) ? $" click={age}ms" : " click=-";

    [DllImport("kernel32.dll", EntryPoint = "GetCurrentThreadId")]
    private static extern int KernelGetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessageW(int threadId, uint msg, IntPtr wParam, IntPtr lParam);

    public void Dispose() => Stop();
}
