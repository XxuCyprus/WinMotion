using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ClickProbe;

/// <summary>
/// Drives the real gesture through the real input pipeline.
///
/// A test that calls ShowWindow(SW_RESTORE) proves nothing about WinMotion: the whole
/// restore path hangs off the low-level mouse hook, which only ever sees genuine input.
/// SendInput produces input indistinguishable from a mouse (the hook receives it, the
/// shell receives it), so "click the taskbar icon" here is the user's click.
/// </summary>
internal static class Program
{
    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, System.Text.StringBuilder sb, int max);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint attachTo, bool doAttach);

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public MOUSEINPUT mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    private const uint SWP_NOMOVE = 0x0002, SWP_NOSIZE = 0x0001, SWP_NOACTIVATE = 0x0010;
    private const uint INPUT_MOUSE = 0;
    private const uint MOVE = 0x0001, ABSOLUTE = 0x8000, LEFTDOWN = 0x0002, LEFTUP = 0x0004;

    private static int Main(string[] args)
    {
        SetProcessDPIAware(); // coordinates are PHYSICAL pixels, like the taskbar dump
        if (args.Length == 0) { Usage(); return 2; }
        switch (args[0])
        {
            case "state": return State(ParseHwnd(args[1]));
            case "min": ShowWindow(ParseHwnd(args[1]), 6); return 0;
            case "restore": ShowWindow(ParseHwnd(args[1]), 9); return 0;
            case "click":
                Click(int.Parse(args[1]), int.Parse(args[2]),
                      args.Length > 3 ? int.Parse(args[3]) : 70);
                return 0;
            case "drag":
                Drag(int.Parse(args[1]), int.Parse(args[2]),
                     int.Parse(args[3]), int.Parse(args[4]),
                     args.Length > 5 ? int.Parse(args[5]) : 8);
                return 0;
            case "watch":
                return Watch(ParseHwnd(args[1]), args.Length > 2 ? int.Parse(args[2]) : 1500);
            // one process, one timeline: state before the click, every transition after it
            case "clickwatch":
                return ClickWatch(ParseHwnd(args[1]), int.Parse(args[2]), int.Parse(args[3]),
                    args.Length > 4 ? int.Parse(args[4]) : 2500);
            // rapid repeats: does the reversal chain hold, and where does it END
            case "multiclick":
                return MultiClick(ParseHwnd(args[1]), int.Parse(args[2]), int.Parse(args[3]),
                    int.Parse(args[4]), args.Length > 5 ? int.Parse(args[5]) : 230,
                    args.Length > 6 ? int.Parse(args[6]) : 3000);
            // two windows, one interleaved click stream
            case "duo":
                return Duo(ParseHwnd(args[1]), int.Parse(args[2]), int.Parse(args[3]),
                           ParseHwnd(args[4]), int.Parse(args[5]), int.Parse(args[6]),
                           args[7], int.Parse(args[8]), int.Parse(args[9]));
            case "fg":
                var f = GetForegroundWindow();
                var sb = new System.Text.StringBuilder(256);
                GetClassName(f, sb, 256);
                GetWindowThreadProcessId(f, out var fpid);
                Console.WriteLine($"fg=0x{f.ToInt64():X} class='{sb}' pid={fpid}");
                return 0;
            case "focus":
                // Bring the target to the foreground. A taskbar click on a BACKGROUND
                // window ACTIVATES it; only a click on the foreground window minimises.
                // A harness that ignores this measures "nothing happened" and calls it a
                // product bug.
                //
                // SetForegroundWindow alone is refused for a background process (the
                // foreground lock). Attaching to the current foreground thread's input
                // queue first is the documented way around it — the two threads then
                // share one input state, so the call is allowed.
                var target = ParseHwnd(args[1]);
                // RAISE FIRST. A window that was shown behind another app cannot receive
                // the click that would focus it — the click lands on whatever is on top,
                // and "the window never became foreground" is then misread as a product
                // bug. Raising is unprivileged and does not steal focus by itself.
                SetWindowPos(target, IntPtr.Zero /*HWND_TOP*/, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                var fg = GetForegroundWindow();
                var fgThread = GetWindowThreadProcessId(fg, out _);
                var me = GetCurrentThreadId();
                var attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
                try { SetForegroundWindow(target); }
                finally { if (attached) AttachThreadInput(me, fgThread, false); }
                return 0;
            case "dpi":
            {
                GetCursorPos(out var cp0);
                Console.WriteLine($"screen={GetSystemMetrics(0)}x{GetSystemMetrics(1)} "
                                  + $"dpi={GetDpiForSystem()} cursor={cp0.X},{cp0.Y}");
                var tx = args.Length > 2 ? int.Parse(args[1]) : 2052;
                var ty = args.Length > 2 ? int.Parse(args[2]) : 1752;
                SetCursorPos(tx, ty);
                Thread.Sleep(120);
                GetCursorPos(out var cp1);
                // The exact arithmetic Send() performs for an ABSOLUTE move. Over 65535
                // means the injection wraps and lands somewhere the caller never asked
                // for — the failure that invalidated two rounds of click measurements.
                var nx = (long)tx * 65535 / Math.Max(1, GetSystemMetrics(0) - 1);
                var ny = (long)ty * 65535 / Math.Max(1, GetSystemMetrics(1) - 1);
                Console.WriteLine($"target={tx},{ty} cursor_after={cp1.X},{cp1.Y} "
                                  + $"exact={(cp1.X == tx && cp1.Y == ty)} "
                                  + $"abs_normalised={nx},{ny} overflows={(nx > 65535 || ny > 65535)}");
                return 0;
            }
            case "move":
                // pointer-only move: NO button events at all. Used to prove that a freed
                // drag really is free — if the shell still held a capture, whatever it was
                // dragging would follow this move and its geometry would change.
                SetCursorPos(int.Parse(args[1]), int.Parse(args[2]));
                return 0;
            case "cursor":
                GetCursorPos(out var p);
                Console.WriteLine($"{p.X},{p.Y}");
                return 0;
            // per-frame trace of what the WINDOW does (rect + pixel content), not what the
            // log says: "jumps once after the restore" is either a rect change or a
            // content change, and they need opposite fixes
            case "trace":
                return Trace(ParseHwnd(args[1]), int.Parse(args[2]), int.Parse(args[3]),
                    int.Parse(args[4]), int.Parse(args[5]), int.Parse(args[6]),
                    args.Length > 7 ? args[7] : null,
                    args.Length > 9 ? (int.Parse(args[8]), int.Parse(args[9])) : null);
            default: Usage(); return 2;
        }
    }

    /// <summary>
    /// Per-frame trace of a dock click at ~4ms. One BitBlt of a small patch per probe
    /// point per frame: GetPixel forces a full readback each call (~7ms), which is far
    /// too coarse to see a 1-2 frame flash — the whole question here is sub-frame.
    /// </summary>
    private static int Trace(IntPtr h, int clickX, int clickY, int minAtMs, int clickAtMs,
        int totalMs, string? outFile, (int X, int Y)? patch = null)
    {
        // probe points are taken while the window is still VISIBLE: an iconic window
        // reports the -32000 sentinel and every sample would be desktop
        GetWindowRect(h, out var r0);
        var w = r0.R - r0.L;
        var hgt = r0.B - r0.T;
        // ONE patch: a second BitBlt per frame doubles the cost, and the screen readback
        // is the whole budget (~3ms). 1 patch = ~100 samples/sec, which is the only way
        // to see a 1-2 frame flash.
        var pts = new (int X, int Y)[]
        {
            patch ?? (r0.L + w / 2, r0.T + hgt / 3),
        };

        const int Patch = 12;
        var screen = GetDC(IntPtr.Zero);
        var mem = CreateCompatibleDC(screen);
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = Patch, biHeight = -Patch, biPlanes = 1, biBitCount = 32,
            },
        };
        var dib = CreateDIBSection(mem, ref bmi, 0, out var bits, IntPtr.Zero, 0);
        SelectObject(mem, dib);

        var sb = new System.Text.StringBuilder("t,iconic,x,y,w,h,r,g,b\n");
        var buf = new byte[Patch * Patch * 4];
        var sw = Stopwatch.StartNew();
        var clicked = false;
        var minimized = minAtMs < 0;
        while (sw.ElapsedMilliseconds < totalMs)
        {
            if (!minimized && sw.ElapsedMilliseconds >= minAtMs)
            {
                Console.WriteLine($"{sw.ElapsedMilliseconds,5}ms MINIMIZE");
                SendMessage(h, WM_SYSCOMMAND, SC_MINIMIZE, IntPtr.Zero);
                minimized = true;
            }
            if (!clicked && sw.ElapsedMilliseconds >= clickAtMs)
            {
                Console.WriteLine($"{sw.ElapsedMilliseconds,5}ms CLICK {clickX},{clickY}");
                Click(clickX, clickY, 70);
                clicked = true;
            }
            long t = sw.ElapsedMilliseconds;
            GetWindowRect(h, out var r);
            long sr = 0, sg = 0, sbl = 0;
            foreach (var pt in pts)
            {
                if (!BitBlt(mem, 0, 0, Patch, Patch, screen, pt.X - Patch / 2, pt.Y - Patch / 2, 0x00CC0020))
                    continue;
                Marshal.Copy(bits, buf, 0, buf.Length);
                for (var i = 0; i < buf.Length; i += 4)
                {
                    sbl += buf[i]; sg += buf[i + 1]; sr += buf[i + 2]; // BGRA in a 32bpp DIB
                }
            }
            var n = Patch * Patch * pts.Length;
            sb.AppendLine($"{t},{IsIconic(h)},{r.L},{r.T},{r.R - r.L},{r.B - r.T},{sr / n},{sg / n},{sbl / n}");
            var spent = (int)(sw.ElapsedMilliseconds - t);
            if (spent < 3) Thread.Sleep(3 - spent);
        }

        DeleteObject(dib);
        DeleteDC(mem);
        ReleaseDC(IntPtr.Zero, screen);

        var text = sb.ToString();
        if (!string.IsNullOrEmpty(outFile)) File.WriteAllText(outFile, text);
        else Console.Write(text);
        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
    }

    private const uint WM_SYSCOMMAND = 0x0112;
    private const int SC_MINIMIZE = 0xF020;
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr h, uint msg, int w, IntPtr l);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFO bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(IntPtr dc, int x, int y);

    private static void Usage()
        => Console.Error.WriteLine("clickprobe state|min|restore <hwnd> | click <x> <y> [holdMs] | watch <hwnd> [ms] | cursor");

    private static IntPtr ParseHwnd(string s)
        => new(long.Parse(s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s[2..] : s,
            s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? System.Globalization.NumberStyles.HexNumber
                : System.Globalization.NumberStyles.Integer));

    private static int State(IntPtr h)
        => Print(h, 0) ? 0 : 1;

    /// <summary>
    /// Two windows, one click stream: clicks follow <paramref name="pattern"/> ('A'/'B')
    /// at a fixed cadence and BOTH windows are sampled for every flip, so an interleaved
    /// test can say "A got 100 clicks and flipped 96, B got 40 and flipped 40" instead of
    /// guessing. Late transitions are sampled during the gap, not only right after the
    /// click — a restore that lands 180ms after the press is still this click's answer.
    /// </summary>
    private static int Duo(IntPtr ha, int xa, int ya, IntPtr hb, int xb, int yb,
        string pattern, int gapMs, int clicks)
    {
        if (pattern.Length == 0) { Console.WriteLine("pattern is empty"); return 2; }
        var sw = Stopwatch.StartNew();
        var lastA = Key(ha);
        var lastB = Key(hb);
        var startA = lastA;
        var startB = lastB;
        int flipsA = 0, flipsB = 0, ca = 0, cb = 0;
        Console.WriteLine($"PATTERN {pattern} gap={gapMs} clicks={clicks}");
        Console.WriteLine($"START A={lastA} B={lastB}");

        for (var i = 0; i < clicks; i++)
        {
            var due = i * (long)gapMs;
            var wait = due - sw.ElapsedMilliseconds;
            if (wait > 0) Thread.Sleep((int)wait);
            var ch = pattern[i % pattern.Length];
            var x = ch == 'A' ? xa : xb;
            var y = ch == 'A' ? ya : yb;
            Console.WriteLine($"{sw.ElapsedMilliseconds,6}ms CLICK {ch} {x},{y}");
            if (ch == 'A') ca++; else cb++;
            Click(x, y, 60);
            Sample(sw, ha, hb, ref lastA, ref lastB, ref flipsA, ref flipsB);
            // keep sampling until the next click is due: the hand-over can finish long
            // after the press (measured 750ms), and a flip nobody observed is a flip the
            // report would call "lost"
            var next = (i + 1) * (long)gapMs;
            while (sw.ElapsedMilliseconds < next - 4)
            {
                Thread.Sleep(4);
                Sample(sw, ha, hb, ref lastA, ref lastB, ref flipsA, ref flipsB);
            }
        }

        // let the last gesture settle, still sampling
        var end = sw.ElapsedMilliseconds + 1600;
        while (sw.ElapsedMilliseconds < end)
        {
            Thread.Sleep(4);
            Sample(sw, ha, hb, ref lastA, ref lastB, ref flipsA, ref flipsB);
        }
        Console.WriteLine($"SUMMARY A_clicks={ca} A_flips={flipsA} A_start={startA} A_end={lastA} "
                          + $"B_clicks={cb} B_flips={flipsB} B_start={startB} B_end={lastB}");
        return 0;
    }

    private static void Sample(Stopwatch sw, IntPtr ha, IntPtr hb,
        ref string lastA, ref string lastB, ref int flipsA, ref int flipsB)
    {
        var ka = Key(ha);
        if (ka != lastA) { flipsA++; Console.WriteLine($"{sw.ElapsedMilliseconds,6}ms A {ka}"); lastA = ka; }
        var kb = Key(hb);
        if (kb != lastB) { flipsB++; Console.WriteLine($"{sw.ElapsedMilliseconds,6}ms B {kb}"); lastB = kb; }
    }

    private static string Key(IntPtr h)
        => !IsWindow(h) ? "gone" : $"{IsIconic(h)}/{IsWindowVisible(h)}";

    private static bool Print(IntPtr h, long t)
    {
        if (!IsWindow(h))
        {
            Console.WriteLine($"{t,5}ms GONE");
            return false;
        }
        GetWindowRect(h, out var r);
        var fg = GetForegroundWindow() == h;
        Console.WriteLine($"{t,5}ms iconic={IsIconic(h),-5} visible={IsWindowVisible(h),-5} "
                          + $"fg={fg,-5} rect={r.L},{r.T} {r.R - r.L}x{r.B - r.T}");
        return true;
    }

    /// <summary>Polls the window state at frame rate. The transitions are what matter:
    /// a window that goes visible and then iconic again is the "闪一下然后关掉".</summary>
    private static int Watch(IntPtr h, int totalMs)
    {
        var sw = Stopwatch.StartNew();
        string? last = null;
        while (sw.ElapsedMilliseconds < totalMs)
        {
            var iconic = IsIconic(h);
            var visible = IsWindowVisible(h);
            var alive = IsWindow(h);
            var key = $"{alive}/{iconic}/{visible}";
            if (key != last)
            {
                Print(h, sw.ElapsedMilliseconds);
                last = key;
            }
            Thread.Sleep(8);
        }
        return 0;
    }

    /// <summary>N clicks spaced <paramref name="gapMs"/> apart, starting at 300ms, with the
    /// same transition timeline as clickwatch. Parity decides the expected end state:
    /// from an iconic window an odd click count must leave it VISIBLE.</summary>
    private static int MultiClick(IntPtr h, int x, int y, int count, int gapMs, int totalMs)
    {
        var sw = Stopwatch.StartNew();
        var next = 300;
        string? last = null;
        Print(h, 0);
        while (sw.ElapsedMilliseconds < totalMs)
        {
            if (count > 0 && sw.ElapsedMilliseconds >= next)
            {
                Console.WriteLine($"{sw.ElapsedMilliseconds,5}ms CLICK {x},{y} (#{count})");
                Click(x, y, 60);
                count--;
                next += gapMs;
            }
            var key = $"{IsWindow(h)}/{IsIconic(h)}/{IsWindowVisible(h)}";
            if (key != last)
            {
                Print(h, sw.ElapsedMilliseconds);
                last = key;
            }
            Thread.Sleep(4);
        }
        return 0;
    }

    /// <summary>State timeline around a real click: the click lands at <paramref name="clickAtMs"/>,
    /// every iconic/visible transition is printed with its timestamp.</summary>
    private static int ClickWatch(IntPtr h, int x, int y, int totalMs, int clickAtMs = 300)
    {
        var sw = Stopwatch.StartNew();
        string? last = null;
        var clicked = false;
        Print(h, 0);
        while (sw.ElapsedMilliseconds < totalMs)
        {
            if (!clicked && sw.ElapsedMilliseconds >= clickAtMs)
            {
                Console.WriteLine($"{sw.ElapsedMilliseconds,5}ms CLICK {x},{y}");
                Click(x, y, 70);
                clicked = true;
            }
            var key = $"{IsWindow(h)}/{IsIconic(h)}/{IsWindowVisible(h)}";
            if (key != last)
            {
                Print(h, sw.ElapsedMilliseconds);
                last = key;
            }
            Thread.Sleep(8);
        }
        return 0;
    }

    /// <summary>
    /// A real press-move-release between two points. Used to prove that a swallowed
    /// taskbar press is handed back to the shell: if it is not, the icon cannot move.
    /// </summary>
    /// <summary>
    /// A real press-move-release.
    ///
    /// The moves MUST go through SendInput, not SetCursorPos: SetCursorPos relocates the
    /// pointer without producing any input event, so a WH_MOUSE_LL hook never sees it and
    /// WinMotion's drag detection (which is entirely threshold-on-movement) can never
    /// fire. A test built on SetCursorPos "proves" that dragging does not restore the
    /// window — because nothing about it ever looked like a drag to anybody.
    /// </summary>
    private static void Drag(int x1, int y1, int x2, int y2, int steps)
    {
        SetCursorPos(x1 - 80, y1 - 80);
        Thread.Sleep(120);
        Send(MOVE | ABSOLUTE, x1, y1);   // enter the button the way a hand would
        Thread.Sleep(120);
        Send(LEFTDOWN, 0, 0);
        Thread.Sleep(90);
        for (var i = 1; i <= steps; i++)
        {
            Send(MOVE | ABSOLUTE, x1 + (x2 - x1) * i / steps, y1 + (y2 - y1) * i / steps);
            Thread.Sleep(26);
        }
        Thread.Sleep(60);
        Send(LEFTUP, 0, 0);
    }

    private static void Click(int x, int y, int holdMs)
    {
        // Park the pointer AWAY first, then arrive, then click. Windows 11's taskbar is
        // XAML: it acts on a pointer that has ENTERED the button, so a click whose only
        // move is a no-op is ignored.
        //
        // Both moves go through SetCursorPos, which works in the same PHYSICAL pixels the
        // taskbar reports. The injected absolute move that used to sit between them is
        // gone on purpose: its dx/dy come from GetSystemMetrics(SM_CXSCREEN), which is
        // DPI-virtualised, so on a 150% display 2064*65535/1919 overflows 65535 and the
        // cursor lands somewhere else entirely. Measured drift across four clicks:
        // (2064,1752) -> (2065,1753) -> (2062,1703) -> (1962,1587). The hook correctly
        // answered "not over a taskbar button" for the last two, and this harness spent
        // an hour blaming the application for losing clicks it never received.
        SetCursorPos(Math.Max(0, x - 60), Math.Max(0, y - 60));
        Thread.Sleep(40);
        SetCursorPos(x, y);
        Thread.Sleep(90);
        // The injected MOVE is not decoration: Windows 11's taskbar is XAML and only acts
        // on a pointer that has ENTERED the button through the input stack. SetCursorPos
        // relocates the pointer without producing any input event, so a click whose only
        // approach is SetCursorPos is ignored by the shell — measured as "the dock click
        // minimised nothing at all". The absolute coordinates are exact here because this
        // tool calls SetProcessDPIAware() and GetSystemMetrics therefore reports physical
        // pixels (2880x1800 on this machine).
        Send(MOVE | ABSOLUTE, x, y);
        Thread.Sleep(40);
        Send(LEFTDOWN, 0, 0);
        Thread.Sleep(holdMs);
        Send(LEFTUP, 0, 0);
    }

    private static void Send(uint flags, int x, int y)
    {
        var w = GetSystemMetrics(0);
        var h = GetSystemMetrics(1);
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            mi = new MOUSEINPUT
            {
                dx = (int)((long)x * 65535 / Math.Max(1, w - 1)),
                dy = (int)((long)y * 65535 / Math.Max(1, h - 1)),
                dwFlags = flags,
            },
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int i);
}
