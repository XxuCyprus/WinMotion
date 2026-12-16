namespace WinMotion;

/// <summary>
/// Small state files (dim ledger, animation lease, settings) are read back at startup
/// and may be written from several threads. A half-written file is worse than a stale
/// one: the reader would fall into its catch block and silently skip recovery. Every
/// write here is therefore temp-file-then-rename, which is atomic on NTFS.
///
/// The temp name is unique per process+call. A fixed "path.tmp" collided with a reader
/// or another write holding it open, which the field log recorded four times as
/// "dim ledger write failed: Access to the path is denied" — and a single failure
/// silently refused the animation. Transient sharing/IO failures are retried a few
/// times with a short backoff; the temp file is always removed on failure.
/// </summary>
internal static class AtomicFile
{
    private static readonly object Gate = new();
    public const int WriteAttempts = 4;

    public static void WriteAllText(string path, string content)
    {
        lock (Gate)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            Exception? last = null;
            for (var attempt = 0; attempt < WriteAttempts; attempt++)
            {
                var tmp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllText(tmp, content);
                    // MOVEFILE_REPLACE_EXISTING: either the old file or the new one, never a mix
                    File.Move(tmp, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    last = ex;
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best-effort cleanup */ }
                    if (attempt + 1 < WriteAttempts) Thread.Sleep(10 + attempt * 10);
                }
                catch
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best-effort cleanup */ }
                    throw;
                }
            }
            throw new IOException($"state write failed after {WriteAttempts} attempts: {last?.Message}", last);
        }
    }

    public static bool TryReadAllText(string path, out string content)
    {
        content = string.Empty;
        try
        {
            if (!File.Exists(path)) return false;
            content = File.ReadAllText(path);
            return true;
        }
        catch (Exception ex)
        {
            Log.Debug($"state read failed ({Path.GetFileName(path)}): {ex.Message}");
            return false;
        }
    }

    public static void Delete(string path)
    {
        lock (Gate)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception ex)
            {
                Log.Debug($"state delete failed ({Path.GetFileName(path)}): {ex.Message}");
            }
        }
    }
}
