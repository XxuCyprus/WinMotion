using Microsoft.Win32;

namespace WinMotion;

internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "WinMotion";

    /// <summary>True only when the Run value exists AND points at THIS executable. A
    /// value left behind by an older copy / another folder is stale: the toggle must
    /// read OFF so turning it on rewrites the current path.</summary>
    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            if (key?.GetValue(ValueName) is not string raw) return false;
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return false;
            return string.Equals(raw.Trim(), Quote(exe), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Writes the Run value and reads it back. Returns false with a reason on
    /// any failure so callers can show the error and roll their toggle back instead of
    /// displaying a state that was never persisted.</summary>
    public static bool TrySetEnabled(bool enabled, out string error)
    {
        error = string.Empty;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (key == null)
            {
                error = "无法打开开机启动注册表项";
                return false;
            }
            if (enabled)
            {
                var exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe))
                {
                    error = "无法确定当前程序路径";
                    return false;
                }
                key.SetValue(ValueName, Quote(exe));
                if (!IsEnabled())
                {
                    error = "写入后校验失败";
                    return false;
                }
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                if (IsEnabled())
                {
                    error = "删除后校验失败";
                    return false;
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Error($"autostart toggle failed: {ex.Message}");
            return false;
        }
    }

    public static void SetEnabled(bool enabled) => TrySetEnabled(enabled, out _);

    private static string Quote(string exe) => $"\"{exe}\"";
}
