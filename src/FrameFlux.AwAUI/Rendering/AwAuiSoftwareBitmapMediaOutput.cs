using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Graphics.Interop;
using AwAUI.Threading;
using FrameFlux.Presentation;

namespace FrameFlux.AwAUI;

/// <summary>
/// Cross-platform CPU BGRA32 software presentation output backed by a ping-pong pair of
/// <see cref="Bitmap"/> instances submitted via <see cref="GpuSurface.PresentSoftwareFallback"/>.
/// Works identically on AwAUI GPU backends and the pure C# software rasterizer.
/// </summary>
internal sealed class AwAuiSoftwareBitmapMediaOutput : IMediaVideoOutput, IDisposable
{
    private readonly LatestMediaFrameSlot _frameSlot = new();
    private readonly object _surfaceSync = new();
    private readonly Action _renderLatestFrame;
    private readonly Bitmap?[] _buffers = new Bitmap?[2];
    private int _nextBufferIndex;
    private GpuSurface? _surface;
    private IDispatcher? _dispatcher;
    private bool _clearGpuTextureBeforeFallback;
    private bool _presentationNotified;
    private bool _disposed;

    internal AwAuiSoftwareBitmapMediaOutput()
    {
        _renderLatestFrame = RenderLatestFrame;
    }

    public MediaFrameStorageKind PreferredFrameStorage => MediaFrameStorageKind.CpuMemory;

    public bool Supports(MediaFrameStorageKind storageKind, MediaPixelFormat pixelFormat) =>
        storageKind == MediaFrameStorageKind.CpuMemory &&
        pixelFormat == MediaPixelFormat.Bgra32;

    internal event EventHandler? FramePresented;

    internal void AttachSurface(GpuSurface surface, IDispatcher? dispatcher)
    {
        ArgumentNullException.ThrowIfNull(surface);
        bool hasPending;
        lock (_surfaceSync)
        {
            if (_disposed)
            {
                return;
            }

            _surface = surface;
            _dispatcher = dispatcher;
            hasPending = _frameSlot.HasPendingFrame;
        }

        if (hasPending)
        {
            SchedulePresentation();
        }
    }

    internal void DetachSurface()
    {
        lock (_surfaceSync)
        {
            _surface = null;
            _dispatcher = null;
        }
    }

    internal void RequestClearGpuTextureBeforeFallback()
    {
        lock (_surfaceSync)
        {
            _clearGpuTextureBeforeFallback = true;
        }
    }

    public bool TryPresent(IMediaFrameLease frame)
    {
        if (_disposed ||
            frame.StorageKind != MediaFrameStorageKind.CpuMemory ||
            frame.PixelFormat != MediaPixelFormat.Bgra32 ||
            !frame.TryGetCpuBuffer(out _))
        {
            return false;
        }

        if (!_frameSlot.TrySubmit(frame, out var schedulePresentation))
        {
            return false;
        }

        if (schedulePresentation)
        {
            SchedulePresentation();
        }

        return true;
    }

    internal void Clear()
    {
        _frameSlot.ReleasePendingFrame();
        _presentationNotified = false;
        GpuSurface? surface;
        lock (_surfaceSync)
        {
            surface = _surface;
            _clearGpuTextureBeforeFallback = false;
        }

        if (surface is { IsDisposed: false })
        {
            surface.Clear();
        }

        DisposeBuffers();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _frameSlot.Dispose();
        DetachSurface();
        DisposeBuffers();
    }

