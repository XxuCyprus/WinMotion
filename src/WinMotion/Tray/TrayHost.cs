using System.Drawing.Drawing2D;

namespace WinMotion;

/// <summary>Tray icon + lifecycle owner. Runs on the WinForms UI thread.</summary>
internal sealed class TrayHost : ApplicationContext
{
    private readonly NotifyIcon _tray;
    private readonly MotionOrchestrator _orchestrator;
    private readonly AppSettings _settings;
    private readonly Icon _trayIcon;
    private readonly IntPtr _trayIconHandle;
    private SettingsForm? _settingsForm;
    private readonly SynchronizationContext? _ui;

    public TrayHost()
    {
        // Captured before the watcher starts. Faulted fires on the watcher thread; the old
        // code looked for Application.OpenForms[0], which is empty in the normal tray-only
        // session, so the "event hooks stopped" balloon was silently dropped exactly when
        // it mattered.
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _settings = AppSettings.Load();

        _orchestrator = new MotionOrchestrator(_settings);
        _orchestrator.Start();
        _orchestrator.Faulted += msg =>
        {
            try
            {
                void ShowBalloon()
                {
                    try
                    {
                        _tray!.ShowBalloonTip(5000, "WinMotion 事件监听已停止",
                            $"窗口动画暂时不可用：{msg}。日志在 %LOCALAPPDATA%\\WinMotion。",
                            ToolTipIcon.Warning);
                    }
                    catch { /* tray gone */ }
                }
                if (_ui != null) _ui.Post(_ => ShowBalloon(), null);
                else
                {
                    var form = Application.OpenForms.Count > 0 ? Application.OpenForms[0] : null;
                    if (form != null) form.BeginInvoke(ShowBalloon);
                }
            }
            catch { /* tray not created yet */ }
        };

        _trayIcon = CreateIcon(out _trayIconHandle);
        _tray = new NotifyIcon
        {
            Icon = _trayIcon,
            Text = "WinMotion — 窗口动画增强",
            Visible = true,
        };

        var menu = new ContextMenuStrip();

        var miToggle = new ToolStripMenuItem("启用动画") { Checked = _settings.Enabled };
        miToggle.Click += (_, _) =>
        {
            var on = !_settings.Enabled;
            _orchestrator.SetEnabled(on);
            miToggle.Checked = on;
            _settings.Save();
        };

        var miSettings = new ToolStripMenuItem("设置...", null, (_, _) => ShowSettings());
        var miShortcut = new ToolStripMenuItem("创建桌面快捷方式", null, (_, _) => Shortcut.CreateOnDesktop());
        var miVerbose = new ToolStripMenuItem("记录详细日志")
        {
            Checked = Log.Verbose,
            ToolTipText = "排查动画缺失等问题时打开，日志在 %LOCALAPPDATA%\\WinMotion",
        };
        miVerbose.Click += (_, _) =>
        {
            Log.Verbose = !Log.Verbose;
            miVerbose.Checked = Log.Verbose;
        };
        var miDiagnostics = new ToolStripMenuItem("导出诊断摘要", null, (_, _) =>
        {
            var path = _orchestrator.ExportDiagnostics();
            try
            {
                if (path != null)
                    _tray.ShowBalloonTip(4000, "诊断摘要已导出", path, ToolTipIcon.Info);
                else
                    _tray.ShowBalloonTip(4000, "导出诊断摘要失败",
                        "无法写入诊断文件，详情见日志。", ToolTipIcon.Warning);
            }
            catch { /* tray gone */ }
        });
        var miAutostart = new ToolStripMenuItem("开机自启") { Checked = Autostart.IsEnabled() };
        miAutostart.Click += (_, _) =>
        {
            var want = !Autostart.IsEnabled();
            if (!Autostart.TrySetEnabled(want, out var why))
            {
                miAutostart.Checked = Autostart.IsEnabled();
                try
                {
                    _tray.ShowBalloonTip(4000, "无法修改开机自启", why, ToolTipIcon.Warning);
                }
                catch { /* tray gone */ }
                return;
            }
            miAutostart.Checked = Autostart.IsEnabled();
        };

        var miExit = new ToolStripMenuItem("退出", null, (_, _) =>
        {
            _tray.Visible = false;
            _orchestrator.Dispose();
            Application.Exit();
        });

        // The menu is the OTHER place these two switches live, and both are also on the
        // settings page. Their checks were only ever set at construction and on their own
        // click, so turning animation off in the settings page left the tray showing
        // "启用动画 ✓" — a menu that lies about the state it controls. Refresh on open:
        // it costs nothing and covers every writer (settings page, autostart repair).
        menu.Opening += (_, _) =>
        {
            miToggle.Checked = _settings.Enabled;
            miAutostart.Checked = Autostart.IsEnabled();
        };

        menu.Items.AddRange(
        [
            miToggle,
            new ToolStripSeparator(),
            miSettings,
            miShortcut,
            miVerbose,
            miDiagnostics,
            miAutostart,
            new ToolStripSeparator(),
            miExit,
        ]);
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowSettings();

        Log.Info("tray host ready");
        Program.WatchForQuitRequest();
        Program.WatchForSecondInstance(_tray);
        Program.WatchForSettingsRequest(ShowSettings);

        // a tray-only app is invisible to someone who has never met it — make sure
        // there is something on the desktop to double-click (first run only; after the
        // user deliberately deletes it, the tray menu's "创建桌面快捷方式" recreates it)
        Shortcut.EnsureOnFirstRun(_settings);

        var startupTab = -1;
        foreach (var a in Environment.GetCommandLineArgs())
        {
            const string flag = "--settings-tab=";
            if (a.StartsWith(flag, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(a[flag.Length..], out var t) && t is >= 0 and <= 2)
                startupTab = t;
        }
        if (Environment.GetCommandLineArgs().Contains("--settings"))
        {
            // handy for screenshots and for "open settings" shortcuts; must run after
            // the message loop starts, hence the one-shot timer
            var open = new System.Windows.Forms.Timer { Interval = 120 };
            open.Tick += (_, _) =>
            {
                open.Stop();
                open.Dispose();
                ShowSettings(startupTab);
            };
            open.Start();
        }
    }

    private void ShowSettings(int tab = -1)
    {
        if (_settingsForm is { IsDisposed: false })
        {
            if (tab is >= 0 and <= 2) _settingsForm.SelectTab(tab);
            if (_settingsForm.WindowState == FormWindowState.Minimized)
                _settingsForm.WindowState = FormWindowState.Normal;
            _settingsForm.Show();
            _settingsForm.Activate();
            _settingsForm.TopMost = true;
            _settingsForm.TopMost = false;
            _settingsForm.BringToFront();
            return;
        }
        // Where the page should grow from: the cursor is on the tray icon (or on the
        // menu item that was just clicked) at exactly this moment. Read BEFORE the
        // window is created — by the time it is shown the pointer may have moved.
        var origin = Cursor.Position;
        _settingsForm = new SettingsForm(_settings, _orchestrator, origin, tab);
        _settingsForm.Show();
        // Show() alone does not take the foreground from another app's window: the page
        // could open behind a maximised browser and look like "nothing happened". The
        // TopMost round-trip is the documented way to force a foreground raise without
        // leaving the window pinned above everything.
        _settingsForm.Activate();
        _settingsForm.TopMost = true;
        _settingsForm.TopMost = false;
        _settingsForm.BringToFront();
        Log.Debug($"settings open: state={_settingsForm.WindowState} "
                  + $"iconic={NativeMethods.IsIconic(_settingsForm.Handle)}");
    }

    /// <summary>
    /// The tray icon IS the app icon, not a second drawing of it. Two hand-drawn
    /// variants is how the tray stayed violet while the desktop shortcut, the title bar
    /// and the taskbar kept the old blue — every surface must read from app.ico.
    /// </summary>
    private static Icon CreateIcon(out IntPtr handle)
    {
        handle = IntPtr.Zero;
        try
        {
            var ico = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (ico != null) return ico;
        }
        catch { /* fall through to the drawn stand-in */ }

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var path = new GraphicsPath();
            path.AddArc(2, 2, 12, 12, 180, 90);
            path.AddArc(18, 2, 12, 12, 270, 90);
            path.AddArc(18, 18, 12, 12, 0, 90);
            path.AddArc(2, 18, 12, 12, 90, 90);
            path.CloseFigure();
            using var brush = new LinearGradientBrush(new Rectangle(0, 0, 32, 32),
                Color.FromArgb(150, 118, 240), Color.FromArgb(106, 70, 208), 60f);
            g.FillPath(brush, path);
            using var font = new Font("Segoe UI", 15f, FontStyle.Bold, GraphicsUnit.Pixel);
            var sz = g.MeasureString("W", font);
            g.DrawString("W", font, Brushes.White, 16 - sz.Width / 2, 16 - sz.Height / 2);
        }
        handle = bmp.GetHicon();
        return Icon.FromHandle(handle);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _orchestrator.Dispose();
            _trayIcon.Dispose();
            if (_trayIconHandle != IntPtr.Zero) NativeMethods.DestroyIcon(_trayIconHandle);
        }
        base.Dispose(disposing);
    }
}
