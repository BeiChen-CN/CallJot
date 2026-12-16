using System.Runtime.InteropServices;
using CallJot.Detection;
using CallJot.Diagnostics;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Media;
using Windows.Media.Core;
using WinRT;

namespace CallJot.Video;

internal sealed class WindowFrames(nint hwnd, int windowPid, int width, int height) : IDisposable
{
    private const DirectXPixelFormat Format = DirectXPixelFormat.B8G8R8A8UIntNormalized;
    private IDirect3DDevice? device;
    private GraphicsCaptureItem? item;
    private Direct3D11CaptureFramePool? pool;
    private GraphicsCaptureSession? session;
    private SizeInt32 size;
    private volatile bool closed;
    private Picture? current;
    private readonly Stack<VideoFrame> available = [];
    private bool disposed;
    internal async Task<SoftwareBitmap?> PreviewAsync(bool fullSize = false)
    {
        Picture? picture;
        lock (available)
        {
            if (closed || disposed || current == null || current.SourceSize.Width != size.Width || current.SourceSize.Height != size.Height) return null;
            picture = current;
            picture.Retain();
        }
        try
        {
            CheckOwner();
            using var thumbnail = new VideoFrame(BitmapPixelFormat.Bgra8, fullSize ? width : 320, fullSize ? height : 180, BitmapAlphaMode.Premultiplied);
            await picture.CopyToAsync(thumbnail);
            return closed ? null : SoftwareBitmap.Copy(thumbnail.SoftwareBitmap);
        }
        finally { picture.Release(); }
    }

    internal bool Closed => closed;
    internal VideoFrameMeter Meter { get; } = new();

