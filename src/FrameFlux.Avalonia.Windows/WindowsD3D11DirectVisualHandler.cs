using Avalonia;
using Avalonia.Media;
using Avalonia.OpenGL;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Skia;
using FrameFlux.Presentation;
using FrameFlux.Rendering.Windows;
using SkiaSharp;

namespace FrameFlux.Avalonia;

// All texture access stays on the compositor thread. The original snapshot
// output remains the fallback for contexts without the required EGL extensions.
internal sealed class WindowsD3D11DirectVisualHandler : CompositionCustomVisualHandler
{
    internal static readonly object RenderMessage = new();
    internal static readonly object ClearMessage = new();
    private readonly CompositorMediaFrameQueue _frames;
    private readonly Action<TimeSpan> _frameRendered;
    private readonly Action _presented;
    private readonly Action<Exception> _failed;
    private readonly WindowsD3D11CompositionTexture _texture;
    private readonly MediaCompositionOutputSizePolicy _sizePolicy = new();
    private WindowsD3D11CompositionConfig _config;
    private IGlContext? _context;
    private WindowsD3D11EglImage? _imported;
    private GRBackendTexture? _backend;
    private SKImage? _image;
    private SKPaint? _paint;
    private Stretch _stretch = Stretch.Uniform;
    private long _generation;
    private long _submittedFrames;
    private long _drawCalls;
    private long _animationTicks;
    internal long DrawCalls => Interlocked.Read(ref _drawCalls);
    internal long AnimationTicks => Interlocked.Read(ref _animationTicks);
    internal long SubmittedFrames => Interlocked.Read(ref _submittedFrames);
    private bool _notified;
    private bool _hasFrame;
    private bool _broken;
    private bool _animationScheduled;
    private bool _fullInvalidationPending;
    private bool _consumerKeyPending;

    internal WindowsD3D11DirectVisualHandler(CompositorMediaFrameQueue frames,
        Action presented, Action<Exception> failed, Action<TimeSpan> frameRendered,
        WindowsD3D11CompositionConfig? initialConfig = null)
    {
        _frames = frames;
        _presented = presented;
        _failed = failed;
        _frameRendered = frameRendered;
        _config = initialConfig ?? WindowsD3D11CompositionConfig.Default;
        _texture = new WindowsD3D11CompositionTexture(
            WindowsD3D11CompositionSynchronization.KeyedMutex,
            _config.ShareStagingTexture);
    }

    public override void OnMessage(object message)
    {
        if (message is TaskCompletionSource completed)
        {
            _animationScheduled = false;
            _fullInvalidationPending = false;
            try
            {
                ReleaseResources();
                completed.TrySetResult();
            }
            catch (Exception error)
            {
                completed.TrySetException(error);
            }
            return;
        }
        if (ReferenceEquals(message, ClearMessage))
        {
            _animationScheduled = false;
            _fullInvalidationPending = false;
            _hasFrame = false;
            _notified = false;
            _sizePolicy.Reset();
            Invalidate();
            return;
        }
        if (message is WindowsD3D11CompositionConfig config)
        {
            _config = config;
            _texture.ShareStagingTexture = config.ShareStagingTexture;
            _fullInvalidationPending = true;
            Invalidate();
            return;
        }
        if (ReferenceEquals(message, RenderMessage))
        {
            // Frame-driven full-visual invalidation avoids permanent 120/144Hz animation polling
            // and marks that OnRender may advance to a newly queued frame atomically.
            _fullInvalidationPending = true;
            Invalidate();
            return;
        }
        if (message is Stretch stretch)
        {
            _stretch = stretch;
            _fullInvalidationPending = true;
        }
        Invalidate();
    }

    public override void OnAnimationFrameUpdate()
    {
        Interlocked.Increment(ref _animationTicks);
        _animationScheduled = false;
        if (_broken)
            return;
        if (_consumerKeyPending || _frames.HasPendingFrame || _frames.CompletePresentation())
        {
            _fullInvalidationPending = true;
            Invalidate();
        }
    }

