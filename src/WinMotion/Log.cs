namespace WinMotion;

internal static class Log
{
    private static readonly object Gate = new();
    private static string Dir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinMotion");
    public static string FilePath => Path.Combine(Dir, "winmotion.log");

    private static volatile bool _verbose;

    /// <summary>Written from the tray thread, read from every other thread.</summary>
    public static bool Verbose
    {
        get => _verbose;
        set => _verbose = value;
    }

    /// <summary>
    /// Info is queued like Debug: the watcher thread calls it (display changes, module
    /// milestones) and a synchronous append (create dir, stat, rotate, open, write)
    /// under the shared disk gate is exactly the kind of stall that thread must never
    /// take — a busy volume showed up in production logs as multi-second gaps.
    /// Error stays synchronous: it is rare, and crash forensics need it on disk even
    /// when the async stream dies with the process.
    /// </summary>
    public static void Info(string msg)
        => Enqueue($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [INFO] {msg}{Environment.NewLine}");

    public static void Error(string msg) => Write("ERR ", msg);

    /// <summary>
    /// Debug logging runs on the watcher thread — the one thread whose latency decides
    /// whether an open animation flashes. A synchronous append (create dir, stat file,
    /// open, write, close) costs milliseconds on a busy volume, and in verbose mode it
    /// happens dozens of times per launch. Debug AND Info lines are therefore queued
    /// and written by a background thread; Error stays synchronous — it is rare, and
    /// crash forensics need it on disk even when the async stream dies with the process.
    /// </summary>
    public static void Debug(string msg)
    {
        if (!_verbose) return;
        Enqueue($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [DBG ] {msg}{Environment.NewLine}");
    }

    private static readonly Queue<string> Pending = new();
    private static Thread? _writer;
    private static volatile bool _shuttingDown;
    /// <summary>Lines handed to the writer but not yet on disk — Flush waits on THIS
    /// (the queue drains one Dequeue BEFORE the write completes, so a queue-based
    /// wait can return while the final lines are still in memory at exit).</summary>
    private static int _inFlight;

    private static void Enqueue(string line)
    {
        lock (Gate)
        {
            if (_shuttingDown || _writer == null && !StartWriterLocked()) { WriteRaw(line); return; }
            Pending.Enqueue(line);
            Interlocked.Increment(ref _inFlight);
            Monitor.Pulse(Gate);
        }
    }

    private static bool StartWriterLocked()
    {
        try
        {
            _writer = new Thread(WriterLoop) { IsBackground = true, Name = "WinMotion-LogWriter" };
            _writer.Start();
            return true;
        }
        catch
        {
            return false; // OutOfThreads etc. — fall back to synchronous writes
        }
    }

    private static void WriterLoop()
    {
        while (true)
        {
            string? line;
            lock (Gate)
            {
                while (Pending.Count == 0) Monitor.Wait(Gate);
                line = Pending.Dequeue();
            }
            WriteRaw(line);
            Interlocked.Decrement(ref _inFlight);
        }
    }

    /// <summary>Blocks until queued Debug lines reached DISK, not merely left the
    /// queue (bounded). Exit-path use.</summary>
    public static void Flush(int timeoutMs = 1500)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        lock (Gate)
        {
            while (Volatile.Read(ref _inFlight) > 0 && sw.ElapsedMilliseconds < timeoutMs)
                Monitor.Wait(Gate, 50);
            _shuttingDown = true;
        }
    }

    private static void Write(string level, string msg)
        => WriteRaw($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {msg}{Environment.NewLine}");

    private static readonly object DiskGate = new();
    /// <summary>Kept beside the active file: .1 .. .4 (2MB × 5 total).</summary>
    private const int MaxLogBackups = 4;

    private static void WriteRaw(string line)
    {
        try
        {
            lock (DiskGate)
            {
                Directory.CreateDirectory(Dir);
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > 2 * 1024 * 1024)
                {
                    // rotate, never destroy: the previous logs are the only forensic
                    // evidence available when a bug report says "it stopped working".
                    // Five files (main + .1 .. .4) keep several days of history at 2MB
                    // each; the old single rotation kept roughly 18 hours on a busy day.
                    // A locked target must degrade to appending to the oversized file —
                    // letting this throw skipped the append below and dropped EVERY
                    // subsequent line for the rest of the session, silently.
                    try
                    {
                        for (var i = MaxLogBackups - 1; i >= 1; i--)
                        {
                            var from = FilePath + "." + i;
                            var to = FilePath + "." + (i + 1);
                            if (!File.Exists(from)) continue;
                            if (File.Exists(to)) File.Delete(to);
                            File.Move(from, to);
                        }
                        var first = FilePath + ".1";
                        if (File.Exists(first)) File.Delete(first);
                        File.Move(FilePath, first);
                    }
                    catch { /* locked or transient: keep writing, retry next line */ }
                }
                File.AppendAllText(FilePath, line);
            }
        }
        catch
        {
            // logging must never take the app down
        }
    }
}
