using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Axon.Perception;

/// <summary>
/// Windows.Graphics.Capture (WGC) screen-capture engine: the modern, GPU-side replacement for the
/// legacy GDI <c>CopyFromScreen</c> path inside <see cref="ScreenCaptureService"/>. Captures one or
/// more monitors into raw BGRA byte buffers; <see cref="ScreenCaptureService"/> owns the JPEG encode.
///
/// <para>Pipeline (per the M5.0 component spec):
/// <list type="number">
/// <item><see cref="GraphicsCaptureSession.IsSupported"/> guard.</item>
/// <item>Per-HMONITOR <see cref="GraphicsCaptureItem"/> via <c>IGraphicsCaptureItemInterop.CreateForMonitor</c>.</item>
/// <item>A Vortice <see cref="ID3D11Device"/> wrapped as a WinRT <see cref="IDirect3DDevice"/> through
///       <c>CreateDirect3D11DeviceFromDXGIDevice</c> (d3d11.dll).</item>
/// <item><see cref="Direct3D11CaptureFramePool.CreateFreeThreaded"/> with the cursor disabled; warm-up by
///       awaiting the first <c>FrameArrived</c> (≈250 ms cap) then <see cref="Direct3D11CaptureFramePool.TryGetNextFrame"/>.</item>
/// <item>frame.Surface → <c>IDirect3DDxgiInterfaceAccess.GetInterface(ID3D11Texture2D)</c> → CopyResource to a
///       <see cref="ResourceUsage.Staging"/> texture → Map → strip the row-pitch padding → tight BGRA bytes.</item>
/// </list></para>
///
/// <para>Each <see cref="Capture"/> builds a device + pool + session, grabs one frame, and DISPOSES them
/// immediately (in a <c>finally</c>) so Windows' yellow "capture in progress" border does not linger on
/// screen. (An always-on warm pool would keep the border up indefinitely; vision is occasional, so the
/// re-spin cost is an acceptable trade for a clean screen.) A device-lost (DXGI_ERROR_DEVICE_REMOVED /
/// RESET) evicts the context and retries once. All members are <c>internal</c>; the only public surface
/// stays <see cref="ScreenCaptureService"/>.</para>
/// </summary>
[SupportedOSPlatform("windows10.0.22000.0")]
internal sealed class WgcCapture : IDisposable
{
    /// <summary>A captured monitor frame: tightly packed BGRA (row pitch stripped) + dimensions + the HMONITOR bounds.</summary>
    internal sealed record Frame(byte[] Bgra, int Width, int Height, int X, int Y);

    // ── WinRT / D3D interop declarations ────────────────────────────────────────

