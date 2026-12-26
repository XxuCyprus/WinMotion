using System.Reflection;

namespace WinMotion;

internal static class Program
{
    private const string InstanceMutexName = @"Local\WinMotion.SingleInstance";
    private const string QuitEventName = @"Local\WinMotion.QuitRequest";
    private const string SecondInstanceEventName = @"Local\WinMotion.SecondInstance";
    private const string OpenSettingsEventName = @"Local\WinMotion.OpenSettings";

    [STAThread]
    private static int Main(string[] args)
    {
        // headless, side-effect free: no desktop access, no instance lock needed.
        // The DPI mode must still match the real app, otherwise every coordinate this
        // suite inspects is in the virtualised 96-DPI space and the display assertions
        // prove nothing about what the overlay actually covers.
        if (args.Contains("--selftest"))
        {
            ApplicationConfiguration.Initialize();
            return SelfTest.Run();
        }

        // Ask a running instance to exit cleanly (restores every window style and the
        // system animation flag on the way out). Without this the only ways to stop
        // WinMotion were the tray menu or a hard kill — and a hard kill is exactly the
        // path that leaves windows dimmed and the ledger dirty.
        if (args.Contains("--quit"))
        {
            return SignalRunningInstanceToQuit() ? 0 : 1;
        }

        // Diagnostic: what does a DWM thumbnail of this window actually represent?
        // (Read-only: registers a thumbnail on a throwaway host, never touches styles.)
        var measureAt = Array.IndexOf(args, "--measure");
        if (measureAt >= 0 && measureAt + 1 < args.Length)
        {
            ApplicationConfiguration.Initialize();
            var raw = args[measureAt + 1];
            long v;
            var ok = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? long.TryParse(raw[2..], System.Globalization.NumberStyles.HexNumber, null, out v)
                : long.TryParse(raw, out v);
            if (!ok)
            {
                Console.Error.WriteLine($"--measure: cannot parse '{raw}' as a window handle");
                return 2;
            }
            ProbeRunner.Measure(new IntPtr(v));
            return 0;
        }

        // Read-only diagnostic: taskbar buttons vs. the windows that should map to them.
        if (args.Contains("--taskbar-dump"))
        {
            ApplicationConfiguration.Initialize();
            ProbeRunner.TaskbarDump();
            return 0;
        }

        // Read-only: the desktop's item rectangles as UIA reports them. This is the
        // geometry the open animation uses for a launch from a desktop icon.
        if (args.Contains("--desktop-dump"))
        {
            ApplicationConfiguration.Initialize();
            ProbeRunner.DesktopDump();
            return 0;
        }

        // Read-only: the visible top-level windows in Z-ORDER, top first.
        //
        // This exists because "I opened B and B ended up under A" is a claim about the
        // z-order and nothing in this project could observe the z-order. EnumWindows
        // enumerates top-to-bottom, so the assertion is an index comparison.
        if (args.Contains("--zorder"))
        {
            ApplicationConfiguration.Initialize();
            ProbeRunner.ZOrder();
            return 0;
        }

        // Maintenance action, never automatic: DWMWA_TRANSITIONS_FORCEDISABLED is
        // write-only (Get returns E_INVALIDARG, asserted in the selftest diagnostics),
        // so there is no way to repair only the windows that a crashed older build left
        // suppressed. Doing this on every start would also clear flags that an app set
        // for itself. Run this once by hand if maximize/restore animations look disabled.
        //
        // BEFORE the single-instance mutex on purpose: it touches OTHER processes'
        // windows only, and a maintenance command that silently exits because the tray
        // happens to be running is worse than useless. Layered windows are skipped, which
        // covers every window a running instance currently has dimmed.
        if (args.Contains("--repair-transitions"))
        {
            WindowDimmer.RepairAllTransitions();
            Log.Info("--repair-transitions: transition suppression lifted on every top-level window");
            return 0;
        }

        // one instance only. The probe path used to skip this check and happily mutate
        // window styles while the tray instance was running.
        using var mutex = new Mutex(true, InstanceMutexName, out var isNew);
        if (!isNew)
        {
            // `--settings` on an already-running instance is a request to open the page,
            // not a second copy of the app. `--settings-tab=N` must reach THAT instance
            // too: the tab is carried in a tiny shared memory block beside the signal,
            // because the running process's own argv says nothing about this request.
            var requestedTab = -1;
            foreach (var a in args)
            {
                const string tabFlag = "--settings-tab=";
                if (a.StartsWith(tabFlag, StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(a[tabFlag.Length..], out var t) && t is >= 0 and <= 2)
                    requestedTab = t;
            }
            if (args.Contains("--settings") && RequestSettings(requestedTab))
                return 0;

            // being turned away must never be silent: the user double-clicked an exe,
            // saw no window and no icon, and had no idea why. Ping the running
            // instance so it shows a balloon pointing at its tray icon.
            try
            {
                if (EventWaitHandle.TryOpenExisting(SecondInstanceEventName, out var existing))
                {
                    using (existing) existing.Set();
                }
            }
            catch { /* best effort — the mutex verdict already stands */ }
            return 0;
        }

        if (args.Contains("--probe"))
        {
            ApplicationConfiguration.Initialize();
            // auditing dims EVERY visible window on the desktop; it is a deliberate
            // destructive-ish experiment, never part of a default probe run
            ProbeRunner.Run(auditDesktop: args.Contains("--probe-audit"));
            return 0;
        }

        Log.Verbose = args.Contains("--verbose");
        Log.Info($"WinMotion starting version={AppInfo.Version} commit={AppInfo.Commit} dirty={AppInfo.Dirty} exe='{Environment.ProcessPath}'");
        WindowDimmer.RecoverFromDisk();
        // A window left at alpha 0 by a previous session is invisible forever and only an
        // app restart brings it back — release those at start-up. Titled top-level windows
        // only: helper windows (IME candidate, 1px mouse hiders) sit at alpha 0 by design.
        WindowDimmer.RepairStrandedAtStartup();

        ApplicationConfiguration.Initialize();
        Application.ThreadException += (_, e) =>
        {
            // Isolate the failure: only dims that NO flight/landing owns are orphans.
            // Restoring everything (and flushing transition lifts synchronously) used
            // to tear down every unrelated open animation from one bad callback.
            Log.Error($"UI thread exception: {e.Exception}");
            try { WindowDimmer.RestoreOrphansAsync(); } catch { }
            _ = Task.Run(() => { try { WindowDimmer.FlushWrites(800); } catch { } });
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Error($"unhandled exception: {e.ExceptionObject}");
            try { WindowDimmer.RestoreAllAsync(); } catch { /* last-resort cleanup */ }
            try { WindowDimmer.FlushPendingTransitionsAsync(); } catch { /* last-resort cleanup */ }
            try { NativeAnimation.Restore(); } catch { /* last-resort cleanup */ }
            try { WindowDimmer.FlushWrites(800); } catch { /* bounded wait */ }
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { WindowDimmer.RestoreAllAsync(); } catch { /* last-resort cleanup */ }
            // the process may die while our value is in the system animation flag;
            // the lease makes this reversible even after a hard kill, but a clean exit
            // should not leave the work to the next launch
            try { NativeAnimation.Restore(); } catch { /* last-resort cleanup */ }
            // deferred transition lifts would otherwise die with the watchdog — nothing
            // covers any window any more, lift them all now
            try { WindowDimmer.FlushPendingTransitionsAsync(); } catch { /* last-resort cleanup */ }
            // ledger and debug log write from background threads — give them a bounded
            // chance to reach disk before the process goes away. Restores that cannot
            // land in time (target app hung) stay in the on-disk ledger; the next
            // start's RecoverFromDisk finishes them.
            try { WindowDimmer.FlushWrites(1000); } catch { /* bounded wait */ }
            try { Log.Flush(500); } catch { /* bounded wait */ }
        };

        try
        {
            Application.Run(new TrayHost());
        }
        catch (Exception ex)
        {
            Log.Error($"fatal: {ex}");
            throw;
        }
        return 0;
    }

    /// <summary>Sets a named auto-reset event if a sibling instance is listening.</summary>
    private static bool Signal(string eventName)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(eventName, out var handle)) return false;
            using (handle) handle.Set();
            return true;
        }
        catch (Exception ex)
        {
            Log.Debug($"{eventName} signal failed: {ex.Message}");
            return false;
        }
    }

    private static bool SignalRunningInstanceToQuit()
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(QuitEventName, out var handle))
            {
                Log.Info("--quit: no running instance found");
                return false;
            }
            using (handle)
            {
                handle.Set();
            }
            Log.Info("--quit: asked the running instance to exit");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"--quit failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Listens for <c>--quit</c> and shuts the tray host down cleanly.</summary>
    public static void WatchForQuitRequest()
    {
        var thread = new Thread(() =>
        {
            try
            {
                using var ev = new EventWaitHandle(false, EventResetMode.AutoReset, QuitEventName);
                // no timeout overload: WaitOne(TimeSpan) converts to int milliseconds and
                // throws for anything longer than ~24.8 days
                if (!ev.WaitOne()) return;
                Log.Info("quit requested from another process");
                Application.Exit();
            }
            catch (Exception ex)
            {
                Log.Error($"quit watcher failed: {ex.Message}");
            }
        })
        {
            IsBackground = true,
            Name = "WinMotion-QuitWatcher",
        };
        thread.Start();
    }

    /// <summary>
    /// Listens for a second launch attempt: the single-instance mutex turns the newcomer
    /// away, and without this the user just sees "double-clicked, nothing happened".
    /// The balloon points at the tray icon so the icon can be found (and dragged out of
    /// Windows 11's hidden overflow) once.
    /// </summary>
    public static void WatchForSecondInstance(NotifyIcon tray)
    {
        // NotifyIcon is not thread-safe — capture the UI thread's context and post
        var ui = SynchronizationContext.Current ?? new SynchronizationContext();
        var thread = new Thread(() =>
        {
            try
            {
                using var ev = new EventWaitHandle(false, EventResetMode.AutoReset, SecondInstanceEventName);
                while (true)
                {
                    if (!ev.WaitOne()) return;
                    ui.Post(_ =>
                    {
                        try
                        {
                            tray.Visible = true; // re-assert in case explorer hiccuped
                            tray.ShowBalloonTip(4000, "WinMotion 已在运行",
                                "窗口动画正在工作。图标就在系统托盘（如果没看到，点任务栏右下角的 ^ 展开隐藏区）。",
                                ToolTipIcon.Info);
                        }
                        catch { /* tray already gone — process is exiting */ }
                    }, null);
                    Log.Info("second launch turned away — balloon shown");
                }
            }
            catch (Exception ex)
            {
                Log.Debug($"second-instance watcher failed: {ex.Message}");
            }
        })
        {
            IsBackground = true,
            Name = "WinMotion-SecondInstanceWatcher",
        };
        thread.Start();
    }

    /// <summary>
    /// Listens for <c>WinMotion.exe --settings</c> from another process and opens the
    /// settings page on the UI thread. Without this a shortcut to the settings either
    /// started a second copy (which the mutex refuses) or did nothing at all.
    /// </summary>
    public static void WatchForSettingsRequest(Action<int> open)
    {
        var ui = SynchronizationContext.Current ?? new SynchronizationContext();
        var thread = new Thread(() =>
        {
            try
            {
                using var ev = new EventWaitHandle(false, EventResetMode.AutoReset, OpenSettingsEventName);
                using var map = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateOrOpen(SettingsRequestMapName, 4);
                using var view = map.CreateViewAccessor(0, 4);
                while (true)
                {
                    if (!ev.WaitOne()) return;
                    var tab = -1;
                    try { tab = view.ReadInt32(0); view.Write(0, -1); } catch { /* default: keep current tab */ }
                    ui.Post(_ =>
                    {
                        try { open(tab); } catch (Exception ex) { Log.Error($"open settings failed: {ex.Message}"); }
                    }, null);
                }
            }
            catch (Exception ex)
            {
                Log.Debug($"settings-request watcher failed: {ex.Message}");
            }
        })
        {
            IsBackground = true,
            Name = "WinMotion-SettingsWatcher",
        };
        thread.Start();
    }

    private const string SettingsRequestMapName = @"Local\WinMotion.SettingsRequest";

    /// <summary>Stores the requested settings tab for the running instance, then signals
    /// it. The writer must use the SAME 4-byte map the watcher creates on startup.</summary>
    public static bool RequestSettings(int tab)
    {
        try
        {
            using var map = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateOrOpen(SettingsRequestMapName, 4);
            using var view = map.CreateViewAccessor(0, 4);
            view.Write(0, tab);
            return Signal(OpenSettingsEventName);
        }
        catch (Exception ex)
        {
            Log.Debug($"settings request failed: {ex.Message}");
            return false;
        }
    }
}

/// <summary>Runtime build identity for logs and diagnostics. The commit suffix comes
/// from the SDK's informational version when the build had source control info.</summary>
internal static class AppInfo
{
    public static string Version { get; }
    public static string Commit { get; }
    public static string Dirty { get; } = "unknown";

    static AppInfo()
    {
        var asm = typeof(AppInfo).Assembly;
        var info = asm.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        Version = string.IsNullOrEmpty(info) ? asm.GetName().Version?.ToString() ?? "unknown" : info.Split('+')[0];
        var plus = info?.IndexOf('+') ?? -1;
        Commit = plus >= 0 && plus + 1 < info!.Length ? info[(plus + 1)..] : "unknown";
    }
}