    private void SchedulePresentation()
    {
        IDispatcher? dispatcher;
        lock (_surfaceSync)
        {
            if (_disposed || _surface is null)
            {
                return;
            }

            dispatcher = _dispatcher;
        }

        try
        {
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                _renderLatestFrame();
            }
            else
            {
                dispatcher.Post(_renderLatestFrame);
            }
        }
        catch
        {
            _frameSlot.Clear();
        }
    }

    private unsafe void RenderLatestFrame()
    {
        var frame = _frameSlot.TakeForPresentation();
        if (frame is null)
        {
            if (_frameSlot.CompletePresentation())
            {
                SchedulePresentation();
            }

            return;
        }

        try
        {
            GpuSurface? surface;
            bool clearGpuTexture;
            lock (_surfaceSync)
            {
                surface = _surface;
                clearGpuTexture = _clearGpuTextureBeforeFallback;
                _clearGpuTextureBeforeFallback = false;
            }

            if (_disposed ||
                surface is null ||
                surface.IsDisposed ||
                !frame.TryGetCpuBuffer(out var source) ||
                source.Plane0 == IntPtr.Zero ||
                source.Plane0Stride <= 0 ||
                frame.Width <= 0 ||
                frame.Height <= 0)
            {
                return;
            }

            var bitmap = AcquireTargetBuffer(frame.Width, frame.Height);
            var rowBytes = Math.Min(
                checked(frame.Width * 4),
                Math.Min(source.Plane0Stride, bitmap.RowBytes));
            var requiredSourceBytes =
                checked((long)source.Plane0Stride * (frame.Height - 1) + rowBytes);
            if (source.Size < requiredSourceBytes)
            {
                return;
            }

            var srcPtr = (byte*)source.Plane0;
            var dstPtr = (byte*)bitmap.Address;
            var pixelCount = rowBytes / 4;
            for (var row = 0; row < frame.Height; row++)
            {
                CopyOpaqueBgraRow(
                    srcPtr + (nint)row * source.Plane0Stride,
                    dstPtr + (nint)row * bitmap.RowBytes,
                    pixelCount);
            }

            bitmap.Invalidate();

            // Clear any stale GPU texture attached to the surface so DrawGpuSurface takes the
            // software fallback path instead of continuing to sample the previous imported texture.
            if (clearGpuTexture || surface.AcquireLatestFrame()?.Texture is not null)
            {
                surface.Clear();
            }

            surface.PresentSoftwareFallback(bitmap);

            if (!_presentationNotified)
            {
                _presentationNotified = true;
                FramePresented?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceError(
                "FrameFlux AwAUI software presentation failed: {0}",
                exception);
        }
        finally
        {
            frame.Dispose();
            if (_frameSlot.CompletePresentation())
            {
                SchedulePresentation();
            }
        }
    }

    private Bitmap AcquireTargetBuffer(int width, int height)
    {
        var index = _nextBufferIndex;
        _nextBufferIndex = index ^ 1;
        var existing = _buffers[index];
        if (existing is not null &&
            !existing.IsDisposed &&
            existing.Width == width &&
            existing.Height == height)
        {
            return existing;
        }

        existing?.Dispose();
        var created = new Bitmap(new PixelSize(width, height), PixelFormat.Bgra8888);
        _buffers[index] = created;
        return created;
    }

    private void DisposeBuffers()
    {
        for (var i = 0; i < _buffers.Length; i++)
        {
            _buffers[i]?.Dispose();
            _buffers[i] = null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void CopyOpaqueBgraRow(byte* src, byte* dst, int pixelCount)
    {
        var i = 0;
        if (Vector256.IsHardwareAccelerated && pixelCount >= 8)
        {
            var alphaMask = Vector256.Create(0xFF000000u).AsByte();
            var limit = pixelCount - 7;
            for (; i < limit; i += 8)
            {
                var offset = (nint)i * 4;
                var v = Vector256.Load(src + offset);
                Vector256.Store(v | alphaMask, dst + offset);
            }
        }
        else if (Vector128.IsHardwareAccelerated && pixelCount >= 4)
        {
            var alphaMask = Vector128.Create(0xFF000000u).AsByte();
            var limit = pixelCount - 3;
            for (; i < limit; i += 4)
            {
                var offset = (nint)i * 4;
                var v = Vector128.Load(src + offset);
                Vector128.Store(v | alphaMask, dst + offset);
            }
        }

        var srcU32 = (uint*)src;
        var dstU32 = (uint*)dst;
        for (; i < pixelCount; i++)
        {
            dstU32[i] = srcU32[i] | 0xFF000000u;
        }
    }
}
