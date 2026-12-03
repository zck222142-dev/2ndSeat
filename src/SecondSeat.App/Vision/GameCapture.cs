using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using WinRT;

namespace SecondSeat.Vision
{
    /// <summary>One captured picture of the game: BGRA bytes, top row first.</summary>
    public sealed class CaptureFrame
    {
        public byte[] Bgra;
        public int Width, Height, Stride;
        public DateTime CapturedUtc;
    }

    /// <summary>
    /// Captures the game window with Windows' own screen capture (Windows.Graphics.Capture),
    /// at most <see cref="Fps"/> pictures a second (lower = lighter on slower PCs).
    /// Works with windowed and borderless fullscreen; true (exclusive) fullscreen may give black.
    /// </summary>
    public sealed class GameCapture : IDisposable
    {
        public event Action<CaptureFrame> FrameReady;

        /// <summary>Pictures per second to process. Changed live from the settings.</summary>
        public volatile int Fps = 30;

        private GraphicsCaptureItem _item;
        private Direct3D11CaptureFramePool _pool;
        private GraphicsCaptureSession _session;
        private IDirect3DDevice _device;
        private IntPtr _hwnd;
        private DateTime _lastFrame = DateTime.MinValue;
        private int _busy;

        public bool Running => _session != null;
        public IntPtr Window => _hwnd;

        public static bool Supported
        {
            get { try { return GraphicsCaptureSession.IsSupported(); } catch { return false; } }
        }

        public void Start(IntPtr hwnd)
        {
            Stop();
            _hwnd = hwnd;
            _device = Direct3D.CreateDevice();
            _item = CaptureItemFor(hwnd);
            _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _item.Size);
            _pool.FrameArrived += OnFrameArrived;
            _item.Closed += (_, __) => Stop();
            _session = _pool.CreateCaptureSession(_item);
            try { _session.IsCursorCaptureEnabled = false; } catch { }
            try { _session.IsBorderRequired = false; } catch { /* older Windows: yellow border shows */ }
            _session.StartCapture();
        }

        private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
        {
            using var frame = sender.TryGetNextFrame();
            if (frame == null) return;

            var now = DateTime.UtcNow;
            int fps = Math.Clamp(Fps, 1, 120);
            if ((now - _lastFrame).TotalSeconds < 1.0 / fps * 0.95) return;   // not time yet: skip
            if (Interlocked.Exchange(ref _busy, 1) == 1) return;               // still working on the last one
            _lastFrame = now;

            try
            {
                // The window was resized: rebuild the pool at the new size.
                if (frame.ContentSize.Width != _item.Size.Width || frame.ContentSize.Height != _item.Size.Height)
                    sender.Recreate(_device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, frame.ContentSize);

                using var bmp = SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface, BitmapAlphaMode.Ignore).AsTask().GetAwaiter().GetResult();
                int w = bmp.PixelWidth, h = bmp.PixelHeight;
                var buffer = new Windows.Storage.Streams.Buffer((uint)(w * h * 4 + h * 64));
                bmp.CopyToBuffer(buffer);
                // Rows can be padded: work out the real row length from what was written.
                int stride = h > 0 ? (int)(buffer.Length / (uint)h) : w * 4;
                if (stride < w * 4) stride = w * 4;
                FrameReady?.Invoke(new CaptureFrame { Bgra = buffer.ToArray(), Width = w, Height = h, Stride = stride, CapturedUtc = now });
            }
            catch (Exception ex) { Core.Log.Write("Capture frame: " + ex.Message); }
            finally { Interlocked.Exchange(ref _busy, 0); }
        }

        public void Stop()
        {
            try { _session?.Dispose(); } catch { }
            try { _pool?.Dispose(); } catch { }
            _session = null; _pool = null; _item = null;
            _hwnd = IntPtr.Zero;
        }

        public void Dispose() => Stop();

        // ------------------------------------------------------------------ Windows interop

        [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), ComVisible(true)]
        private interface IGraphicsCaptureItemInterop
        {
            IntPtr CreateForWindow([In] IntPtr window, [In] ref Guid iid);
            IntPtr CreateForMonitor([In] IntPtr monitor, [In] ref Guid iid);
        }

        private static readonly Guid GraphicsCaptureItemIid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");

        private static GraphicsCaptureItem CaptureItemFor(IntPtr hwnd)
        {
            var interop = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
            var iid = GraphicsCaptureItemIid;
            var ptr = interop.CreateForWindow(hwnd, ref iid);
            try { return GraphicsCaptureItem.FromAbi(ptr); }
            finally { Marshal.Release(ptr); }
        }

        private static class Direct3D
        {
            private const int D3D_DRIVER_TYPE_HARDWARE = 1;
            private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
            private const uint D3D11_SDK_VERSION = 7;
            private static readonly Guid IID_IDXGIDevice = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");

            [DllImport("d3d11.dll", ExactSpelling = true)]
            private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags,
                IntPtr featureLevels, uint featureLevelCount, uint sdkVersion, out IntPtr device, out int featureLevel, out IntPtr context);

            [DllImport("d3d11.dll", ExactSpelling = true)]
            private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

            public static IDirect3DDevice CreateDevice()
            {
                Marshal.ThrowExceptionForHR(D3D11CreateDevice(IntPtr.Zero, D3D_DRIVER_TYPE_HARDWARE, IntPtr.Zero,
                    D3D11_CREATE_DEVICE_BGRA_SUPPORT, IntPtr.Zero, 0, D3D11_SDK_VERSION, out var d3d, out _, out var ctx));
                try
                {
                    var iid = IID_IDXGIDevice;
                    Marshal.ThrowExceptionForHR(Marshal.QueryInterface(d3d, ref iid, out var dxgi));
                    try
                    {
                        Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out var inspectable));
                        try { return MarshalInterface<IDirect3DDevice>.FromAbi(inspectable); }
                        finally { Marshal.Release(inspectable); }
                    }
                    finally { Marshal.Release(dxgi); }
                }
                finally
                {
                    Marshal.Release(d3d);
                    if (ctx != IntPtr.Zero) Marshal.Release(ctx);
                }
            }
        }
    }
}
