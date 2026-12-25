using System.Diagnostics;
using System.Runtime.InteropServices;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Graphics.Interop;
using AwAUI.Threading;
using AwAUI.UI;
using FrameFlux.Presentation;

namespace FrameFlux.AwAUI.Rendering.Linux;

/// <summary>
/// Linux GPU composition output for AwAUI (compatible with both AwAUI GLES and Vulkan
/// renderers across X11 and Wayland).
/// Supports two GPU conversion paths into a ping-pong pair of RGBA8 textures exported via
/// <c>EGL_MESA_image_dma_buf_export</c> and imported into AwAUI's <see cref="GpuInteropFeature"/>:
/// <list type="bullet">
///   <item>Zero-copy VAAPI / V4L2 NV12 or P010 DRM PRIME DMA-BUF frames (primary path).</item>
///   <item>GPU-uploaded CPU NV12 / YUV420P / BGRA32 frames (fallback when hardware decode is unavailable).</item>
/// </list>
/// </summary>
internal sealed class LinuxDmaBufGpuCompositionOutput :
    IAwAuiGpuCompositionMediaOutput,
    IConfigurableMediaVideoOutput
{
    private readonly record struct PlatformCapabilities(bool ExportSupported, bool ImportSupported);

    private static readonly Lazy<PlatformCapabilities> PlatformProbe = new(ProbePlatformCapabilities);

    private readonly LatestMediaFrameSlot _frameSlot = new();
    private readonly MediaPresentationFailureTracker _failureTracker = new();
    private readonly MediaCompositionOutputSizePolicy _sizePolicy = new();
    private readonly object _stateSync = new();
    private readonly Action _presentLatestFrame;

    private MediaVideoOptions _videoOptions = new();
    private MediaVideoStretch _stretch = MediaVideoStretch.Uniform;
    private GpuSurface? _surface;
    private GpuInteropFeature? _interop;
    private IDispatcher? _dispatcher;
    private PixelSize _viewportPixelSize;

    private OffscreenDmaBufConverter? _converter;
    private readonly ImportedGpuTexture?[] _importedTextures = new ImportedGpuTexture?[2];
    private readonly long[] _importedGenerations = new long[2];
    private bool _needsReimport;
    private bool _presentationNotified;
    private bool _disposed;

    internal LinuxDmaBufGpuCompositionOutput()
    {
        _presentLatestFrame = PresentLatestFrame;
    }

    internal static bool IsPlatformSupported =>
        OperatingSystem.IsLinux() && PlatformProbe.Value.ExportSupported;

    internal static bool IsDmaBufImportSupported =>
        OperatingSystem.IsLinux() && PlatformProbe.Value.ImportSupported;

    public MediaFrameStorageKind PreferredFrameStorage =>
        IsDmaBufImportSupported
            ? MediaFrameStorageKind.DmaBuf
            : MediaFrameStorageKind.CpuMemory;

    public MediaVideoStretch Stretch
    {
        get => _stretch;
        set => _stretch = value;
    }

    public event EventHandler? FramePresented;

    public event Action<object?, MediaPresentationFailure>? PresentationFailed;

    public bool Supports(MediaFrameStorageKind storageKind, MediaPixelFormat pixelFormat) =>
        (storageKind == MediaFrameStorageKind.DmaBuf && IsDmaBufImportSupported) ||
        (storageKind == MediaFrameStorageKind.CpuMemory &&
         pixelFormat is MediaPixelFormat.Nv12 or MediaPixelFormat.Yuv420P or MediaPixelFormat.Bgra32);

    public void ConfigureVideoOptions(MediaVideoOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (_stateSync)
        {
            _videoOptions = options;
        }
    }

    public bool IsSupported(GpuInteropFeature? interop)
    {
        if (!IsPlatformSupported || interop is null || !interop.IsAvailable)
        {
            return false;
        }

        var handles = interop.SupportedHandleKinds;
        for (var i = 0; i < handles.Count; i++)
        {
            if (handles[i] == ExternalGpuHandleKind.DmaBufFd)
            {
                return true;
            }
        }

        return false;
    }

    public void AttachGpuViewport(
        GpuViewportElement element,
        GpuSurface surface,
        GpuInteropFeature? interop,
        PixelSize pixelSize,
        IDispatcher? dispatcher)
    {
        ArgumentNullException.ThrowIfNull(surface);
        bool hasPending;
        lock (_stateSync)
        {
            if (_disposed)
            {
                return;
            }

            if (!ReferenceEquals(_interop, interop))
            {
                DisposeImportedTexturesLocked();
            }

            _surface = surface;
            _interop = interop;
            _dispatcher = dispatcher;
            _viewportPixelSize = pixelSize;
            hasPending = _frameSlot.HasPendingFrame;
        }

        if (hasPending)
        {
            SchedulePresentation();
        }
    }

    public void UpdateViewportSize(PixelSize pixelSize)
    {
        lock (_stateSync)
        {
            _viewportPixelSize = pixelSize;
        }
    }

    public void OnResourcesInvalidated()
    {
        lock (_stateSync)
        {
            _needsReimport = true;
            DisposeImportedTexturesLocked();
            if (_surface is { IsDisposed: false })
            {
                _surface.Clear();
            }
        }
    }

    public void OnContextLost()
    {
        lock (_stateSync)
        {
            DisposeImportedTexturesLocked();
            if (_surface is { IsDisposed: false })
            {
                _surface.Clear();
            }
        }

        var exception = new GpuInteropException("AwAUI Linux GPU interop context was lost.");
        PresentationFailed?.Invoke(
            this,
            new MediaPresentationFailure(exception, ConsecutiveFailureCount: 1, RequiresSoftwareFallback: true)
            {
                FailedMode = MediaVideoPresentationMode.GpuComposition
            });
    }

    public void DetachGpuViewport()
    {
        lock (_stateSync)
        {
            if (_surface is { IsDisposed: false })
            {
                _surface.Clear();
            }

            DisposeImportedTexturesLocked();
            _surface = null;
            _interop = null;
            _dispatcher = null;
        }
    }

    public bool TryPresent(IMediaFrameLease frame)
    {
        if (_disposed || _failureTracker.IsExhausted)
        {
            return false;
        }

        var canAccept = frame.StorageKind switch
        {
            MediaFrameStorageKind.DmaBuf => IsDmaBufImportSupported && frame.TryGetDmaBuf(out _),
            MediaFrameStorageKind.CpuMemory =>
                frame.PixelFormat is MediaPixelFormat.Nv12 or MediaPixelFormat.Yuv420P or MediaPixelFormat.Bgra32 &&
                frame.TryGetCpuBuffer(out _),
            _ => false
        };

        if (!canAccept)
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

    public void Clear()
    {
        _frameSlot.ReleasePendingFrame();
        _failureTracker.Reset();
        _sizePolicy.Reset();
        _presentationNotified = false;
        lock (_stateSync)
        {
            if (_surface is { IsDisposed: false })
            {
                _surface.Clear();
            }

            DisposeImportedTexturesLocked();
        }
    }

    public ValueTask ReleaseResourcesAsync()
    {
        Clear();
        lock (_stateSync)
        {
            _converter?.Dispose();
            _converter = null;
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        _frameSlot.Dispose();
        lock (_stateSync)
        {
            if (_surface is { IsDisposed: false })
            {
                _surface.Clear();
            }

            DisposeImportedTexturesLocked();
            _converter?.Dispose();
            _converter = null;
            _surface = null;
            _interop = null;
            _dispatcher = null;
        }

        return ValueTask.CompletedTask;
    }

    private void SchedulePresentation()
    {
        IDispatcher? dispatcher;
        lock (_stateSync)
        {
            if (_disposed || _surface is null || _interop is null)
            {
                return;
            }

            dispatcher = _dispatcher;
        }

        try
        {
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                _presentLatestFrame();
            }
            else
            {
                dispatcher.Post(_presentLatestFrame);
            }
        }
        catch
        {
            _frameSlot.Clear();
        }
    }

    private void PresentLatestFrame()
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
            if (_disposed || frame.Width <= 0 || frame.Height <= 0)
            {
                return;
            }

            GpuSurface? surface;
            GpuInteropFeature? interop;
            PixelSize viewportSize;
            MediaVideoOptions options;
            OffscreenDmaBufConverter converter;

            lock (_stateSync)
            {
                surface = _surface;
                interop = _interop;
                viewportSize = _viewportPixelSize;
                options = _videoOptions;
                if (surface is null || surface.IsDisposed || interop is null || !interop.IsAvailable)
                {
                    return;
                }

                converter = _converter ??= new OffscreenDmaBufConverter();
            }

            var (outputWidth, outputHeight) = _sizePolicy.Resolve(
                frame.Width,
                frame.Height,
                viewportSize.Width,
                viewportSize.Height,
                _stretch.ToCompositionStretchKind(),
                options.ResolveCompositionScalingMode(),
                options.MaximumWidth,
                options.MaximumHeight);

            ExportedDmaBufSlot exported;
            if (frame.StorageKind == MediaFrameStorageKind.DmaBuf && frame.TryGetDmaBuf(out var dmaBuf))
            {
                exported = converter.ConvertDmaBuf(frame.Width, frame.Height, outputWidth, outputHeight, dmaBuf);
            }
            else if (frame.StorageKind == MediaFrameStorageKind.CpuMemory && frame.TryGetCpuBuffer(out var cpuBuffer))
            {
                exported = converter.ConvertCpuFrame(
                    frame.Width,
                    frame.Height,
                    outputWidth,
                    outputHeight,
                    frame.PixelFormat,
                    cpuBuffer);
            }
            else
            {
                return;
            }

            ImportedGpuTexture imported;
            lock (_stateSync)
            {
                if (_disposed || surface.IsDisposed || !interop.IsAvailable)
                {
                    return;
                }

                var slot = exported.SlotIndex;
                if (_needsReimport ||
                    _importedTextures[slot] is null ||
                    !_importedTextures[slot]!.IsValid ||
                    _importedGenerations[slot] != exported.Generation)
                {
                    if (_needsReimport)
                    {
                        surface.Clear();
                        DisposeImportedTexturesLocked();
                        _needsReimport = false;
                    }
                    else
                    {
                        _importedTextures[slot]?.Dispose();
                        _importedTextures[slot] = null;
                    }

                    _importedTextures[slot] = interop.ImportTexture(new ExternalGpuTextureDesc
                    {
                        HandleKind = ExternalGpuHandleKind.DmaBufFd,
                        Handle = exported.Fd,
                        Width = exported.Width,
                        Height = exported.Height,
                        Format = ExternalGpuPixelFormat.Rgba8Unorm,
                        MemoryOffset = exported.Offset,
                        RowPitch = exported.Stride,
                        DrmFormatModifier = exported.Modifier,
                        TopLeftOrigin = false,
                        IsPremultiplied = true,
                        OwnsHandle = false
                    });
                    _importedGenerations[slot] = exported.Generation;
                }

                imported = _importedTextures[slot]!;
            }

            var sync = new ExternalGpuFrameSync { Kind = ExternalGpuSyncKind.ImplicitSameQueue };
            surface.Present(imported, in sync);
            _failureTracker.ReportSuccess();

            if (!_presentationNotified)
            {
                _presentationNotified = true;
                FramePresented?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception exception)
        {
            Trace.TraceError("FrameFlux AwAUI Linux DMA-BUF GPU composition failed: {0}", exception);
            lock (_stateSync)
            {
                if (_surface is { IsDisposed: false })
                {
                    _surface.Clear();
                }

                DisposeImportedTexturesLocked();
            }

            _presentationNotified = false;
            PresentationFailed?.Invoke(this, _failureTracker.Register(exception));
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

    private void DisposeImportedTexturesLocked()
    {
        for (var i = 0; i < _importedTextures.Length; i++)
        {
            _importedTextures[i]?.Dispose();
            _importedTextures[i] = null;
            _importedGenerations[i] = 0;
        }
    }

    private static PlatformCapabilities ProbePlatformCapabilities()
    {
        if (!OperatingSystem.IsLinux())
        {
            return default;
        }

        IntPtr display = IntPtr.Zero;
        try
        {
            if (!NativeLibrary.TryLoad("libEGL.so.1", out _) ||
                !NativeLibrary.TryLoad("libGLESv2.so.2", out _))
            {
                return default;
            }

            display = OffscreenDmaBufConverter.AcquireDmaBufCapableDisplay(out var supportsImport);
            return display != IntPtr.Zero
                ? new PlatformCapabilities(ExportSupported: true, ImportSupported: supportsImport)
                : default;
        }
        catch
        {
            return default;
        }
        finally
        {
            if (display != IntPtr.Zero)
            {
                try
                {
                    OffscreenDmaBufConverter.EglTerminate(display);
                }
                catch
                {
                }
            }
        }
    }

    private readonly record struct ExportedDmaBufSlot(
        int SlotIndex,
        int Fd,
        int Width,
        int Height,
        int Stride,
        int Offset,
        ulong Modifier,
        long Generation);

    private sealed unsafe class OffscreenDmaBufConverter : ILinuxDmaBufGlApi, IDisposable
    {
        private const int EglPlatformDeviceExt = 0x313F;
        private const int EglPlatformSurfacelessMesa = 0x31DD;
        private const int EglNone = 0x3038;
        private const int EglRedSize = 0x3024;
        private const int EglGreenSize = 0x3023;
        private const int EglBlueSize = 0x3022;
        private const int EglAlphaSize = 0x3021;
        private const int EglRenderableType = 0x3040;
        private const int EglOpenGlEs3Bit = 0x0040;
        private const int EglContextClientVersion = 0x3098;
        private const int EglOpenGlEsApi = 0x30A0;
        private const int EglGlTexture2DKhr = 0x30B1;
        private const int GlFramebuffer = 0x8D40;
        private const int GlColorAttachment0 = 0x8CE0;
        private const int GlFramebufferComplete = 0x8CD5;
        private const int GlTexture2D = 0x0DE1;
        private const int GlRgba = 0x1908;
        private const int GlRgba8 = 0x8058;
        private const int GlRed = 0x1903;
        private const int GlR8 = 0x8229;
        private const int GlRg = 0x8227;
        private const int GlRg8 = 0x822B;
        private const int GlUnsignedByte = 0x1401;
        private const int GlUnpackRowLength = 0x0CF2;
        private const int GlUnpackAlignment = 0x0CF5;
        private const int GlLinear = 0x2601;
        private const int GlClampToEdge = 0x812F;
        private const int GlTextureMinFilter = 0x2801;
        private const int GlTextureMagFilter = 0x2800;
        private const int GlTextureWrapS = 0x2802;
        private const int GlTextureWrapT = 0x2803;
        private const int GlTexture0 = 0x84C0;
        private const int GlArrayBuffer = 0x8892;
        private const int GlStaticDraw = 0x88E4;
        private const int GlFloat = 0x1406;
        private const int GlTriangles = 0x0004;
        private const int GlVertexShader = 0x8B31;
        private const int GlFragmentShader = 0x8B30;
        private const int GlCompileStatus = 0x8B81;
        private const int GlLinkStatus = 0x8B82;

        private readonly IntPtr _eglDisplay;
        private readonly IntPtr _eglContext;
        private readonly EglCreateImageDelegate _createImage;
        private readonly EglDestroyImageDelegate _destroyImage;
        private readonly EglExportDmaBufImageQueryMesaDelegate _exportQuery;
        private readonly EglExportDmaBufImageMesaDelegate _exportImage;
        private readonly LinuxDmaBufEglBridge? _bridge;

        private readonly int[] _fbos = new int[2];
        private readonly int[] _textures = new int[2];
        private readonly IntPtr[] _eglImages = new IntPtr[2];
        private readonly int[] _fds = [-1, -1];
        private readonly int[] _strides = new int[2];
        private readonly int[] _offsets = new int[2];
        private readonly ulong[] _modifiers = new ulong[2];
        private readonly long[] _generations = new long[2];

        private int _vertexShader;
        private int _nv12FragmentShader;
        private int _yuv420pFragmentShader;
        private int _bgraFragmentShader;
        private int _nv12Program;
        private int _yuv420pProgram;
        private int _bgraProgram;
        private int _vertexBuffer;
        private int _uNv12TextureY;
        private int _uNv12TextureUv;
        private int _uYuv420pTextureY;
        private int _uYuv420pTextureU;
        private int _uYuv420pTextureV;
        private int _uBgraTexture;

        private int _cpuTexY;
        private int _cpuTexUv;
        private int _cpuTexU;
        private int _cpuTexV;
        private int _cpuTexBgra;
        private int _cpuYWidth;
        private int _cpuYHeight;
        private int _cpuUvWidth;
        private int _cpuUvHeight;
        private int _cpuChromaWidth;
        private int _cpuChromaHeight;
        private int _cpuBgraWidth;
        private int _cpuBgraHeight;

        private int _slotWidth;
        private int _slotHeight;
        private int _nextSlot;
        private long _generationCounter;
        private bool _disposed;

        internal OffscreenDmaBufConverter()
        {
            _eglDisplay = AcquireDmaBufCapableDisplay(out var supportsImport);
            if (_eglDisplay == IntPtr.Zero)
            {
                throw new PlatformNotSupportedException("Unable to initialize an EGL display with DMA-BUF export support.");
            }

            if (EglBindApi(EglOpenGlEsApi) == 0)
            {
                throw new PlatformNotSupportedException("Unable to bind OpenGL ES API for Linux DMA-BUF conversion.");
            }

            int[] configAttribs =
            [
                EglRedSize, 8,
                EglGreenSize, 8,
                EglBlueSize, 8,
                EglAlphaSize, 8,
                EglRenderableType, EglOpenGlEs3Bit,
                EglNone
            ];
            if (EglChooseConfig(_eglDisplay, configAttribs, out var config, 1, out var numConfigs) == 0 ||
                numConfigs == 0)
            {
                throw new PlatformNotSupportedException("Unable to choose an EGL ES 3 config for offscreen conversion.");
            }

            int[] contextAttribs = [EglContextClientVersion, 3, EglNone];
            _eglContext = EglCreateContext(_eglDisplay, config, IntPtr.Zero, contextAttribs);
            if (_eglContext == IntPtr.Zero)
            {
                throw new PlatformNotSupportedException("Unable to create surfaceless EGL ES 3 context.");
            }

            _createImage = LoadEgl<EglCreateImageDelegate>("eglCreateImageKHR");
            _destroyImage = LoadEgl<EglDestroyImageDelegate>("eglDestroyImageKHR");
            _exportQuery = LoadEgl<EglExportDmaBufImageQueryMesaDelegate>("eglExportDMABUFImageQueryMESA");
            _exportImage = LoadEgl<EglExportDmaBufImageMesaDelegate>("eglExportDMABUFImageMESA");

            using var scope = MakeCurrentScope();
            if (supportsImport)
            {
                _bridge = new LinuxDmaBufEglBridge(this, _eglDisplay);
            }

            InitializeShaders();
        }

        internal ExportedDmaBufSlot ConvertDmaBuf(
            int sourceWidth,
            int sourceHeight,
            int outputWidth,
            int outputHeight,
            MediaDmaBufFrameBuffer dmaBuf)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_bridge is null)
            {
                throw new PlatformNotSupportedException(
                    "The active Linux EGL display does not support DMA-BUF image import.");
            }

            using var scope = MakeCurrentScope();
            var slot = BeginSlotRender(outputWidth, outputHeight);

            _bridge.Import(sourceWidth, sourceHeight, dmaBuf);
            DrawNv12(_bridge.TextureY, _bridge.TextureUv);

            return FinishSlotRender(slot, outputWidth, outputHeight);
        }

        internal ExportedDmaBufSlot ConvertCpuFrame(
            int sourceWidth,
            int sourceHeight,
            int outputWidth,
            int outputHeight,
            MediaPixelFormat pixelFormat,
            MediaCpuFrameBuffer cpuBuffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var scope = MakeCurrentScope();
            var slot = BeginSlotRender(outputWidth, outputHeight);

            switch (pixelFormat)
            {
                case MediaPixelFormat.Nv12:
                {
                    if (cpuBuffer.Plane0 == IntPtr.Zero || cpuBuffer.Plane1 == IntPtr.Zero ||
                        cpuBuffer.Plane0Stride < sourceWidth || cpuBuffer.Plane1Stride < ((sourceWidth + 1) / 2) * 2)
                    {
                        throw new InvalidOperationException("Invalid CPU NV12 frame buffer for Linux GPU upload.");
                    }

                    var uvWidth = (sourceWidth + 1) / 2;
                    var uvHeight = (sourceHeight + 1) / 2;
                    UploadPlaneTexture(ref _cpuTexY, ref _cpuYWidth, ref _cpuYHeight, GlR8, GlRed, sourceWidth, sourceHeight, cpuBuffer.Plane0Stride, 1, cpuBuffer.Plane0);
                    UploadPlaneTexture(ref _cpuTexUv, ref _cpuUvWidth, ref _cpuUvHeight, GlRg8, GlRg, uvWidth, uvHeight, cpuBuffer.Plane1Stride, 2, cpuBuffer.Plane1);
                    DrawNv12(_cpuTexY, _cpuTexUv);
                    break;
                }

                case MediaPixelFormat.Yuv420P:
                {
                    var chromaWidth = (sourceWidth + 1) / 2;
                    var chromaHeight = (sourceHeight + 1) / 2;
                    if (cpuBuffer.Plane0 == IntPtr.Zero || cpuBuffer.Plane1 == IntPtr.Zero || cpuBuffer.Plane2 == IntPtr.Zero ||
                        cpuBuffer.Plane0Stride < sourceWidth || cpuBuffer.Plane1Stride < chromaWidth || cpuBuffer.Plane2Stride < chromaWidth)
                    {
                        throw new InvalidOperationException("Invalid CPU YUV420P frame buffer for Linux GPU upload.");
                    }

                    UploadPlaneTexture(ref _cpuTexY, ref _cpuYWidth, ref _cpuYHeight, GlR8, GlRed, sourceWidth, sourceHeight, cpuBuffer.Plane0Stride, 1, cpuBuffer.Plane0);
                    var chromaW1 = _cpuChromaWidth;
                    var chromaH1 = _cpuChromaHeight;
                    UploadPlaneTexture(ref _cpuTexU, ref chromaW1, ref chromaH1, GlR8, GlRed, chromaWidth, chromaHeight, cpuBuffer.Plane1Stride, 1, cpuBuffer.Plane1);
                    UploadPlaneTexture(ref _cpuTexV, ref _cpuChromaWidth, ref _cpuChromaHeight, GlR8, GlRed, chromaWidth, chromaHeight, cpuBuffer.Plane2Stride, 1, cpuBuffer.Plane2);
                    DrawYuv420P(_cpuTexY, _cpuTexU, _cpuTexV);
                    break;
                }

                case MediaPixelFormat.Bgra32:
                {
                    if (cpuBuffer.Plane0 == IntPtr.Zero || cpuBuffer.Plane0Stride < sourceWidth * 4)
                    {
                        throw new InvalidOperationException("Invalid CPU BGRA32 frame buffer for Linux GPU upload.");
                    }

                    UploadPlaneTexture(ref _cpuTexBgra, ref _cpuBgraWidth, ref _cpuBgraHeight, GlRgba8, GlRgba, sourceWidth, sourceHeight, cpuBuffer.Plane0Stride, 4, cpuBuffer.Plane0);
                    DrawBgra(_cpuTexBgra);
                    break;
                }

                default:
                    throw new NotSupportedException($"Unsupported CPU pixel format for Linux GPU composition: {pixelFormat}.");
            }

            return FinishSlotRender(slot, outputWidth, outputHeight);
        }

        public IntPtr GetProcAddress(string name) => EglGetProcAddress(name);

        public int GenTexture()
        {
            int texture = 0;
            GlGenTextures(1, &texture);
            return texture;
        }

        public void DeleteTexture(int texture) => GlDeleteTextures(1, &texture);

        public void BindTexture(int target, int texture) => GlBindTexture(target, texture);

        public void TexParameteri(int target, int name, int value) => GlTexParameteri(target, name, value);

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                if (_eglDisplay != IntPtr.Zero && _eglContext != IntPtr.Zero)
                {
                    using var scope = MakeCurrentScope();
                    ReleaseSlots();
                    ReleaseCpuTextures();
                    _bridge?.Release();
                    if (_vertexBuffer != 0)
                    {
                        var vb = _vertexBuffer;
                        GlDeleteBuffers(1, &vb);
                        _vertexBuffer = 0;
                    }

                    DeleteProgram(ref _nv12Program);
                    DeleteProgram(ref _yuv420pProgram);
                    DeleteProgram(ref _bgraProgram);
                    DeleteShader(ref _vertexShader);
                    DeleteShader(ref _nv12FragmentShader);
                    DeleteShader(ref _yuv420pFragmentShader);
                    DeleteShader(ref _bgraFragmentShader);
                }
            }
            catch
            {
            }

            if (_eglDisplay != IntPtr.Zero)
            {
                if (_eglContext != IntPtr.Zero)
                {
                    EglDestroyContext(_eglDisplay, _eglContext);
                }

                EglTerminate(_eglDisplay);
            }
        }

        private int BeginSlotRender(int outputWidth, int outputHeight)
        {
            if (_slotWidth != outputWidth || _slotHeight != outputHeight)
            {
                RebuildSlots(outputWidth, outputHeight);
            }

            var slot = _nextSlot;
            _nextSlot = slot ^ 1;

            GlBindFramebuffer(GlFramebuffer, _fbos[slot]);
            GlViewport(0, 0, outputWidth, outputHeight);
            return slot;
        }

        private ExportedDmaBufSlot FinishSlotRender(int slot, int outputWidth, int outputHeight)
        {
            GlBindFramebuffer(GlFramebuffer, 0);
            GlFinish();

            return new ExportedDmaBufSlot(
                slot,
                _fds[slot],
                outputWidth,
                outputHeight,
                _strides[slot],
                _offsets[slot],
                _modifiers[slot],
                _generations[slot]);
        }

        private void BindFullscreenQuad()
        {
            GlBindBuffer(GlArrayBuffer, _vertexBuffer);
            GlEnableVertexAttribArray(0);
            GlVertexAttribPointer(0, 2, GlFloat, 0, sizeof(float) * 4, IntPtr.Zero);
            GlEnableVertexAttribArray(1);
            GlVertexAttribPointer(1, 2, GlFloat, 0, sizeof(float) * 4, (IntPtr)(sizeof(float) * 2));
        }

        private void DrawNv12(int textureY, int textureUv)
        {
            GlUseProgram(_nv12Program);
            BindFullscreenQuad();

            GlActiveTexture(GlTexture0);
            GlBindTexture(GlTexture2D, textureY);
            GlUniform1i(_uNv12TextureY, 0);

            GlActiveTexture(GlTexture0 + 1);
            GlBindTexture(GlTexture2D, textureUv);
            GlUniform1i(_uNv12TextureUv, 1);

            GlDrawArrays(GlTriangles, 0, 6);
        }

        private void DrawYuv420P(int textureY, int textureU, int textureV)
        {
            GlUseProgram(_yuv420pProgram);
            BindFullscreenQuad();

            GlActiveTexture(GlTexture0);
            GlBindTexture(GlTexture2D, textureY);
            GlUniform1i(_uYuv420pTextureY, 0);

            GlActiveTexture(GlTexture0 + 1);
            GlBindTexture(GlTexture2D, textureU);
            GlUniform1i(_uYuv420pTextureU, 1);

            GlActiveTexture(GlTexture0 + 2);
            GlBindTexture(GlTexture2D, textureV);
            GlUniform1i(_uYuv420pTextureV, 2);

            GlDrawArrays(GlTriangles, 0, 6);
        }

        private void DrawBgra(int textureBgra)
        {
            GlUseProgram(_bgraProgram);
            BindFullscreenQuad();

            GlActiveTexture(GlTexture0);
            GlBindTexture(GlTexture2D, textureBgra);
            GlUniform1i(_uBgraTexture, 0);

            GlDrawArrays(GlTriangles, 0, 6);
        }

        private void UploadPlaneTexture(
            ref int texture,
            ref int currentWidth,
            ref int currentHeight,
            int internalFormat,
            int format,
            int width,
            int height,
            int strideBytes,
            int bytesPerPixel,
            IntPtr data)
        {
            var needsAllocate = texture == 0 || currentWidth != width || currentHeight != height;
            if (texture == 0)
            {
                texture = GenTexture();
                GlBindTexture(GlTexture2D, texture);
                GlTexParameteri(GlTexture2D, GlTextureMinFilter, GlLinear);
                GlTexParameteri(GlTexture2D, GlTextureMagFilter, GlLinear);
                GlTexParameteri(GlTexture2D, GlTextureWrapS, GlClampToEdge);
                GlTexParameteri(GlTexture2D, GlTextureWrapT, GlClampToEdge);
            }
            else
            {
                GlBindTexture(GlTexture2D, texture);
            }

            var rowPixels = strideBytes / bytesPerPixel;
            GlPixelStorei(GlUnpackAlignment, 1);
            GlPixelStorei(GlUnpackRowLength, rowPixels == width ? 0 : rowPixels);

            if (needsAllocate)
            {
                GlTexImage2D(GlTexture2D, 0, internalFormat, width, height, 0, format, GlUnsignedByte, data);
                currentWidth = width;
                currentHeight = height;
            }
            else
            {
                GlTexSubImage2D(GlTexture2D, 0, 0, 0, width, height, format, GlUnsignedByte, data);
            }

            GlPixelStorei(GlUnpackRowLength, 0);
            GlPixelStorei(GlUnpackAlignment, 4);
            GlBindTexture(GlTexture2D, 0);
        }

        private void ReleaseCpuTextures()
        {
            ReleaseTexture(ref _cpuTexY, ref _cpuYWidth, ref _cpuYHeight);
            ReleaseTexture(ref _cpuTexUv, ref _cpuUvWidth, ref _cpuUvHeight);
            if (_cpuTexU != 0)
            {
                DeleteTexture(_cpuTexU);
                _cpuTexU = 0;
            }

            ReleaseTexture(ref _cpuTexV, ref _cpuChromaWidth, ref _cpuChromaHeight);
            ReleaseTexture(ref _cpuTexBgra, ref _cpuBgraWidth, ref _cpuBgraHeight);
        }

        private void ReleaseTexture(ref int texture, ref int width, ref int height)
        {
            if (texture != 0)
            {
                DeleteTexture(texture);
                texture = 0;
            }

            width = 0;
            height = 0;
        }

        private static void DeleteProgram(ref int program)
        {
            if (program != 0)
            {
                GlDeleteProgram(program);
                program = 0;
            }
        }

        private static void DeleteShader(ref int shader)
        {
            if (shader != 0)
            {
                GlDeleteShader(shader);
                shader = 0;
            }
        }

        private void InitializeShaders()
        {
            const string vs = """
                #version 300 es
                in vec2 aPosition;
                in vec2 aTexCoord;
                out vec2 vTexCoord;
                void main() {
                    gl_Position = vec4(aPosition, 0.0, 1.0);
                    vTexCoord = aTexCoord;
                }
                """;
            const string nv12Fs = """
                #version 300 es
                precision mediump float;
                uniform sampler2D uTextureY;
                uniform sampler2D uTextureUv;
                in vec2 vTexCoord;
                out vec4 fragColor;
                void main() {
                    float y = texture(uTextureY, vTexCoord).r;
                    vec2 uv = texture(uTextureUv, vTexCoord).rg - vec2(0.5, 0.5);
                    float yScaled = max(0.0, y - 0.0627451) * 1.16438356;
                    float r = yScaled + 1.59602678 * uv.y;
                    float g = yScaled - 0.39176229 * uv.x - 0.81296764 * uv.y;
                    float b = yScaled + 2.01723214 * uv.x;
                    fragColor = vec4(clamp(vec3(r, g, b), 0.0, 1.0), 1.0);
                }
                """;
            const string yuv420pFs = """
                #version 300 es
                precision mediump float;
                uniform sampler2D uTextureY;
                uniform sampler2D uTextureU;
                uniform sampler2D uTextureV;
                in vec2 vTexCoord;
                out vec4 fragColor;
                void main() {
                    float y = texture(uTextureY, vTexCoord).r;
                    float u = texture(uTextureU, vTexCoord).r - 0.5;
                    float v = texture(uTextureV, vTexCoord).r - 0.5;
                    float yScaled = max(0.0, y - 0.0627451) * 1.16438356;
                    float r = yScaled + 1.59602678 * v;
                    float g = yScaled - 0.39176229 * u - 0.81296764 * v;
                    float b = yScaled + 2.01723214 * u;
                    fragColor = vec4(clamp(vec3(r, g, b), 0.0, 1.0), 1.0);
                }
                """;
            const string bgraFs = """
                #version 300 es
                precision mediump float;
                uniform sampler2D uTextureBgra;
                in vec2 vTexCoord;
                out vec4 fragColor;
                void main() {
                    vec4 sampleBgra = texture(uTextureBgra, vTexCoord);
                    fragColor = vec4(sampleBgra.b, sampleBgra.g, sampleBgra.r, 1.0);
                }
                """;

            _vertexShader = CompileShader(GlVertexShader, vs);
            _nv12FragmentShader = CompileShader(GlFragmentShader, nv12Fs);
            _yuv420pFragmentShader = CompileShader(GlFragmentShader, yuv420pFs);
            _bgraFragmentShader = CompileShader(GlFragmentShader, bgraFs);

            _nv12Program = LinkProgram(_vertexShader, _nv12FragmentShader);
            _uNv12TextureY = GlGetUniformLocation(_nv12Program, "uTextureY");
            _uNv12TextureUv = GlGetUniformLocation(_nv12Program, "uTextureUv");

            _yuv420pProgram = LinkProgram(_vertexShader, _yuv420pFragmentShader);
            _uYuv420pTextureY = GlGetUniformLocation(_yuv420pProgram, "uTextureY");
            _uYuv420pTextureU = GlGetUniformLocation(_yuv420pProgram, "uTextureU");
            _uYuv420pTextureV = GlGetUniformLocation(_yuv420pProgram, "uTextureV");

            _bgraProgram = LinkProgram(_vertexShader, _bgraFragmentShader);
            _uBgraTexture = GlGetUniformLocation(_bgraProgram, "uTextureBgra");

            int vb = 0;
            GlGenBuffers(1, &vb);
            _vertexBuffer = vb;
            ReadOnlySpan<float> quad =
            [
                -1f, -1f, 0f, 1f,
                 1f, -1f, 1f, 1f,
                 1f,  1f, 1f, 0f,
                -1f, -1f, 0f, 1f,
                 1f,  1f, 1f, 0f,
                -1f,  1f, 0f, 0f
            ];
            GlBindBuffer(GlArrayBuffer, _vertexBuffer);
            fixed (float* ptr = quad)
            {
                GlBufferData(GlArrayBuffer, (nint)(quad.Length * sizeof(float)), ptr, GlStaticDraw);
            }
        }

        private int LinkProgram(int vertexShader, int fragmentShader)
        {
            var program = GlCreateProgram();
            GlAttachShader(program, vertexShader);
            GlAttachShader(program, fragmentShader);
            GlBindAttribLocation(program, 0, "aPosition");
            GlBindAttribLocation(program, 1, "aTexCoord");
            GlLinkProgram(program);
            var status = 0;
            GlGetProgramiv(program, GlLinkStatus, &status);
            if (status == 0)
            {
                GlDeleteProgram(program);
                throw new InvalidOperationException("Failed to link Linux DMA-BUF conversion shader.");
            }

            return program;
        }

        private void RebuildSlots(int width, int height)
        {
            ReleaseSlots();
            _slotWidth = width;
            _slotHeight = height;

            for (var i = 0; i < 2; i++)
            {
                var tex = GenTexture();
                GlBindTexture(GlTexture2D, tex);
                GlTexParameteri(GlTexture2D, GlTextureMinFilter, GlLinear);
                GlTexParameteri(GlTexture2D, GlTextureMagFilter, GlLinear);
                GlTexParameteri(GlTexture2D, GlTextureWrapS, GlClampToEdge);
                GlTexParameteri(GlTexture2D, GlTextureWrapT, GlClampToEdge);
                GlTexImage2D(GlTexture2D, 0, GlRgba, width, height, 0, GlRgba, GlUnsignedByte, IntPtr.Zero);
                GlBindTexture(GlTexture2D, 0);

                int fbo = 0;
                GlGenFramebuffers(1, &fbo);
                GlBindFramebuffer(GlFramebuffer, fbo);
                GlFramebufferTexture2D(GlFramebuffer, GlColorAttachment0, GlTexture2D, tex, 0);
                if (GlCheckFramebufferStatus(GlFramebuffer) != GlFramebufferComplete)
                {
                    GlBindFramebuffer(GlFramebuffer, 0);
                    throw new InvalidOperationException("Incomplete offscreen FBO for Linux DMA-BUF export.");
                }

                GlBindFramebuffer(GlFramebuffer, 0);

                var eglImage = _createImage(_eglDisplay, _eglContext, EglGlTexture2DKhr, (IntPtr)tex, IntPtr.Zero);
                if (eglImage == IntPtr.Zero)
                {
                    throw new InvalidOperationException(
                        $"eglCreateImageKHR(EGL_GL_TEXTURE_2D_KHR) failed (0x{EglGetError():X4}).");
                }

                int fourcc = 0;
                int numPlanes = 0;
                ulong modifier = 0;
                if (_exportQuery(_eglDisplay, eglImage, &fourcc, &numPlanes, &modifier) == 0 || numPlanes != 1)
                {
                    _destroyImage(_eglDisplay, eglImage);
                    throw new PlatformNotSupportedException(
                        $"EGL DMA-BUF export returned unsupported plane count ({numPlanes}).");
                }

                int fd = -1;
                int stride = 0;
                int offset = 0;
                if (_exportImage(_eglDisplay, eglImage, &fd, &stride, &offset) == 0 || fd < 0)
                {
                    _destroyImage(_eglDisplay, eglImage);
                    throw new InvalidOperationException(
                        $"eglExportDMABUFImageMESA failed (0x{EglGetError():X4}).");
                }

                _textures[i] = tex;
                _fbos[i] = fbo;
                _eglImages[i] = eglImage;
                _fds[i] = fd;
                _strides[i] = stride;
                _offsets[i] = offset;
                _modifiers[i] = modifier;
                _generations[i] = ++_generationCounter;
            }
        }

        private void ReleaseSlots()
        {
            for (var i = 0; i < 2; i++)
            {
                if (_fds[i] >= 0)
                {
                    PosixClose(_fds[i]);
                    _fds[i] = -1;
                }

                if (_eglImages[i] != IntPtr.Zero)
                {
                    _destroyImage(_eglDisplay, _eglImages[i]);
                    _eglImages[i] = IntPtr.Zero;
                }

                if (_fbos[i] != 0)
                {
                    var fbo = _fbos[i];
                    GlDeleteFramebuffers(1, &fbo);
                    _fbos[i] = 0;
                }

                if (_textures[i] != 0)
                {
                    DeleteTexture(_textures[i]);
                    _textures[i] = 0;
                }

                _generations[i] = 0;
            }

            _slotWidth = 0;
            _slotHeight = 0;
        }

        private int CompileShader(int type, string source)
        {
            var shader = GlCreateShader(type);
            var bytes = System.Text.Encoding.UTF8.GetBytes(source + '\0');
            fixed (byte* ptr = bytes)
            {
                var p = ptr;
                GlShaderSource(shader, 1, &p, null);
            }

            GlCompileShader(shader);
            var status = 0;
            GlGetShaderiv(shader, GlCompileStatus, &status);
            if (status == 0)
            {
                GlDeleteShader(shader);
                throw new InvalidOperationException("Failed to compile Linux DMA-BUF conversion shader.");
            }

            return shader;
        }

        private ContextRestoreScope MakeCurrentScope()
        {
            var prevDisplay = EglGetCurrentDisplay();
            var prevDraw = EglGetCurrentSurface(0x3059);
            var prevRead = EglGetCurrentSurface(0x305A);
            var prevContext = EglGetCurrentContext();
            if (EglMakeCurrent(_eglDisplay, IntPtr.Zero, IntPtr.Zero, _eglContext) == 0)
            {
                throw new InvalidOperationException(
                    $"eglMakeCurrent failed for surfaceless DMA-BUF context (0x{EglGetError():X4}).");
            }

            return new ContextRestoreScope(prevDisplay, prevDraw, prevRead, prevContext);
        }

        private readonly struct ContextRestoreScope(
            IntPtr prevDisplay,
            IntPtr prevDraw,
            IntPtr prevRead,
            IntPtr prevContext) : IDisposable
        {
            public void Dispose()
            {
                if (prevDisplay != IntPtr.Zero && prevContext != IntPtr.Zero)
                {
                    EglMakeCurrent(prevDisplay, prevDraw, prevRead, prevContext);
                }
                else
                {
                    var cur = EglGetCurrentDisplay();
                    if (cur != IntPtr.Zero)
                    {
                        EglMakeCurrent(cur, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    }
                }
            }
        }

        internal static IntPtr AcquireDmaBufCapableDisplay(out bool supportsImport)
        {
            supportsImport = false;
            if (EglGetProcAddress("eglExportDMABUFImageMESA") == IntPtr.Zero ||
                EglGetProcAddress("eglExportDMABUFImageQueryMESA") == IntPtr.Zero ||
                EglGetProcAddress("eglCreateImageKHR") == IntPtr.Zero ||
                EglGetProcAddress("eglDestroyImageKHR") == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            var getPlatformDisplayAddr = EglGetProcAddress("eglGetPlatformDisplayEXT");
            var getPlatformDisplay = getPlatformDisplayAddr != IntPtr.Zero
                ? Marshal.GetDelegateForFunctionPointer<EglGetPlatformDisplayExtDelegate>(getPlatformDisplayAddr)
                : null;

            IntPtr fallbackExportOnlyDisplay = IntPtr.Zero;

            // 1. Prefer an explicit hardware EGL device (avoids landing on llvmpipe when a real DRM GPU exists).
            var queryDevicesAddr = EglGetProcAddress("eglQueryDevicesEXT");
            if (getPlatformDisplay is not null && queryDevicesAddr != IntPtr.Zero)
            {
                var queryDevices = Marshal.GetDelegateForFunctionPointer<EglQueryDevicesExtDelegate>(queryDevicesAddr);
                IntPtr* devices = stackalloc IntPtr[8];
                if (queryDevices(8, devices, out var deviceCount) != 0 && deviceCount > 0)
                {
                    var count = Math.Min(deviceCount, 8);
                    for (var i = 0; i < count; i++)
                    {
                        var candidate = getPlatformDisplay(EglPlatformDeviceExt, devices[i], IntPtr.Zero);
                        if (TryInspectCandidateDisplay(candidate, out var hasImport))
                        {
                            if (hasImport)
                            {
                                TerminateIfNeeded(fallbackExportOnlyDisplay);
                                supportsImport = true;
                                return candidate;
                            }

                            if (fallbackExportOnlyDisplay == IntPtr.Zero)
                            {
                                fallbackExportOnlyDisplay = candidate;
                            }
                            else
                            {
                                TerminateIfNeeded(candidate);
                            }
                        }
                    }
                }
            }

            // 2. Try Mesa surfaceless platform.
            if (getPlatformDisplay is not null)
            {
                var surfaceless = getPlatformDisplay(EglPlatformSurfacelessMesa, IntPtr.Zero, IntPtr.Zero);
                if (TryInspectCandidateDisplay(surfaceless, out var hasImport))
                {
                    if (hasImport)
                    {
                        TerminateIfNeeded(fallbackExportOnlyDisplay);
                        supportsImport = true;
                        return surfaceless;
                    }

                    if (fallbackExportOnlyDisplay == IntPtr.Zero)
                    {
                        fallbackExportOnlyDisplay = surfaceless;
                    }
                    else
                    {
                        TerminateIfNeeded(surfaceless);
                    }
                }
            }

            // 3. Fall back to EGL_DEFAULT_DISPLAY.
            var defaultDisplay = EglGetDisplay(IntPtr.Zero);
            if (TryInspectCandidateDisplay(defaultDisplay, out var defaultHasImport))
            {
                if (defaultHasImport)
                {
                    TerminateIfNeeded(fallbackExportOnlyDisplay);
                    supportsImport = true;
                    return defaultDisplay;
                }

                if (fallbackExportOnlyDisplay == IntPtr.Zero)
                {
                    fallbackExportOnlyDisplay = defaultDisplay;
                }
                else
                {
                    TerminateIfNeeded(defaultDisplay);
                }
            }

            supportsImport = false;
            return fallbackExportOnlyDisplay;
        }

        private static bool TryInspectCandidateDisplay(IntPtr display, out bool supportsImport)
        {
            supportsImport = false;
            if (display == IntPtr.Zero)
            {
                return false;
            }

            if (EglInitialize(display, out _, out _) == 0)
            {
                return false;
            }

            var extensions = Marshal.PtrToStringAnsi(EglQueryString(display, 0x3055)) ?? string.Empty;
            var supportsExport =
                LinuxDmaBufEglBridge.HasExtension(extensions, "EGL_MESA_image_dma_buf_export") &&
                LinuxDmaBufEglBridge.HasExtension(extensions, "EGL_KHR_surfaceless_context");
            if (!supportsExport)
            {
                TerminateIfNeeded(display);
                return false;
            }

            supportsImport = LinuxDmaBufEglBridge.HasExtension(extensions, "EGL_EXT_image_dma_buf_import");
            return true;
        }

        private static void TerminateIfNeeded(IntPtr display)
        {
            if (display != IntPtr.Zero)
            {
                try
                {
                    EglTerminate(display);
                }
                catch
                {
                }
            }
        }

        private static T LoadEgl<T>(string name) where T : Delegate
        {
            var address = EglGetProcAddress(name);
            if (address == IntPtr.Zero)
            {
                throw new PlatformNotSupportedException($"EGL entry point '{name}' is unavailable.");
            }

            return Marshal.GetDelegateForFunctionPointer<T>(address);
        }

        [DllImport("libc", EntryPoint = "close")]
        private static extern int PosixClose(int fd);

        [DllImport("libEGL.so.1", EntryPoint = "eglGetDisplay")]
        private static extern IntPtr EglGetDisplay(IntPtr displayId);

        [DllImport("libEGL.so.1", EntryPoint = "eglInitialize")]
        internal static extern int EglInitialize(IntPtr display, out int major, out int minor);

        [DllImport("libEGL.so.1", EntryPoint = "eglTerminate")]
        internal static extern int EglTerminate(IntPtr display);

        [DllImport("libEGL.so.1", EntryPoint = "eglBindAPI")]
        private static extern int EglBindApi(int api);

        [DllImport("libEGL.so.1", EntryPoint = "eglChooseConfig")]
        private static extern int EglChooseConfig(IntPtr display, int[] attribs, out IntPtr config, int configSize, out int numConfig);

        [DllImport("libEGL.so.1", EntryPoint = "eglCreateContext")]
        private static extern IntPtr EglCreateContext(IntPtr display, IntPtr config, IntPtr shareContext, int[] attribs);

        [DllImport("libEGL.so.1", EntryPoint = "eglDestroyContext")]
        private static extern int EglDestroyContext(IntPtr display, IntPtr context);

        [DllImport("libEGL.so.1", EntryPoint = "eglMakeCurrent")]
        private static extern int EglMakeCurrent(IntPtr display, IntPtr draw, IntPtr read, IntPtr context);

        [DllImport("libEGL.so.1", EntryPoint = "eglGetCurrentDisplay")]
        private static extern IntPtr EglGetCurrentDisplay();

        [DllImport("libEGL.so.1", EntryPoint = "eglGetCurrentSurface")]
        private static extern IntPtr EglGetCurrentSurface(int readdraw);

        [DllImport("libEGL.so.1", EntryPoint = "eglGetCurrentContext")]
        private static extern IntPtr EglGetCurrentContext();

        [DllImport("libEGL.so.1", EntryPoint = "eglGetError")]
        private static extern int EglGetError();

        [DllImport("libEGL.so.1", EntryPoint = "eglQueryString")]
        internal static extern IntPtr EglQueryString(IntPtr display, int name);

        [DllImport("libEGL.so.1", EntryPoint = "eglGetProcAddress")]
        internal static extern IntPtr EglGetProcAddress([MarshalAs(UnmanagedType.LPUTF8Str)] string procname);

        [DllImport("libGLESv2.so.2", EntryPoint = "glGenTextures")]
        private static extern void GlGenTextures(int n, int* textures);

        [DllImport("libGLESv2.so.2", EntryPoint = "glDeleteTextures")]
        private static extern void GlDeleteTextures(int n, int* textures);

        [DllImport("libGLESv2.so.2", EntryPoint = "glBindTexture")]
        private static extern void GlBindTexture(int target, int texture);

        [DllImport("libGLESv2.so.2", EntryPoint = "glTexParameteri")]
        private static extern void GlTexParameteri(int target, int name, int value);

        [DllImport("libGLESv2.so.2", EntryPoint = "glPixelStorei")]
        private static extern void GlPixelStorei(int pname, int param);

        [DllImport("libGLESv2.so.2", EntryPoint = "glTexImage2D")]
        private static extern void GlTexImage2D(int target, int level, int internalFormat, int width, int height, int border, int format, int type, IntPtr pixels);

        [DllImport("libGLESv2.so.2", EntryPoint = "glTexSubImage2D")]
        private static extern void GlTexSubImage2D(int target, int level, int xoffset, int yoffset, int width, int height, int format, int type, IntPtr pixels);

        [DllImport("libGLESv2.so.2", EntryPoint = "glGenFramebuffers")]
        private static extern void GlGenFramebuffers(int n, int* framebuffers);

        [DllImport("libGLESv2.so.2", EntryPoint = "glDeleteFramebuffers")]
        private static extern void GlDeleteFramebuffers(int n, int* framebuffers);

        [DllImport("libGLESv2.so.2", EntryPoint = "glBindFramebuffer")]
        private static extern void GlBindFramebuffer(int target, int framebuffer);

        [DllImport("libGLESv2.so.2", EntryPoint = "glFramebufferTexture2D")]
        private static extern void GlFramebufferTexture2D(int target, int attachment, int textarget, int texture, int level);

        [DllImport("libGLESv2.so.2", EntryPoint = "glCheckFramebufferStatus")]
        private static extern int GlCheckFramebufferStatus(int target);

        [DllImport("libGLESv2.so.2", EntryPoint = "glViewport")]
        private static extern void GlViewport(int x, int y, int width, int height);

        [DllImport("libGLESv2.so.2", EntryPoint = "glCreateShader")]
        private static extern int GlCreateShader(int type);

        [DllImport("libGLESv2.so.2", EntryPoint = "glShaderSource")]
        private static extern void GlShaderSource(int shader, int count, byte** str, int* length);

        [DllImport("libGLESv2.so.2", EntryPoint = "glCompileShader")]
        private static extern void GlCompileShader(int shader);

        [DllImport("libGLESv2.so.2", EntryPoint = "glGetShaderiv")]
        private static extern void GlGetShaderiv(int shader, int pname, int* parameters);

        [DllImport("libGLESv2.so.2", EntryPoint = "glDeleteShader")]
        private static extern void GlDeleteShader(int shader);

        [DllImport("libGLESv2.so.2", EntryPoint = "glCreateProgram")]
        private static extern int GlCreateProgram();

        [DllImport("libGLESv2.so.2", EntryPoint = "glAttachShader")]
        private static extern void GlAttachShader(int program, int shader);

        [DllImport("libGLESv2.so.2", EntryPoint = "glBindAttribLocation")]
        private static extern void GlBindAttribLocation(int program, uint index, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

        [DllImport("libGLESv2.so.2", EntryPoint = "glLinkProgram")]
        private static extern void GlLinkProgram(int program);

        [DllImport("libGLESv2.so.2", EntryPoint = "glGetProgramiv")]
        private static extern void GlGetProgramiv(int program, int pname, int* parameters);

        [DllImport("libGLESv2.so.2", EntryPoint = "glDeleteProgram")]
        private static extern void GlDeleteProgram(int program);

        [DllImport("libGLESv2.so.2", EntryPoint = "glUseProgram")]
        private static extern void GlUseProgram(int program);

        [DllImport("libGLESv2.so.2", EntryPoint = "glGetUniformLocation")]
        private static extern int GlGetUniformLocation(int program, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

        [DllImport("libGLESv2.so.2", EntryPoint = "glUniform1i")]
        private static extern void GlUniform1i(int location, int value);

        [DllImport("libGLESv2.so.2", EntryPoint = "glActiveTexture")]
        private static extern void GlActiveTexture(int texture);

        [DllImport("libGLESv2.so.2", EntryPoint = "glGenBuffers")]
        private static extern void GlGenBuffers(int n, int* buffers);

        [DllImport("libGLESv2.so.2", EntryPoint = "glDeleteBuffers")]
        private static extern void GlDeleteBuffers(int n, int* buffers);

        [DllImport("libGLESv2.so.2", EntryPoint = "glBindBuffer")]
        private static extern void GlBindBuffer(int target, int buffer);

        [DllImport("libGLESv2.so.2", EntryPoint = "glBufferData")]
        private static extern void GlBufferData(int target, nint size, void* data, int usage);

        [DllImport("libGLESv2.so.2", EntryPoint = "glEnableVertexAttribArray")]
        private static extern void GlEnableVertexAttribArray(uint index);

        [DllImport("libGLESv2.so.2", EntryPoint = "glVertexAttribPointer")]
        private static extern void GlVertexAttribPointer(uint index, int size, int type, byte normalized, int stride, IntPtr pointer);

        [DllImport("libGLESv2.so.2", EntryPoint = "glDrawArrays")]
        private static extern void GlDrawArrays(int mode, int first, int count);

        [DllImport("libGLESv2.so.2", EntryPoint = "glFinish")]
        private static extern void GlFinish();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int EglQueryDevicesExtDelegate(int maxDevices, IntPtr* devices, out int numDevices);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr EglGetPlatformDisplayExtDelegate(int platform, IntPtr nativeDisplay, IntPtr attribList);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr EglCreateImageDelegate(IntPtr display, IntPtr context, int target, IntPtr buffer, IntPtr attribList);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int EglDestroyImageDelegate(IntPtr display, IntPtr image);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int EglExportDmaBufImageQueryMesaDelegate(IntPtr display, IntPtr image, int* fourcc, int* numPlanes, ulong* modifiers);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int EglExportDmaBufImageMesaDelegate(IntPtr display, IntPtr image, int* fds, int* strides, int* offsets);
    }
}