    // IGraphicsCaptureItemInterop — the activation-factory bridge that turns an HMONITOR/HWND into a
    // GraphicsCaptureItem. IID per the component spec.
    //
    // IMPORTANT: this is an IInspectable-derived WinRT interop interface, but the modern .NET runtime no
    // longer supports *calling methods* on ComInterfaceType.InterfaceIsIInspectable interfaces (it throws
    // "Marshalling as IInspectable is not supported"). Per the CsWinRT interop guide we declare it as
    // InterfaceIsIUnknown and explicitly prepend the three IInspectable vtable slots so the real methods
    // land at the correct offsets.
    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        // The built-in COM marshaller treats the trailing [out,retval] void** as the IntPtr return value
        // and auto-throws on a failing HRESULT. (Microsoft's CaptureHelper reference declaration.)
        IntPtr CreateForWindow([In] IntPtr window, [In] ref Guid iid);
        IntPtr CreateForMonitor([In] IntPtr monitor, [In] ref Guid iid);
    }

    // IDirect3DDxgiInterfaceAccess — lets us pull the underlying ID3D11Texture2D out of a WinRT surface.
    [ComImport]
    [Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        IntPtr GetInterface([In] ref Guid iid);
    }

    [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice", SetLastError = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    // EnumDisplayMonitors + GetMonitorInfo: gives us each HMONITOR and its physical-pixel bounds, in the
    // same coordinate space GDI's Screen.Bounds uses (so labels/PixelRect stay consistent with the fallback).
    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEXW info);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEXW
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    // ── Per-monitor cached capture context (warm pool) ──────────────────────────

    private sealed class MonitorContext : IDisposable
    {
        public required ID3D11Device Device;
        public required IDirect3DDevice WinRtDevice;
        public required Direct3D11CaptureFramePool Pool;
        public required GraphicsCaptureSession Session;
        public required SizeInt32 Size;
        public bool WarmedUp;

        public void Dispose()
        {
            try { Session?.Dispose(); } catch { /* best effort */ }
            try { Pool?.Dispose(); } catch { /* best effort */ }
            // WinRtDevice and Device share the same native device; dispose the Vortice wrapper last.
            try { Device?.Dispose(); } catch { /* best effort */ }
        }
    }

    private readonly Dictionary<IntPtr, MonitorContext> _contexts = new();
    private readonly object _lock = new();

    /// <summary>True when this machine/session can run WGC at all (Win10 1903+, a GPU present, etc.).</summary>
    internal static bool IsSupported()
    {
        try { return GraphicsCaptureSession.IsSupported(); }
        catch { return false; }
    }

    // ── Monitor enumeration ─────────────────────────────────────────────────────

    /// <summary>A discovered monitor: its HMONITOR, physical bounds, device name, and whether the cursor sits on it.</summary>
    internal readonly record struct MonitorInfo(IntPtr Handle, int X, int Y, int Width, int Height, string DeviceName, bool HasCursor);

    /// <summary>
    /// Enumerates connected monitors with the cursor's monitor first — matching
    /// <see cref="ScreenCaptureService.CaptureAll"/>'s ordering contract.
    /// </summary>
    internal static List<MonitorInfo> EnumerateMonitors(POINTLike cursor)
    {
        var list = new List<MonitorInfo>();
        var cursorMonitor = MonitorFromPoint(new POINT { X = cursor.X, Y = cursor.Y }, MONITOR_DEFAULTTONEAREST);

        bool Callback(IntPtr hMon, IntPtr hdc, ref RECT rect, IntPtr data)
        {
            var info = new MONITORINFOEXW { cbSize = Marshal.SizeOf<MONITORINFOEXW>() };
            string device = string.Empty;
            int x = rect.Left, y = rect.Top, w = rect.Right - rect.Left, h = rect.Bottom - rect.Top;
            if (GetMonitorInfoW(hMon, ref info))
            {
                device = info.szDevice ?? string.Empty;
                x = info.rcMonitor.Left;
                y = info.rcMonitor.Top;
                w = info.rcMonitor.Right - info.rcMonitor.Left;
                h = info.rcMonitor.Bottom - info.rcMonitor.Top;
            }
            list.Add(new MonitorInfo(hMon, x, y, w, h, device, hMon == cursorMonitor));
            return true;
        }

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, Callback, IntPtr.Zero);

        // Cursor's monitor first (stable for the rest).
        return list.OrderByDescending(m => m.HasCursor).ToList();
    }

    /// <summary>A POCO for cursor coords so callers don't have to reach into the private POINT layout.</summary>
    internal readonly record struct POINTLike(int X, int Y);

    // ── Capture ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Captures the given monitor into a tightly packed BGRA frame, recreating the cached context once on
    /// device-lost. Throws on any unrecoverable WGC failure so <see cref="ScreenCaptureService"/> can fall
    /// back to GDI.
    /// </summary>
    internal Frame Capture(MonitorInfo monitor)
    {
        try
        {
            try
            {
                return CaptureOnce(monitor);
            }
            catch (Exception) when (IsDeviceLost(monitor.Handle))
            {
                // Device-lost: drop the cached context and retry exactly once with a fresh device/pool.
                EvictContext(monitor.Handle);
                return CaptureOnce(monitor);
            }
        }
        finally
        {
            // Tear the session/pool/device DOWN right after grabbing the frame. A still-running
            // GraphicsCaptureSession keeps Windows' yellow "capture in progress" border on screen
            // indefinitely; capturing on demand and disposing immediately makes the border disappear once
            // the frame is in hand. (Vision is occasional/user-initiated, so the re-spin cost is fine.)
            EvictContext(monitor.Handle);
        }
    }

    private Frame CaptureOnce(MonitorInfo monitor)
    {
        MonitorContext ctx = GetOrCreateContext(monitor);

        // Warm-up: the first frame after StartCapture can be empty; wait (≤250 ms) for FrameArrived once.
        if (!ctx.WarmedUp)
        {
            WaitForFirstFrame(ctx);
            ctx.WarmedUp = true;
        }

        // Try to pull a frame; a freshly warmed pool may still need one more arrival.
        Direct3D11CaptureFrame? frame = ctx.Pool.TryGetNextFrame();
        if (frame == null)
        {
            WaitForFirstFrame(ctx);
            frame = ctx.Pool.TryGetNextFrame();
        }
        if (frame == null)
            throw new InvalidOperationException($"WGC produced no frame for monitor '{monitor.DeviceName}'.");

        using (frame)
        {
            // Disambiguate As<> between WinRT.CastExtensions and SharpGen.Runtime.MemoryHelpers (both in scope).
            var access = WinRT.CastExtensions.As<IDirect3DDxgiInterfaceAccess>(frame.Surface);
            var iidTex = typeof(ID3D11Texture2D).GUID;
            IntPtr texPtr = access.GetInterface(ref iidTex);
            using var srcTex = new ID3D11Texture2D(texPtr);

            Texture2DDescription srcDesc = srcTex.Description;
            int width = (int)srcDesc.Width;
            int height = (int)srcDesc.Height;

            var stagingDesc = new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None,
            };

            ID3D11DeviceContext context = ctx.Device.ImmediateContext;
            using var staging = ctx.Device.CreateTexture2D(stagingDesc);
            context.CopyResource(staging, srcTex);

            MappedSubresource box = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                byte[] bgra = StripRowPitch(box.DataPointer, (int)box.RowPitch, width, height);
                return new Frame(bgra, width, height, monitor.X, monitor.Y);
            }
            finally
            {
                context.Unmap(staging, 0);
            }
        }
    }

    /// <summary>Copies the mapped texture into a tight BGRA buffer (4 bytes/px), discarding the GPU row padding.</summary>
    private static byte[] StripRowPitch(IntPtr src, int rowPitch, int width, int height)
    {
        int tightStride = width * 4;
        var dst = new byte[tightStride * height];
        for (int row = 0; row < height; row++)
        {
            IntPtr srcRow = src + row * rowPitch;
            Marshal.Copy(srcRow, dst, row * tightStride, tightStride);
        }
        return dst;
    }

    private static void WaitForFirstFrame(MonitorContext ctx)
    {
        using var arrived = new ManualResetEventSlim(false);
        TypedEventHandler<Direct3D11CaptureFramePool, object> handler = (_, _) => arrived.Set();
        ctx.Pool.FrameArrived += handler;
        try
        {
            arrived.Wait(250);
        }
        finally
        {
            ctx.Pool.FrameArrived -= handler;
        }
    }

    // ── Context lifecycle (warm pool cache) ─────────────────────────────────────

    private MonitorContext GetOrCreateContext(MonitorInfo monitor)
    {
        lock (_lock)
        {
            if (_contexts.TryGetValue(monitor.Handle, out var existing))
            {
                // If the monitor changed resolution, rebuild so the pool size stays correct.
                if (existing.Size.Width == monitor.Width && existing.Size.Height == monitor.Height)
                    return existing;
                existing.Dispose();
                _contexts.Remove(monitor.Handle);
            }

            var ctx = CreateContext(monitor);
            _contexts[monitor.Handle] = ctx;
            return ctx;
        }
    }

    private static MonitorContext CreateContext(MonitorInfo monitor)
    {
        // 1) Vortice D3D11 device (BGRA support is required for WGC's B8G8R8A8 frame format).
        var featureLevels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 };
        Result hr = D3D11.D3D11CreateDevice(
            null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, featureLevels,
            out ID3D11Device? device, out FeatureLevel _);
        if (hr.Failure || device is null)
        {
            // Fall back to WARP (software) so headless/no-GPU sessions can still build a device; if even
            // that fails, throw so the service drops to GDI.
            hr = D3D11.D3D11CreateDevice(
                null, DriverType.Warp, DeviceCreationFlags.BgraSupport, featureLevels,
                out device, out FeatureLevel _);
            if (hr.Failure || device is null)
                throw new InvalidOperationException($"D3D11CreateDevice failed (0x{hr.Code:X}).");
        }

        // Both creation branches above guarantee a non-null device past this point.
        ID3D11Device d3dDevice = device!;

        IDirect3DDevice winrtDevice;
        try
        {
            using IDXGIDevice dxgiDevice = d3dDevice.QueryInterface<IDXGIDevice>();
            int createHr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out IntPtr inspectable);
            if (createHr != 0 || inspectable == IntPtr.Zero)
                throw new InvalidOperationException($"CreateDirect3D11DeviceFromDXGIDevice failed (0x{createHr:X}).");
            try
            {
                // MarshalInterface (IObjectReference-backed) rather than MarshalInspectable — the latter
                // throws "Marshalling as IInspectable is not supported" on the modern .NET runtime.
                winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
            }
            finally
            {
                Marshal.Release(inspectable);
            }
        }
        catch
        {
            d3dDevice.Dispose();
            throw;
        }

        // 2) GraphicsCaptureItem for this HMONITOR via the interop activation factory.
        GraphicsCaptureItem item = CreateItemForMonitor(monitor.Handle);
        SizeInt32 size = item.Size;

        // 3) Free-threaded frame pool + session, cursor disabled.
        var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 1, size);
        var session = pool.CreateCaptureSession(item);
        try { session.IsCursorCaptureEnabled = false; } catch { /* older builds may not expose it */ }
        // Suppress the yellow capture border where the OS permits it (best-effort; some builds/policies
        // require it and ignore this). Disposing the session right after capture is the reliable backstop.
        try { session.IsBorderRequired = false; } catch { /* not available / not permitted */ }
        session.StartCapture();

        return new MonitorContext
        {
            Device = d3dDevice,
            WinRtDevice = winrtDevice,
            Pool = pool,
            Session = session,
            Size = size,
            WarmedUp = false,
        };
    }

    // IID of the IGraphicsCaptureItem default interface — what CreateForMonitor must be asked to return.
    // Hardcoded (rather than GuidGenerator.CreateIID(typeof(GraphicsCaptureItem)), which throws a
    // FormatException for this runtime-class type on the projection in use).
    private static readonly Guid IID_IGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");

    private static GraphicsCaptureItem CreateItemForMonitor(IntPtr hMonitor)
    {
        // Get the activation factory for GraphicsCaptureItem, then QI for the interop interface.
        var factory = WinRT.ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
        var interop = factory.AsInterface<IGraphicsCaptureItemInterop>();
        var iid = IID_IGraphicsCaptureItem;
        IntPtr itemPtr = interop.CreateForMonitor(hMonitor, ref iid);
        if (itemPtr == IntPtr.Zero)
            throw new InvalidOperationException("IGraphicsCaptureItemInterop.CreateForMonitor returned a null item.");
        try
        {
            // Use the projected type's ABI marshaler (IObjectReference-backed) rather than
            // MarshalInspectable.FromAbi, which is unsupported on the modern .NET runtime.
            return ABI.Windows.Graphics.Capture.GraphicsCaptureItem.FromAbi(itemPtr);
        }
        finally
        {
            Marshal.Release(itemPtr);
        }
    }

    private bool IsDeviceLost(IntPtr handle)
    {
        lock (_lock)
        {
            if (!_contexts.TryGetValue(handle, out var ctx))
                return false;
            try
            {
                Result reason = ctx.Device.DeviceRemovedReason;
                return reason.Failure;
            }
            catch
            {
                return true;
            }
        }
    }

    private void EvictContext(IntPtr handle)
    {
        lock (_lock)
        {
            if (_contexts.TryGetValue(handle, out var ctx))
            {
                ctx.Dispose();
                _contexts.Remove(handle);
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var ctx in _contexts.Values)
                ctx.Dispose();
            _contexts.Clear();
        }
    }
}