    internal async Task StartAsync(CancellationToken token)
    {
        if (!GraphicsCaptureSession.IsSupported()) throw new PlatformNotSupportedException("系统不支持窗口录制");
        CheckOwner();
        var factory = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        var iid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        var handle = factory.CreateForWindow(hwnd, ref iid);
        try { item = MarshalInterface<GraphicsCaptureItem>.FromAbi(handle); }
        finally { Marshal.Release(handle); }
        CheckOwner();
        size = item.Size;
        if (size.Width <= 0 || size.Height <= 0) throw new IOException("请先恢复通话窗口");
        item.Closed += OnClosed;
        device = CreateDevice();
        pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device, Format, 2, size);
        session = pool.CreateCaptureSession(item);
        session.IsCursorCaptureEnabled = false;
        session.StartCapture();
        var deadline = Environment.TickCount64 + 5000;
        while (current == null)
        {
            token.ThrowIfCancellationRequested();
            if (closed) throw new IOException("通话窗口已关闭");
            if (Environment.TickCount64 >= deadline) throw new TimeoutException("未收到通话画面，请恢复窗口后重试");
            await UpdateAsync();
            if (current == null) await Task.Delay(15, token);
        }
    }

    private void CheckOwner()
    {
        if (windowPid <= 0 || CallDetector.GetWindowThreadProcessId(hwnd, out int pid) == 0 || pid != windowPid)
            throw new IOException("通话窗口已失效");
    }

    private void OnClosed(GraphicsCaptureItem sender, object args) => closed = true;

    internal void StopAcquisition()
    {
        lock (available)
        {
            closed = true;
            session?.Dispose();
            session = null;
        }
    }

    // The capture item is immutable. Never retarget a recording if the HWND is destroyed or reused.
    internal async Task<MediaStreamSample> SampleAsync(TimeSpan time, TimeSpan duration)
    {
        if (!closed)
        {
            try { await UpdateAsync(); }
            catch (Exception e) when (closed && e is COMException or ObjectDisposedException) { }
        }
        var sample = current!.Sample(time, duration);
        Meter.Sample();
        return sample;
    }

    private async Task UpdateAsync()
    {
        var frame = pool!.TryGetNextFrame();
        if (frame == null) return;
        // A slower target FPS should sample the newest available window image.
        if (pool.TryGetNextFrame() is { } latest)
        {
            frame.Dispose();
            frame = latest;
        }
        SizeInt32 next;
        using (frame)
        {
            next = frame.ContentSize;
            if (next.Width <= 0 || next.Height <= 0) return;
            if (next.Width == size.Width && next.Height == size.Height)
            {
                using var source = VideoFrame.CreateWithDirect3D11Surface(frame.Surface);
                var target = Rent();
                try
                {
                    double scale = Math.Min((double)width / size.Width, (double)height / size.Height);
                    int w = Math.Max(1, (int)Math.Round(size.Width * scale));
                    int h = Math.Max(1, (int)Math.Round(size.Height * scale));
                    var bounds = new BitmapBounds { X = (uint)(width - w) / 2, Y = (uint)(height - h) / 2, Width = (uint)w, Height = (uint)h };
                    await source.CopyToAsync(target, null, bounds);
                }
                catch { target.Dispose(); throw; }
                lock (available)
                {
                    current?.Release();
                    current = new Picture(this, target, size);
                }
                Meter.NewPicture();
                return;
            }
        }
        // A resized frame can contain a cropped image or undefined pixels. Discard it before recreating the pool.
        lock (available)
        {
            if (closed) return;
            CheckOwner();
            session?.Dispose();
            pool.Dispose();
            pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device, Format, 2, next);
            session = pool.CreateCaptureSession(item);
            session.IsCursorCaptureEnabled = false;
            session.StartCapture();
            size = next;
            while (available.TryPop(out var old)) old.Dispose();
        }
    }

    private VideoFrame Rent()
    {
        lock (available)
            if (available.TryPop(out var frame)) return frame;
        return VideoFrame.CreateAsDirect3D11SurfaceBacked(Format, width, height, device);
    }

    // A static or minimized window can reuse the same picture across multiple concurrent encoder requests.
    private sealed class Picture(WindowFrames owner, VideoFrame frame, SizeInt32 sourceSize)
    {
        private int references = 1;
        internal SizeInt32 SourceSize => sourceSize;
        internal void Retain() => Interlocked.Increment(ref references);
        internal async Task CopyToAsync(VideoFrame target) => await frame.CopyToAsync(target);

        internal MediaStreamSample Sample(TimeSpan time, TimeSpan duration)
        {
            var sample = MediaStreamSample.CreateFromDirect3D11Surface(frame.Direct3DSurface, time);
            sample.Duration = duration;
            Interlocked.Increment(ref references);
            sample.Processed += Processed;
            return sample;
        }

        private void Processed(MediaStreamSample sender, object args)
        {
            sender.Processed -= Processed;
            Release();
        }

        internal void Release()
        {
            if (Interlocked.Decrement(ref references) != 0) return;
            lock (owner.available)
            {
                if (!owner.disposed && owner.size.Width == sourceSize.Width && owner.size.Height == sourceSize.Height)
                    owner.available.Push(frame);
                else frame.Dispose();
            }
        }
    }

    public void Dispose()
    {
        if (item != null) item.Closed -= OnClosed;
        session?.Dispose();
        pool?.Dispose();
        lock (available)
        {
            disposed = true;
            while (available.TryPop(out var frame)) frame.Dispose();
        }
        current?.Release();
        device?.Dispose();
    }

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        nint CreateForWindow(nint window, ref Guid iid);
    }

    private static IDirect3DDevice CreateDevice()
    {
        const int hardware = 1, warp = 5, bgraSupport = 0x20, sdk = 7;
        int result = D3D11CreateDevice(0, hardware, 0, bgraSupport, 0, 0, sdk, out var d3d, 0, 0);
        if (result == unchecked((int)0x887A0004)) // DXGI_ERROR_UNSUPPORTED
            result = D3D11CreateDevice(0, warp, 0, bgraSupport, 0, 0, sdk, out d3d, 0, 0);
        Marshal.ThrowExceptionForHR(result);
        try
        {
            var iid = new Guid("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(d3d, in iid, out var dxgi));
            try
            {
                Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out var handle));
                try { return MarshalInterface<IDirect3DDevice>.FromAbi(handle); }
                finally { Marshal.Release(handle); }
            }
            finally { Marshal.Release(dxgi); }
        }
        finally { Marshal.Release(d3d); }
    }

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(nint adapter, int type, nint software, int flags,
        nint levels, int count, int sdk, out nint device, nint featureLevel, nint context);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgi, out nint device);
}
