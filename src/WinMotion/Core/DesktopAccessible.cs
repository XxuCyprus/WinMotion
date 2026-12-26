using System.Drawing;
using System.Runtime.InteropServices;

namespace WinMotion;

/// <summary>
/// Desktop item hit-test through MSAA (oleacc): accHitTest → accLocation → accName on
/// the desktop ListView's client accessible object. Everything goes through COM proxies;
/// unlike the native ListView-message path it opens NO handle into explorer.exe and
/// writes NO memory in another process — the same primitive shellcode injection uses,
/// which security software may block or flag. The LVM path stays as the fallback and
/// <c>--desktop-dump</c> prints both.
/// </summary>
internal static class DesktopAccessible
{
    private const uint OBJID_CLIENT = 0xFFFFFFFC;

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct VARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public int intVal;
        [FieldOffset(8)] public IntPtr ptrVal;
    }

    private const ushort VT_I4 = 3;
    private const ushort VT_DISPATCH = 9;

    /// <summary>IAccessible is a dual interface: the vtable starts with IDispatch's seven
    /// entries (IUnknown ×3 + GetTypeInfoCount, GetTypeInfo, GetIDsOfNames, Invoke), then
    /// the 21 IAccessible methods in IDL order. Every slot must be declared in order.</summary>
    [ComImport, Guid("618736E0-3C3D-11CF-810C-00AA00389B71"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAccessible
    {
        // ---- IDispatch ----
        [PreserveSig] int GetTypeInfoCount(out uint pctinfo);
        [PreserveSig] int GetTypeInfo(uint iTInfo, uint lcid, out IntPtr ppTInfo);
        [PreserveSig] int GetIDsOfNames(ref Guid riid, IntPtr rgszNames, uint cNames, uint lcid, IntPtr rgDispId);
        [PreserveSig] int Invoke(int dispIdMember, ref Guid riid, uint lcid, ushort wFlags,
            IntPtr pDispParams, IntPtr pVarResult, IntPtr pExcepInfo, IntPtr puArgErr);
        // ---- IAccessible ----
        [PreserveSig] int get_accParent(out IntPtr ppdispParent);
        [PreserveSig] int get_accChildCount(out int pcountChildren);
        [PreserveSig] int get_accChild(VARIANT varChild, out IntPtr ppdispChild);
        [PreserveSig] int get_accName(VARIANT varChild, [MarshalAs(UnmanagedType.BStr)] out string? pszName);
        [PreserveSig] int get_accValue(VARIANT varChild, [MarshalAs(UnmanagedType.BStr)] out string? pszValue);
        [PreserveSig] int get_accDescription(VARIANT varChild, [MarshalAs(UnmanagedType.BStr)] out string? pszDescription);
        [PreserveSig] int get_accRole(VARIANT varChild, out VARIANT pvarRole);
        [PreserveSig] int get_accState(VARIANT varChild, out VARIANT pvarState);
        [PreserveSig] int get_accHelp(VARIANT varChild, [MarshalAs(UnmanagedType.BStr)] out string? pszHelp);
        [PreserveSig] int get_accHelpTopic([MarshalAs(UnmanagedType.BStr)] out string? pszHelpFile,
            VARIANT varChild, out int pidTopic);
        [PreserveSig] int get_accKeyboardShortcut(VARIANT varChild, [MarshalAs(UnmanagedType.BStr)] out string? pszKeyboardShortcut);
        [PreserveSig] int get_accFocus(out VARIANT pvarChild);
        [PreserveSig] int get_accSelection(out VARIANT pvarChildren);
        [PreserveSig] int get_accDefaultAction(VARIANT varChild, [MarshalAs(UnmanagedType.BStr)] out string? pszDefaultAction);
        [PreserveSig] int accSelect(int flagsSelect, VARIANT varChild);
        [PreserveSig] int accLocation(out int pxLeft, out int pyTop, out int pcxWidth, out int pcyHeight, VARIANT varChild);
        [PreserveSig] int accNavigate(int navDir, VARIANT varStart, out VARIANT pvarEndUpAt);
        [PreserveSig] int accHitTest(int xLeft, int yTop, out VARIANT pvarChild);
        [PreserveSig] int accDoDefaultAction(VARIANT varChild);
        [PreserveSig] int put_accName(VARIANT varChild, [MarshalAs(UnmanagedType.BStr)] string szName);
        [PreserveSig] int put_accValue(VARIANT varChild, [MarshalAs(UnmanagedType.BStr)] string szValue);
    }

    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromWindow(IntPtr hwnd, uint dwId, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IAccessible? ppvObject);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    /// <summary>Enumerates the desktop ListView's items through MSAA child IDs (COM
    /// proxies only — no cross-process memory). This is the cache source that replaces
    /// the UIA ListItem walk (which returns 0 items on this shell build while the list
    /// really holds ~77 items).</summary>
    public static bool EnumerateItems(IntPtr listView, out List<(string Name, DRect Rect)> items, out string reason)
    {
        items = new List<(string, DRect)>();
        reason = string.Empty;
        if (listView == IntPtr.Zero || !NativeMethods.IsWindow(listView))
        {
            reason = "no-listview";
            return false;
        }
        var coHr = CoInitializeEx(IntPtr.Zero, 0);
        try
        {
            var iid = typeof(IAccessible).GUID;
            var hr = AccessibleObjectFromWindow(listView, OBJID_CLIENT, ref iid, out var acc);
            if (hr != 0 || acc == null)
            {
                reason = $"accessible-hr0x{hr:X8}";
                return false;
            }
            try
            {
                hr = acc.get_accChildCount(out var count);
                if (hr != 0)
                {
                    reason = $"childcount-hr0x{hr:X8}";
                    return false;
                }
                if (count <= 0)
                {
                    reason = "childcount-0";
                    return false;
                }
                var limit = Math.Min(count, 512);
                for (var i = 1; i <= limit; i++)
                {
                    var v = new VARIANT { vt = VT_I4, intVal = i };
                    try
                    {
                        if (acc.accLocation(out var left, out var top, out var w, out var h, v) != 0) continue;
                        if (w < 8 || h < 8) continue;
                        string? nm = null;
                        try { if (acc.get_accName(v, out nm) != 0) nm = null; } catch { nm = null; }
                        items.Add((nm ?? string.Empty, new DRect(left, top, w, h)));
                    }
                    catch { /* one bad child must not kill the enumeration */ }
                }
                reason = "ok";
                return items.Count > 0;
            }
            finally
            {
                try { Marshal.ReleaseComObject(acc); } catch { }
            }
        }
        catch (Exception ex)
        {
            reason = $"exception:{ex.GetType().Name}";
            return false;
        }
        finally
        {
            if (coHr == 0 || coHr == 1) { try { CoUninitialize(); } catch { } }
        }
    }

    public static bool TryGetItemAt(IntPtr listView, DPoint pt, out DRect rect, out string name, out string reason)
    {
        rect = default;
        name = string.Empty;
        reason = string.Empty;
        if (listView == IntPtr.Zero || !NativeMethods.IsWindow(listView))
        {
            reason = "no-listview";
            return false;
        }
        var coHr = CoInitializeEx(IntPtr.Zero, 0 /* COINIT_MULTITHREADED */);
        try
        {
            var iid = typeof(IAccessible).GUID;
            var hr = AccessibleObjectFromWindow(listView, OBJID_CLIENT, ref iid, out var acc);
            if (hr != 0 || acc == null)
            {
                reason = $"accessible-hr0x{hr:X8}";
                return false;
            }
            try
            {
                var x = (int)Math.Round(pt.X);
                var y = (int)Math.Round(pt.Y);
                hr = acc.accHitTest(x, y, out var child);
                // The VARIANT returned by accHitTest owns a reference on its dispatch
                // interface; GetObjectForIUnknown wraps it without consuming it, so it
                // must be released explicitly or every probe leaks one COM reference.
                if (hr == 0 && child.vt == VT_DISPATCH && child.ptrVal != IntPtr.Zero)
                {
                    try { Marshal.Release(child.ptrVal); } catch { }
                }
                if (hr != 0)
                {
                    reason = $"hittest-hr0x{hr:X8}";
                    return false;
                }
                int childId;
                var self = child.vt == VT_DISPATCH && child.ptrVal != IntPtr.Zero;
                if (self)
                {
                    childId = 0; // CHILDID_SELF on the returned object
                }
                else if (child.vt == VT_I4)
                {
                    childId = child.intVal;
                    if (childId == 0)
                    {
                        reason = "hittest-self";
                        return false;
                    }
                }
                else
                {
                    reason = $"hittest-vt{child.vt}";
                    return false;
                }

                var v = new VARIANT { vt = VT_I4, intVal = childId };
                IAccessible? childAcc = null;
                IAccessible target = acc;
                if (self)
                {
                    try { childAcc = Marshal.GetObjectForIUnknown(child.ptrVal) as IAccessible; } catch { childAcc = null; }
                    if (childAcc == null)
                    {
                        reason = "child-object-not-accessible";
                        return false;
                    }
                    target = childAcc;
                }
                try
                {
                    hr = target.accLocation(out var left, out var top, out var w, out var h, v);
                    if (hr != 0 || w < 8 || h < 8)
                    {
                        reason = $"location-hr0x{hr:X8}";
                        return false;
                    }
                    if (x < left || x > left + w || y < top || y > top + h)
                    {
                        reason = "outside-item";
                        return false;
                    }
                    hr = target.get_accName(v, out var nm);
                    name = hr == 0 ? (nm ?? string.Empty) : string.Empty;
                    rect = new DRect(left, top, w, h);
                    reason = name.Length > 0 ? "ok" : "nameless";
                    return true;
                }
                finally
                {
                    if (childAcc != null) { try { Marshal.ReleaseComObject(childAcc); } catch { } }
                }
            }
            finally
            {
                try { Marshal.ReleaseComObject(acc); } catch { }
            }
        }
        catch (Exception ex)
        {
            reason = $"exception:{ex.GetType().Name}";
            return false;
        }
        finally
        {
            if (coHr == 0 || coHr == 1) { try { CoUninitialize(); } catch { } }
        }
    }
}
