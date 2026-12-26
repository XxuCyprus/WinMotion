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
        public Action<IntPtr, int>? MinimizeStart;
        /// <summary>Second argument is the event's own dwmsEventTime: an existing-window
        /// ghost must prove its cover predates the activation EVENT, not the handler tick.</summary>
        public Action<IntPtr, int>? MinimizeEnd;
        /// <summary>EVENT_OBJECT_UNCLOAKED — UWP content finished assembling; the
        /// deferred open animation takes off here.</summary>
        public Action<IntPtr>? ObjectUncloak;
        public Action<IntPtr, int>? Foreground;
        public Action? Ready;
    }

    private volatile OverlayHost? _host;
    private OverlayHost[] _hotHosts = Array.Empty<OverlayHost>();
    private volatile OverlayHost? _quietHost;
    private volatile OverlayHost? _parkHost;
    private volatile OverlayHost? _coverHost;
    /// <summary>Set on the watcher thread, polled from the caller thread — volatile so
    /// the wait loop cannot be hoisted.</summary>
    public OverlayHost? Host => _host;
    /// <summary>Hot (topmost) flight layers: minimize, restore and claimed opens; a
    /// small pool so two concurrent flights keep independent z-order.</summary>
    public OverlayHost[] HotHosts => _hotHosts;
    /// <summary>Quiet (normal-band) layer for background/MovedOn opens.</summary>
    public OverlayHost? QuietHost => _quietHost;
    /// <summary>Separate layer for the pre-parked copy: moving a flight layer for a
    /// landing must never move the parked copy (and vice versa).</summary>
    public OverlayHost? ParkHost => _parkHost;
    /// <summary>Dedicated topmost layer for the pre-press cover. Kept OUT of the flight
    /// pool: a long-lived cover (up to 4s for a cold start) must never occupy one of the
    /// two hot flight hosts and make a later flight share a host with a demotable one.</summary>
    public OverlayHost? CoverHost => _coverHost;
    public EventHandlers Handlers { get; } = new();
    public ClickTracker Clicks { get; } = new();

    private Thread? _thread;
    private NativeMethods.WinEventDelegate? _winEventProc; // GC root — must stay referenced
    private readonly List<IntPtr> _hooks = new();
    private readonly (uint Min, uint Max)[] _ranges =
    {
        (NativeMethods.EVENT_OBJECT_CREATE, NativeMethods.EVENT_OBJECT_HIDE),
        (NativeMethods.EVENT_SYSTEM_FOREGROUND, NativeMethods.EVENT_SYSTEM_FOREGROUND),
        (NativeMethods.EVENT_SYSTEM_MINIMIZESTART, NativeMethods.EVENT_SYSTEM_MINIMIZEEND),
        (NativeMethods.EVENT_OBJECT_UNCLOAKED, NativeMethods.EVENT_OBJECT_UNCLOAKED),
    };
    private readonly bool[] _rangeOk = new bool[4];
    private volatile bool _stop;
    private int _threadId;
    private readonly ManualResetEventSlim _ready = new(false);
    private volatile bool _faulted;
    private volatile string _faultMessage = "";
    private System.Windows.Forms.Timer? _retryTimer;
    private bool _clickHookReady;

    /// <summary>True when the watcher could not become ready; callers must not swallow
    /// clicks while faulted.</summary>
    public bool IsFaulted => _faulted;
    public string FaultMessage => _faultMessage;
    public bool ClickHookReady => _clickHookReady;
    public int HooksInstalled => _hooks.Count;

    /// <summary>Raised on a background thread when the watcher thread dies. The tray
    /// subscribes and tells the user; silence here used to leave the animation system
    /// dead for the rest of the session with nothing in the UI to show it.</summary>
    public event Action<string>? Faulted;

    public void Start()
    {
        _thread = new Thread(ThreadMain)
        {
            Name = "WinMotion-Watcher",
            IsBackground = true,
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();

        // Wait until host + hooks + click tracker are up AND the Ready handler finished.
        if (!_ready.Wait(6000))
            throw new InvalidOperationException("watcher thread failed to become ready");
        if (_faulted || Host == null)
            throw new InvalidOperationException("watcher thread faulted during startup");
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
            _faulted = true;
            _faultMessage = ex.Message;
            _ready.Set();
            try { Clicks.Stop(); } catch { }
            try { Faulted?.Invoke(ex.Message); } catch { /* tray may be gone */ }
            WindowDimmer.RestoreAllAsync();
            WindowDimmer.FlushWrites(1500);
        }
    }

    private int InstallHooks()
    {
        _winEventProc ??= OnWinEvent;
        var installed = 0;
        for (var i = 0; i < _ranges.Length; i++)
        {
            if (_rangeOk[i]) { installed++; continue; }
            var (min, max) = _ranges[i];
            var hook = NativeMethods.SetWinEventHook(
                min, max, IntPtr.Zero, _winEventProc, 0, 0,
                NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
            if (hook == IntPtr.Zero)
            {
                Log.Error($"SetWinEventHook({min:X}..{max:X}) failed (err={System.Runtime.InteropServices.Marshal.GetLastWin32Error()})");
                continue;
            }
            _hooks.Add(hook);
            _rangeOk[i] = true;
            installed++;
        }
        return installed;
    }

    private void ThreadMainInner()
    {
        _threadId = KernelGetCurrentThreadId();
        var hot1 = new OverlayHost(topmost: true);
        var hot2 = new OverlayHost(topmost: true);
        _ = hot1.Handle; // force handle creation on this thread
        _ = hot2.Handle;
        _host = hot1;
        _hotHosts = new[] { hot1, hot2 };
        _quietHost = new OverlayHost(topmost: false);
        _ = _quietHost.Handle;
        _parkHost = new OverlayHost(topmost: false);
        _ = _parkHost.Handle;
        _coverHost = new OverlayHost(topmost: true);
        _ = _coverHost.Handle;

        var hooksOk = InstallHooks();
        if (hooksOk == 0)
            Log.Error("no WinEvent hook could be installed — window events will not be seen");

        Clicks.Start();
        // Wait (bounded) for the click hook to actually be installed before declaring
        // ready: reporting Ready while the hook failed silently left the whole session
        // in a state where no click was ever seen.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!Clicks.IsInstalled && sw.ElapsedMilliseconds < 1200)
            Thread.Sleep(10);
        _clickHookReady = Clicks.IsInstalled;
        Log.Info($"watcher ready: winEventHooks={hooksOk}/{_ranges.Length} clickHook={(_clickHookReady ? "ready" : "missing")}");

        if (hooksOk < _ranges.Length || !_clickHookReady)
        {
            _retryTimer = new System.Windows.Forms.Timer { Interval = 5000 };
            _retryTimer.Tick += (_, _) =>
            {
                try
                {
                    var nowOk = InstallHooks();
                    if (!Clicks.IsInstalled)
                    {
                        _clickHookReady = false;
                        Clicks.RecoverIfMissing();
                        _clickHookReady = Clicks.IsInstalled;
                    }
                    if (nowOk == _ranges.Length && _clickHookReady)
                    {
                        Log.Info($"watcher hooks recovered: winEventHooks={nowOk}/{_ranges.Length} clickHook=ready");
                        _retryTimer?.Stop();
                        _retryTimer?.Dispose();
                        _retryTimer = null;
                    }
                    else
                    {
                        Log.Debug($"watcher hooks retry: winEventHooks={nowOk}/{_ranges.Length} clickHook={(_clickHookReady ? "ready" : "missing")}");
                    }
                }
                catch (Exception ex) { Log.Debug($"watcher hook retry failed: {ex.Message}"); }
            };
            _retryTimer.Start();
        }

        Handlers.Ready?.Invoke();
        if (!_faulted) _ready.Set();

        try
        {
            // blocks until WM_QUIT
            Application.Run();
        }
        finally
        {
            _retryTimer?.Stop();
            _retryTimer?.Dispose();
            Clicks.Stop();
            foreach (var hook in _hooks) NativeMethods.UnhookWinEvent(hook);
            _hooks.Clear();
            _coverHost?.Dispose();
            _parkHost?.Dispose();
            _quietHost?.Dispose();
            _host!.Dispose();
            foreach (var h in _hotHosts) if (!ReferenceEquals(h, _host)) h.Dispose();
        }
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
        // Filter BEFORE the guardian heartbeat: non-window objects (carets, menus,
        // selection, ...) are a large share of the event flood and the heartbeat is a
        // syscall — paying it for events that are dropped one line later is waste.
        if (idObject != NativeMethods.OBJID_WINDOW || hwnd == IntPtr.Zero) return;
        Guardian.Touch();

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
                    // Every control on a dying window fires its own DESTROY — only the
                    // top-level one can be in our records. A dying top-level window no
                    // longer passes IsTopLevel (GetAncestor returns 0), which used to drop
                    // exactly the event that cleans its record: accept a non-window too.
                    if (WindowFilter.IsTopLevel(hwnd) || !NativeMethods.IsWindow(hwnd))
                        Handlers.ObjectDestroy?.Invoke(hwnd);
                    break;

                case NativeMethods.EVENT_SYSTEM_MINIMIZESTART:
                    if (Log.Verbose)
                        Log.Debug($"minimize-start 0x{hwnd:X} "
                                  + $"[{WindowHelpers.GetProcessName(hwnd)}|{WindowHelpers.GetClassName(hwnd)}]"
                                  + ClickAge());
                    Handlers.MinimizeStart?.Invoke(hwnd, unchecked((int)time));
                    break;

                case NativeMethods.EVENT_SYSTEM_MINIMIZEEND:
                    if (Log.Verbose)
                        Log.Debug($"minimize-end 0x{hwnd:X} [{WindowHelpers.GetProcessName(hwnd)}]" + ClickAge());
                    Handlers.MinimizeEnd?.Invoke(hwnd, unchecked((int)time));
                    break;

                case NativeMethods.EVENT_SYSTEM_FOREGROUND:
                    if (WindowFilter.IsTopLevel(hwnd)) Handlers.Foreground?.Invoke(hwnd, unchecked((int)time));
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
