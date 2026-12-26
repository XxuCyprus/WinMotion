using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace WinMotion;

/// <summary>
/// DXGI Desktop Duplication frame source: one background thread owns a D3D11 device,
/// an output duplication, a GPU copy of the latest desktop frame and a CPU-readable
/// staging texture. Callers copy just the rectangle they need into staging and Map it
/// (a few milliseconds), instead of BitBlt + CAPTUREBLT reading the whole screen back
/// and stalling the compositor for hundreds of milliseconds.
///
/// Multi-adapter machines are probed adapter by adapter; an output whose duplication
/// cannot be created is skipped. On DXGI_ERROR_ACCESS_LOST / device loss the whole
/// device + duplication is rebuilt. When no duplication is available (or the requested
/// rectangle leaves the duplicated output) <see cref="TryCapture"/> returns null and the
/// caller falls back to BitBlt.
/// </summary>
internal static class DesktopFrameSource
{
    private static readonly Guid IidFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IidOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
    private static readonly Guid IidTexture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    private const int DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    private const int D3D11_USAGE_DEFAULT = 0;
    private const int D3D11_USAGE_STAGING = 3;
    private const uint D3D11_CPU_ACCESS_READ = 0x20000;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const int D3D_DRIVER_TYPE_UNKNOWN = 0;
    private const uint D3D11_SDK_VERSION = 7;
    private const int D3D11_MAP_READ = 1;
    private const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);
    private const int DXGI_ERROR_ACCESS_LOST = unchecked((int)0x887A0026);
    private const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
    private const int DXGI_ERROR_DEVICE_RESET = unchecked((int)0x887A0007);
    private const int DXGI_ERROR_SESSION_DISCONNECTED = unchecked((int)0x887A0028);

    private readonly struct AdapterOutput
    {
        public readonly IntPtr Device, Context, Duplication;
        public readonly int Width, Height, Rotation;
        public readonly NativeMethods.RECT OutputRect;
        public AdapterOutput(IntPtr device, IntPtr context, IntPtr duplication,
            int width, int height, int rotation, NativeMethods.RECT rect)
        {
            Device = device; Context = context; Duplication = duplication;
            Width = width; Height = height; Rotation = rotation; OutputRect = rect;
        }
    }

    private static readonly object GpuGate = new();
    private static int _started;
    private static volatile bool _available;
    private static bool _haveFrame;
    private static IntPtr _device, _context, _duplication, _latest, _staging;
    private static int _frameW, _frameH;
    private static NativeMethods.RECT _outputRect;

    /// <summary>Starts the single background capture thread once. Safe from any thread.</summary>
    public static void EnsureStarted()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        try
        {
            var t = new Thread(Loop)
            {
                IsBackground = true,
                Name = "WinMotion-DesktopDup",
            };
            t.Start();
        }
        catch (Exception ex)
        {
            Log.Debug($"dxgi thread start failed: {ex.Message}");
        }
    }

    public static bool IsAvailable => _available;

    private static void Loop()
    {
        while (true)
        {
            AdapterOutput? opened = null;
            IntPtr latest = IntPtr.Zero, staging = IntPtr.Zero;
            try
            {
                opened = OpenFirst();
                if (opened.HasValue)
                {
                    var o = opened.Value;
                    latest = CreateTexture(o.Device, o.Width, o.Height, D3D11_USAGE_DEFAULT, 0);
                    staging = CreateTexture(o.Device, o.Width, o.Height, D3D11_USAGE_STAGING, D3D11_CPU_ACCESS_READ);
                    if (latest != IntPtr.Zero && staging != IntPtr.Zero)
                    {
                        lock (GpuGate)
                        {
                            _device = o.Device;
                            _context = o.Context;
                            _duplication = o.Duplication;
                            _latest = latest;
                            _staging = staging;
                            _frameW = o.Width;
                            _frameH = o.Height;
                            _outputRect = o.OutputRect;
                            _haveFrame = false;
                        }
                        Log.Info($"dxgi capture ready output=({o.OutputRect.Left},{o.OutputRect.Top} "
                                 + $"{o.Width}x{o.Height}) rot={o.Rotation}");
                        RunCaptureLoop(o);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug($"dxgi capture loop error: {ex.Message}");
            }
            finally
            {
                _available = false;
                lock (GpuGate)
                {
                    _haveFrame = false;
                    _device = _context = _duplication = _latest = _staging = IntPtr.Zero;
                }
                if (staging != IntPtr.Zero) Marshal.Release(staging);
                if (latest != IntPtr.Zero) Marshal.Release(latest);
                if (opened.HasValue)
                {
                    var o = opened.Value;
                    if (o.Duplication != IntPtr.Zero) Marshal.Release(o.Duplication);
                    if (o.Context != IntPtr.Zero) Marshal.Release(o.Context);
                    if (o.Device != IntPtr.Zero) Marshal.Release(o.Device);
                }
            }
            Thread.Sleep(800);
        }
    }

    private static void RunCaptureLoop(AdapterOutput o)
    {
        var acquire = Vtbl<DAcquireNextFrame>(o.Duplication, 8);
        var release = Vtbl<DReleaseFrame>(o.Duplication, 14);
        var copy = Vtbl<DCopyResource>(o.Context, 47);
        while (true)
        {
            var hr = acquire(o.Duplication, 1000, out _, out var resource);
            if (hr == 0 && resource != IntPtr.Zero)
            {
                var texture = IntPtr.Zero;
                try
                {
                    var iid = IidTexture2D;
                    if (Marshal.QueryInterface(resource, in iid, out texture) == 0 && texture != IntPtr.Zero)
                    {
                        lock (GpuGate)
                        {
                            if (_latest != IntPtr.Zero && _context != IntPtr.Zero)
                            {
                                copy(_context, _latest, texture);
                                _haveFrame = true;
                                _available = true;
                            }
                        }
                    }
                }
                finally
                {
                    if (texture != IntPtr.Zero) Marshal.Release(texture);
                    Marshal.Release(resource);
                    _ = release(o.Duplication);
                }
                continue;
            }
            if (hr == DXGI_ERROR_WAIT_TIMEOUT) continue;
            if (hr is DXGI_ERROR_ACCESS_LOST or DXGI_ERROR_DEVICE_REMOVED
                or DXGI_ERROR_DEVICE_RESET or DXGI_ERROR_SESSION_DISCONNECTED)
            {
                Log.Info($"dxgi lost hr=0x{hr:X8} — rebuilding");
                return;
            }
            Log.Debug($"dxgi acquire unexpected hr=0x{hr:X8} — rebuilding");
            return;
        }
    }

    /// <summary>Copies screen rectangle (x,y,w,h) from the latest duplicated frame into a
    /// fresh 32bpp RGB bitmap. Returns null when duplication is not ready or the region
    /// is outside the duplicated output; caller falls back to BitBlt.</summary>
    public static Bitmap? TryCapture(int x, int y, int w, int h)
    {
        if (w <= 0 || h <= 0) return null;
        if (!_available) return null;
        lock (GpuGate)
        {
            if (!_haveFrame || _latest == IntPtr.Zero || _staging == IntPtr.Zero || _context == IntPtr.Zero)
                return null;
            var r = _outputRect;
            if (x < r.Left || y < r.Top || x + w > r.Right || y + h > r.Bottom) return null;
            // Output coordinates and the desktop surface must share one pixel space; if
            // they do not (DPI-virtualised caller), fall back to BitBlt rather than crop
            // the wrong pixels.
            if (r.Right - r.Left != _frameW || r.Bottom - r.Top != _frameH) return null;
            var sx = x - r.Left;
            var sy = y - r.Top;
            if (sx < 0 || sy < 0 || sx + w > _frameW || sy + h > _frameH) return null;

            var box = new D3D11_BOX
            {
                left = (uint)sx, top = (uint)sy, front = 0,
                right = (uint)(sx + w), bottom = (uint)(sy + h), back = 1,
            };
            Vtbl<DCopySubresourceRegion>(_context, 46).Invoke(
                _context, _staging, 0, 0, 0, 0, _latest, 0, ref box);
            var map = Vtbl<DMap>(_context, 14);
            var hr = map(_context, _staging, 0, D3D11_MAP_READ, 0, out var mapped);
            if (hr != 0 || mapped.pData == IntPtr.Zero) return null;
            try
            {
                var bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
                var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                try
                {
                    var rowBytes = w * 4;
                    if (data.Stride == rowBytes && mapped.RowPitch == (uint)rowBytes)
                    {
                        MoveMemory(data.Scan0, mapped.pData, (UIntPtr)(long)(rowBytes * h));
                    }
                    else
                    {
                        for (var i = 0; i < h; i++)
                        {
                            MoveMemory(IntPtr.Add(data.Scan0, i * data.Stride),
                                IntPtr.Add(mapped.pData, (int)(i * mapped.RowPitch)), (UIntPtr)(long)rowBytes);
                        }
                    }
                }
                finally { bmp.UnlockBits(data); }
                return bmp;
            }
            finally
            {
                Vtbl<DUnmap>(_context, 15).Invoke(_context, _staging, 0);
            }
        }
    }

    private static AdapterOutput? OpenFirst()
    {
        var iid = IidFactory1;
        if (CreateDXGIFactory1(ref iid, out var factory) != 0 || factory == IntPtr.Zero) return null;
        try
        {
            var enumAdapters = Vtbl<DEnumAdapters1>(factory, 12);
            for (uint ai = 0; ai < 16; ai++)
            {
                if (enumAdapters(factory, ai, out var adapter) != 0 || adapter == IntPtr.Zero) break;
                try
                {
                    var hr = D3D11CreateDevice(adapter, D3D_DRIVER_TYPE_UNKNOWN, IntPtr.Zero,
                        D3D11_CREATE_DEVICE_BGRA_SUPPORT, IntPtr.Zero, 0, D3D11_SDK_VERSION,
                        out var device, out _, out var context);
                    if (hr != 0 || device == IntPtr.Zero || context == IntPtr.Zero)
                    {
                        if (device != IntPtr.Zero) Marshal.Release(device);
                        if (context != IntPtr.Zero) Marshal.Release(context);
                        continue;
                    }
                    var enumOutputs = Vtbl<DEnumOutputs>(adapter, 7);
                    for (uint oi = 0; oi < 16; oi++)
                    {
                        if (enumOutputs(adapter, oi, out var output) != 0 || output == IntPtr.Zero) break;
                        IntPtr out1 = IntPtr.Zero, dup = IntPtr.Zero;
                        try
                        {
                            var descFn = Vtbl<DOutputGetDesc>(output, 7);
                            if (descFn(output, out var odesc) != 0 || odesc.AttachedToDesktop == 0) continue;
                            var iidOut1 = IidOutput1;
                            if (Marshal.QueryInterface(output, in iidOut1, out out1) != 0 || out1 == IntPtr.Zero) continue;
                            var dupFn = Vtbl<DDuplicateOutput>(out1, 22);
                            if (dupFn(out1, device, out dup) != 0 || dup == IntPtr.Zero) continue;
                            var getDesc = Vtbl<DDupGetDesc>(dup, 7);
                            getDesc(dup, out var dd);
                            // Only upright, non-rotated outputs use the desktop rect directly.
                            if (dd.Rotation is not (0 or 1))
                            {
                                Marshal.Release(dup);
                                dup = IntPtr.Zero;
                                continue;
                            }
                            var w = (int)dd.ModeDesc.Width;
                            var h = (int)dd.ModeDesc.Height;
                            if (w <= 0 || h <= 0)
                            {
                                Marshal.Release(dup);
                                dup = IntPtr.Zero;
                                continue;
                            }
                            Log.Debug($"dxgi duplicated adapter={ai} output={oi} {w}x{h} at "
                                      + $"({odesc.DesktopCoordinates.Left},{odesc.DesktopCoordinates.Top})");
                            return new AdapterOutput(device, context, dup, w, h, dd.Rotation,
                                odesc.DesktopCoordinates);
                        }
                        finally
                        {
                            if (out1 != IntPtr.Zero) Marshal.Release(out1);
                            if (output != IntPtr.Zero) Marshal.Release(output);
                        }
                    }
                    Marshal.Release(context);
                    Marshal.Release(device);
                }
                finally { Marshal.Release(adapter); }
            }
        }
        finally { Marshal.Release(factory); }
        return null;
    }

    private static IntPtr CreateTexture(IntPtr device, int w, int h, int usage, uint cpuAccess)
    {
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)w,
            Height = (uint)h,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleCount = 1,
            SampleQuality = 0,
            Usage = usage,
            BindFlags = 0,
            CPUAccessFlags = cpuAccess,
            MiscFlags = 0,
        };
        var hr = Vtbl<DCreateTexture2D>(device, 5).Invoke(device, ref desc, IntPtr.Zero, out var tex);
        return hr == 0 ? tex : IntPtr.Zero;
    }

    private static T Vtbl<T>(IntPtr com, int slot) where T : Delegate
    {
        var vtbl = Marshal.ReadIntPtr(com);
        var fn = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fn);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_RATIONAL { public uint Numerator, Denominator; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_MODE_DESC
    {
        public uint Width, Height;
        public DXGI_RATIONAL RefreshRate;
        public int Format, ScanlineOrdering, Scaling;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_OUTPUT_DESC
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        public NativeMethods.RECT DesktopCoordinates;
        public int AttachedToDesktop, Rotation;
        public IntPtr Monitor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_OUTDUPL_DESC
    {
        public DXGI_MODE_DESC ModeDesc;
        public int Rotation;
        public int DesktopImageInSystemMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_OUTDUPL_POINTER_POSITION
    {
        public NativeMethods.POINT Position;
        public int Visible;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_OUTDUPL_FRAME_INFO
    {
        public long LastPresentTime;
        public long LastMouseUpdateTime;
        public uint AccumulatedFrames;
        public int RectsCoalesced;
        public int ProtectedContentMaskedOut;
        public DXGI_OUTDUPL_POINTER_POSITION PointerPosition;
        public uint TotalMetadataBufferSize;
        public uint PointerShapeBufferSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_TEXTURE2D_DESC
    {
        public uint Width, Height, MipLevels, ArraySize;
        public int Format;
        public uint SampleCount, SampleQuality;
        public int Usage;
        public uint BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_MAPPED_SUBRESOURCE
    {
        public IntPtr pData;
        public uint RowPitch, DepthPitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_BOX
    {
        public uint left, top, front, right, bottom, back;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DEnumAdapters1(IntPtr self, uint index, out IntPtr adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DEnumOutputs(IntPtr self, uint index, out IntPtr output);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DOutputGetDesc(IntPtr self, out DXGI_OUTPUT_DESC desc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DDuplicateOutput(IntPtr self, IntPtr device, out IntPtr duplication);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void DDupGetDesc(IntPtr self, out DXGI_OUTDUPL_DESC desc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DAcquireNextFrame(IntPtr self, uint timeoutMs,
        out DXGI_OUTDUPL_FRAME_INFO info, out IntPtr resource);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DReleaseFrame(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DCreateTexture2D(IntPtr self, ref D3D11_TEXTURE2D_DESC desc,
        IntPtr initialData, out IntPtr texture);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void DCopyResource(IntPtr self, IntPtr dst, IntPtr src);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void DCopySubresourceRegion(IntPtr self, IntPtr dst, uint dstSubresource,
        uint dstX, uint dstY, uint dstZ, IntPtr src, uint srcSubresource, ref D3D11_BOX srcBox);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DMap(IntPtr self, IntPtr resource, uint subresource,
        int mapType, uint mapFlags, out D3D11_MAPPED_SUBRESOURCE mapped);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void DUnmap(IntPtr self, IntPtr resource, uint subresource);

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software,
        uint flags, IntPtr featureLevels, uint featureLevelsCount, uint sdkVersion,
        out IntPtr device, out int featureLevel, out IntPtr context);

    [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")]
    private static extern void MoveMemory(IntPtr dest, IntPtr src, UIntPtr count);
}
