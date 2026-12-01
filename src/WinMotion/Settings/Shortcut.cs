using System.Reflection;

namespace WinMotion;

/// <summary>
/// Desktop discoverability. WinMotion lives in the tray, and a tray-only app is
/// effectively invisible to a user who has never met it: "双击了、没窗口、没图标、
/// 我怎么打开？" The first run therefore places a shortcut on the desktop (pointing at
/// the real exe, carrying its icon), and the tray menu can recreate it after the user
/// deletes it.
///
/// .lnk creation goes through the WScript.Shell COM object — driven by reflection so
/// the project needs neither a COM reference nor dynamic/Microsoft.CSharp.
/// </summary>
internal static class Shortcut
{
    public static string DesktopLinkPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "WinMotion.lnk");

    public static bool Exists => File.Exists(DesktopLinkPath);

    /// <summary>Creates (or overwrites) the desktop shortcut. Never throws.</summary>
    public static void CreateOnDesktop()
    {
        try
        {
            var target = Environment.ProcessPath;
            if (string.IsNullOrEmpty(target) || !File.Exists(target)) return;

            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;
            var shell = Activator.CreateInstance(shellType);
            if (shell == null) return;

            try
            {
                var link = shellType.InvokeMember("CreateShortcut",
                    BindingFlags.InvokeMethod, null, shell, [DesktopLinkPath]);
                if (link == null) return;
                var linkType = link.GetType();
                try
                {
                    Set(linkType, link, "TargetPath", target);
                    Set(linkType, link, "WorkingDirectory", AppContext.BaseDirectory);
                    Set(linkType, link, "Description", "WinMotion — macOS 风格窗口动画");
                    Set(linkType, link, "IconLocation", $"{target},0");
                    linkType.InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
                }
                finally
                {
                    System.Runtime.InteropServices.Marshal.ReleaseComObject(link);
                }
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.ReleaseComObject(shell);
            }
            Log.Info($"desktop shortcut ready: {DesktopLinkPath}");
        }
        catch (Exception ex)
        {
            Log.Debug($"desktop shortcut failed: {ex.Message}");
        }
    }

    /// <summary>First run only: never re-create behind the user's back after they
    /// deliberately deleted the shortcut — the tray menu item is for that. "First run" is
    /// recorded in the settings file, because "the file is missing" is not evidence of a
    /// first run: it is also what a deliberate delete looks like.</summary>
    public static void EnsureOnFirstRun(AppSettings settings)
    {
        if (settings.ShortcutOffered) return;
        settings.ShortcutOffered = true;
        settings.Save();          // spend the offer first: a failure must not retry forever
        if (Exists) return;
        CreateOnDesktop();
    }

    private static void Set(Type t, object obj, string prop, string value)
        => t.InvokeMember(prop, BindingFlags.SetProperty, null, obj, [value]);
}
