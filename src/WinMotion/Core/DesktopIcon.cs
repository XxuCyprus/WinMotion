using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace WinMotion;

/// <summary>
/// The real 32bpp ARGB icon of a desktop item, fetched through the shell's own
/// IShellItemImageFactory. Pure COM, no process memory is touched: the desktop folder is
/// enumerated, the PIDL whose display name matches the name LVM_GETITEMTEXTW reported is
/// resolved to an IShellItemImageFactory, and GetImage returns the icon as an HBITMAP.
/// The old "icon" was a crop of the wallpaper square around the icon — enlarged, the
/// wallpaper came with it. Best effort: any failure returns null and the caller keeps the
/// snapshot crop.
/// </summary>
internal static class DesktopIcon
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx, cy; }

    private const uint SHCONTF_FOLDERS = 0x20;
    private const uint SHCONTF_NONFOLDERS = 0x40;
    private const uint SIGDN_NORMALDISPLAY = 0;
    private const int SIIGBF_BIGGERSIZEOK = 0x1;
    private const int SIIGBF_ICONONLY = 0x4;

    [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellFolder
    {
        [PreserveSig] int ParseDisplayName(IntPtr hwnd, IntPtr pbc,
            [MarshalAs(UnmanagedType.LPWStr)] string? pszDisplayName, out uint pchEaten,
            out IntPtr ppidl, out uint pdwAttributes);
        [PreserveSig] int EnumObjects(IntPtr hwnd, uint grfFlags, out IEnumIDList? ppenumIDList);
        [PreserveSig] int BindToObject(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int BindToStorage(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int CompareIDs(IntPtr lParam, IntPtr pidl1, IntPtr pidl2);
        [PreserveSig] int CreateViewObject(IntPtr hwndOwner, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetAttributesOf(uint cidl, IntPtr apidl, ref uint rgfInOut);
        [PreserveSig] int GetUIObjectOf(IntPtr hwndOwner, uint cidl, IntPtr apidl, ref Guid riid,
            IntPtr rgfReserved, out IntPtr ppv);
        [PreserveSig] int GetDisplayNameOf(IntPtr pidl, uint uFlags, IntPtr pName);
        [PreserveSig] int SetNameOf(IntPtr hwnd, IntPtr pidl,
            [MarshalAs(UnmanagedType.LPWStr)] string? pszName, uint uFlags, out IntPtr ppidlOut);
    }

    [ComImport, Guid("000214F2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumIDList
    {
        [PreserveSig] int Next(uint celt, out IntPtr rgelt, out uint pceltFetched);
        [PreserveSig] int Skip(uint celt);
        [PreserveSig] int Reset();
        [PreserveSig] int Clone(out IntPtr ppenum);
    }

    [ComImport, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetDesktopFolder(out IShellFolder? ppshf);

    [DllImport("shell32.dll")]
    private static extern int SHCreateItemFromIDList(IntPtr pidl, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? ppv);

    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
    [DllImport("ole32.dll")] private static extern void CoTaskMemFree(IntPtr ptr);
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, uint coInit);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();

    /// <summary>32bpp ARGB icon for the desktop item called <paramref name="displayName"/>
    /// (exactly the string LVM_GETITEMTEXTW returned). Caller owns the bitmap; null when
    /// the item cannot be matched or the shell refuses the image.</summary>
    public static Bitmap? TryGet(string? displayName, int sizePx = 96)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return null;
        sizePx = Math.Clamp(sizePx, 16, 256);
        var coHr = CoInitializeEx(IntPtr.Zero, 0 /* COINIT_MULTITHREADED */);
        try
        {
            if (SHGetDesktopFolder(out var folder) != 0 || folder == null) return null;
            try
            {
                if (folder.EnumObjects(IntPtr.Zero, SHCONTF_FOLDERS | SHCONTF_NONFOLDERS, out var e) != 0
                    || e == null) return null;
                try
                {
                    var nameBuf = Marshal.AllocCoTaskMem(512);
                    try
                    {
                        while (e.Next(1, out var pidl, out var fetched) == 0 && fetched == 1)
                        {
                            try
                            {
                                var name = ReadDisplayName(folder, pidl, nameBuf);
                                if (name == null
                                    || !string.Equals(name, displayName, StringComparison.OrdinalIgnoreCase))
                                    continue;
                                return FromPidl(pidl, sizePx);
                            }
                            finally
                            {
                                if (pidl != IntPtr.Zero) CoTaskMemFree(pidl);
                            }
                        }
                    }
                    finally { Marshal.FreeCoTaskMem(nameBuf); }
                }
                finally { try { Marshal.ReleaseComObject(e); } catch { } }
            }
            finally { try { Marshal.ReleaseComObject(folder); } catch { } }
        }
        catch (Exception ex)
        {
            Log.Debug($"desktop icon lookup failed: {ex.Message}");
        }
        finally
        {
            if (coHr == 0 || coHr == 1) { try { CoUninitialize(); } catch { } }
        }
        return null;
    }

    private static string? ReadDisplayName(IShellFolder folder, IntPtr pidl, IntPtr buf)
    {
        for (var i = 0; i < 512; i++) Marshal.WriteByte(buf, i, 0);
        if (folder.GetDisplayNameOf(pidl, SIGDN_NORMALDISPLAY, buf) != 0) return null;
        var type = Marshal.ReadInt32(buf);
        switch (type)
        {
            case 0: // STRRET_WSTR
            {
                var p = Marshal.ReadIntPtr(buf, 8);
                if (p == IntPtr.Zero) return null;
                try { return Marshal.PtrToStringUni(p); }
                finally { CoTaskMemFree(p); }
            }
            case 1: // STRRET_OFFSET — offset into the pidl itself
            {
                var off = Marshal.ReadInt32(buf, 8);
                return Marshal.PtrToStringUni(pidl + off);
            }
            case 2: // STRRET_CSTR
                return Marshal.PtrToStringAnsi(buf + 8);
            default:
                return null;
        }
    }

    private static Bitmap? FromPidl(IntPtr pidl, int sizePx)
    {
        var iid = typeof(IShellItemImageFactory).GUID;
        if (SHCreateItemFromIDList(pidl, ref iid, out var factory) != 0 || factory == null) return null;
        try
        {
            var hr = factory.GetImage(new SIZE { cx = sizePx, cy = sizePx },
                SIIGBF_ICONONLY | SIIGBF_BIGGERSIZEOK, out var hbm);
            if (hr != 0 || hbm == IntPtr.Zero) return null;
            try
            {
                using var raw = Image.FromHbitmap(hbm);
                // Shell HBITMAP icons are 32bpp with PREMULTIPLIED alpha; declaring
                // them straight ARGB darkens every semi-transparent edge pixel.
                return raw.Clone(new Rectangle(0, 0, raw.Width, raw.Height), PixelFormat.Format32bppPArgb);
            }
            finally { DeleteObject(hbm); }
        }
        finally { try { Marshal.ReleaseComObject(factory); } catch { } }
    }
}
