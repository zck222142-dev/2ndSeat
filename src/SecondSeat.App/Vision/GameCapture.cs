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
        public bool WholeScreen { get; private set; }

        /// <summary>Size of the last picture and what it looked like, for the window and the log.</summary>
        public string LastInfo { get; private set; } = "";
        private bool _loggedFirst;

        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
        private const uint MONITOR_DEFAULTTONEAREST = 2;

        public static bool Supported
        {
            get { try { return GraphicsCaptureSession.IsSupported(); } catch { return false; } }
        }

        /// <summary>Capture the game window, or (wholeScreen) the whole screen the game is on.</summary>
        public void Start(IntPtr hwnd, bool wholeScreen)
        {
            Stop();
            _hwnd = hwnd;
            WholeScreen = wholeScreen;
            _loggedFirst = false;
            _device = Direct3D.CreateDevice();
            _item = wholeScreen ? CaptureItemForMonitor(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST)) : CaptureItemFor(hwnd);
            Core.Log.Write($"Capture start: {(wholeScreen ? "whole screen" : "game window")}, size {_item.Size.Width}x{_item.Size.Height}");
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
                var bytes = buffer.ToArray();

                // The surface can be bigger than the picture in it: keep only the real picture.
                int cw = Math.Min(w, frame.ContentSize.Width), ch = Math.Min(h, frame.ContentSize.Height);
                if (cw > 0 && ch > 0 && (cw < w || ch < h))
                {
                    var cropped = new byte[cw * ch * 4];
                    for (int y = 0; y < ch; y++) Buffer.BlockCopy(bytes, y * stride, cropped, y * cw * 4, cw * 4);
                    bytes = cropped; w = cw; h = ch; stride = cw * 4;
                }

                // Brightness check (every 16th pixel), for the window and the log.
                long sum = 0; int max = 0, n = 0;
                for (int i = 0; i + 2 < bytes.Length; i += 64) { int v = (bytes[i] + bytes[i + 1] + bytes[i + 2]) / 3; sum += v; if (v > max) max = v; n++; }
                LastInfo = $"{w}×{h}, brightness avg {(n > 0 ? sum / n : 0)} max {max}";
                if (!_loggedFirst)
                {
                    _loggedFirst = true;
                    Core.Log.Write($"Capture first picture: surface {bmp.PixelWidth}x{bmp.PixelHeight}, content {frame.ContentSize.Width}x{frame.ContentSize.Height}, " +
                                   $"format {bmp.BitmapPixelFormat}, bytes {buffer.Length}, stride {stride}, {LastInfo}");
                }
                FrameReady?.Invoke(new CaptureFrame { Bgra = bytes, Width = w, Height = h, Stride = stride, CapturedUtc = now });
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

        private static GraphicsCaptureItem CaptureItemForMonitor(IntPtr monitor)
        {
            var interop = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
            var iid = GraphicsCaptureItemIid;
            var ptr = interop.CreateForMonitor(monitor, ref iid);
            try { return GraphicsCaptureItem.FromAbi(ptr); }
            finally { Marshal.Release(ptr); }
        }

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