    public override void OnRender(ImmediateDrawingContext drawingContext)
    {
        Interlocked.Increment(ref _drawCalls);
        if (_broken)
            return;

        var fullInvalidation = _fullInvalidationPending;
        _fullInvalidationPending = false;

        // Only dequeue and present a new frame when this visual requested a full-bounds
        // redraw. Unsolicited partial dirty-rect repaints caused by overlapping UI controls
        // must redraw the already-presented frame so the clipped rectangle cannot display
        // frame N while the rest of the video surface retains frame N-1.
        var shouldAdvanceFrame = fullInvalidation && !_consumerKeyPending;
        var queuedFor = TimeSpan.Zero;
        using var frame = shouldAdvanceFrame
            ? _frames.TakeForPresentation(out queuedFor)
            : null;
        try
        {
            if (frame is null && !_hasFrame && !_consumerKeyPending)
                return;
            var feature = drawingContext.TryGetFeature<ISkiaSharpApiLeaseFeature>() ??
                throw new PlatformNotSupportedException("Skia drawing leases are unavailable.");
            using var lease = feature.Lease();
            var gr = lease.GrContext ??
                throw new PlatformNotSupportedException("A GPU Skia context is required.");
            var presentedNewFrame = false;
            WindowsD3D11CompositionFrame output = default;
            if (frame is not null)
            {
                if (!frame.TryGetD3D11Texture(out var source))
                    throw new InvalidOperationException("Expected a D3D11 frame.");
                var viewportWidth = EffectiveSize.X > 0
                    ? (int)Math.Ceiling(EffectiveSize.X * _config.RenderScaling)
                    : 0;
                var viewportHeight = EffectiveSize.Y > 0
                    ? (int)Math.Ceiling(EffectiveSize.Y * _config.RenderScaling)
                    : 0;
                var (outputWidth, outputHeight) = _sizePolicy.Resolve(
                    frame.Width,
                    frame.Height,
                    viewportWidth,
                    viewportHeight,
                    ToCompositionStretchKind(_stretch),
                    _config.ScalingMode,
                    _config.MaximumWidth,
                    _config.MaximumHeight);
                if (_texture.RequiresReset(frame.Width, frame.Height, outputWidth, outputHeight, source))
                {
                    if (_context is { IsLost: false })
                    {
                        using var api = lease.TryLeasePlatformGraphicsApi();
                        ReleaseImportedImage();
                    }
                    else
                    {
                        ReleaseImportedImage();
                    }
                    _texture.Reset();
                    _consumerKeyPending = false;
                }
                if (!_texture.TryPresent(frame.Width, frame.Height, outputWidth, outputHeight,
                        source, out output))
                    return;
                _consumerKeyPending = true;
                presentedNewFrame = true;
                _hasFrame = true;
            }

            if (_context is null || _context.IsLost || _imported is null ||
                (presentedNewFrame && _generation != output.Generation))
            {
                using var api = lease.TryLeasePlatformGraphicsApi();
                var context = api?.Context as IGlContext ??
                    throw new PlatformNotSupportedException("Direct D3D11 drawing requires ANGLE/OpenGL.");
                if (!ReferenceEquals(context, _context))
                {
                    if (_context is not null)
                    {
                        ReleaseImportedImage();
                        _paint?.Dispose();
                        _paint = null;
                    }
                    _context = context;
                }
                if (presentedNewFrame && (_imported is null || _generation != output.Generation))
                {
                    ReleaseImportedImage();
                    _imported = new WindowsD3D11EglImage(context, output);
                    _generation = output.Generation;
                }
            }

            if (_imported is null)
                return;

            var acquireKey = _consumerKeyPending ? 1u : 0u;
            var mutexAcquired = _imported.TryAcquireKeyedMutex(acquireKey, 8);
            if (!mutexAcquired)
            {
                // Transient GPU contention: preserve _consumerKeyPending and retry on the next tick.
                return;
            }
            try
            {
                if (_hasFrame)
                {
                    if (_image is null)
                    {
                        _backend = new GRBackendTexture(_imported.Width, _imported.Height,
                            false, new GRGlTextureInfo((uint)_imported.TextureType,
                                (uint)_imported.TextureId, (uint)_imported.InternalFormat));
                        // ANGLE exposes BGRA D3D storage as RGBA GL texels, as in Avalonia's importer.
                        _image = SKImage.FromTexture(gr, _backend, GRSurfaceOrigin.TopLeft, SKColorType.Rgba8888) ??
                            throw new InvalidOperationException("Skia could not wrap the imported texture.");
                    }
                    _paint ??= new SKPaint { IsAntialias = true };
                    _paint.Color = SKColors.White.WithAlpha((byte)Math.Clamp(255 * lease.CurrentOpacity, 0, 255));
                    var size = new Size(_image.Width, _image.Height);
                    var scale = _stretch.CalculateScaling(new Size(EffectiveSize.X, EffectiveSize.Y), size);
                    var width = (float)(size.Width * scale.X);
                    var height = (float)(size.Height * scale.Y);
                    var x = ((float)EffectiveSize.X - width) / 2;
                    var y = ((float)EffectiveSize.Y - height) / 2;
                    lease.SkCanvas.DrawImage(_image, new SKRect(x, y, x + width, y + height),
                        new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None), _paint);
                    // Submit the read before returning the shared texture to D3D11.
                    gr.Flush(submit: true, synchronous: false);
                }
            }
            finally
            {
                using var api = lease.TryLeasePlatformGraphicsApi();
                _context!.GlInterface.Flush();
                _imported!.ReleaseKeyedMutex(0);
                _consumerKeyPending = false;
            }
            if (_hasFrame && !_notified)
            {
                _notified = true;
                System.Diagnostics.Trace.WriteLine("FrameFlux direct GPU drawing active (no composition snapshot).");
                _presented();
            }
            if (frame is not null)
            {
                Interlocked.Increment(ref _submittedFrames);
                _frameRendered(queuedFor);
            }
        }
        catch (Exception error)
        {
            _broken = true;
            _failed(error);
        }
        finally
        {
            if (!_broken && !_animationScheduled)
            {
                var hasMoreFrames = fullInvalidation
                    ? _frames.CompletePresentation()
                    : _frames.HasPendingFrame;
                if (_consumerKeyPending || hasMoreFrames)
                {
                    _animationScheduled = true;
                    RegisterForNextAnimationFrameUpdate();
                }
            }
        }
    }

    internal void ReleaseResources()
    {
        if (_context is { IsLost: false })
        {
            using var current = _context.EnsureCurrent();
            ReleaseImportedImage();
        }
        else
            ReleaseImportedImage();
        _texture.Reset();
        _sizePolicy.Reset();
        _context = null;
        _hasFrame = false;
        _notified = false;
        _fullInvalidationPending = false;
        _consumerKeyPending = false;
        _paint?.Dispose();
        _paint = null;
    }

    private void ReleaseImportedImage()
    {
        _image?.Dispose();
        _image = null;
        _backend?.Dispose();
        _backend = null;
        _imported?.Dispose();
        _imported = null;
        _generation = 0;
    }

    private static CompositionStretchKind ToCompositionStretchKind(Stretch stretch) => stretch switch
    {
        Stretch.None => CompositionStretchKind.None,
        Stretch.Fill => CompositionStretchKind.Fill,
        Stretch.UniformToFill => CompositionStretchKind.UniformToFill,
        _ => CompositionStretchKind.Uniform
    };
}
