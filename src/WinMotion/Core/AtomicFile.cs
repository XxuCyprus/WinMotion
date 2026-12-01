namespace WinMotion;

/// <summary>
/// Small state files (dim ledger, animation lease, settings) are read back at startup
/// and may be written from several threads. A half-written file is worse than a stale
/// one: the reader would fall into its catch block and silently skip recovery. Every
/// write here is therefore temp-file-then-rename, which is atomic on NTFS.
///
/// Writers are serialised per path with an in-process gate; cross-process is not a
/// concern because WinMotion is single-instance.
/// </summary>
internal static class AtomicFile
{
    private static readonly object Gate = new();

    public static void WriteAllText(string path, string content)
    {
        lock (Gate)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var tmp = path + ".tmp";
            File.WriteAllText(tmp, content);
            // MOVEFILE_REPLACE_EXISTING: either the old file or the new one, never a mix
            File.Move(tmp, path, overwrite: true);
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
