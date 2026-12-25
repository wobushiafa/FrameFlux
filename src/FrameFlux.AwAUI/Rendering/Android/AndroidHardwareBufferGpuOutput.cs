using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Android.Graphics;
using Android.Views;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Graphics.Interop;
using AwAUI.Threading;
using AwAUI.UI;
using FrameFlux.FFmpeg.Android;
using FrameFlux.Presentation;

namespace FrameFlux.AwAUI.Rendering.Android;

/// <summary>
/// Android zero-copy GPU composition output for AwAUI (API 26+, compatible with both AwAUI GLES
/// and Vulkan renderers).
/// Receives MediaCodec frames on an external OES <see cref="SurfaceTexture"/> in a dedicated
/// offscreen EGL worker thread, renders with the SurfaceTexture transform matrix into a ping-pong
/// pair of RGBA8888 <c>AHardwareBuffer</c> render targets, and imports those buffers zero-copy
/// into AwAUI via <see cref="ExternalGpuHandleKind.HardwareBuffer"/>.
/// </summary>
[SupportedOSPlatform("android26.0")]
internal sealed class AndroidHardwareBufferGpuOutput :
    IAwAuiGpuCompositionMediaOutput,
    IAndroidVideoSurfaceOutput,
    IMediaVideoOutputFeatureProvider,
    IConfigurableMediaVideoOutput
{
    private const uint AhbFormatR8G8B8A8Unorm = 1;
    private const ulong AhbUsageGpuSampledImage = 1UL << 8;
    private const ulong AhbUsageGpuColorOutput = 1UL << 9;

    private const int EglNone = 0x3038;
    private const int EglRedSize = 0x3024;
    private const int EglGreenSize = 0x3023;
    private const int EglBlueSize = 0x3022;
    private const int EglAlphaSize = 0x3021;
    private const int EglSurfaceType = 0x3033;
    private const int EglPbufferBit = 0x0001;
    private const int EglRenderableType = 0x3040;
    private const int EglOpenGlEs3Bit = 0x0040;
    private const int EglWidth = 0x3057;
    private const int EglHeight = 0x3056;
    private const int EglContextClientVersion = 0x3098;
    private const int EglNativeBufferAndroid = 0x3140;
    private const int EglImagePreservedKhr = 0x30D2;
    private const int EglTrue = 1;

    private const int GlTexture2D = 0x0DE1;
    private const int GlTextureExternalOes = 0x8D65;
    private const int GlTextureMinFilter = 0x2801;
    private const int GlTextureMagFilter = 0x2800;
    private const int GlTextureWrapS = 0x2802;
    private const int GlTextureWrapT = 0x2803;
    private const int GlLinear = 0x2601;
    private const int GlClampToEdge = 0x812F;
    private const int GlTexture0 = 0x84C0;
    private const int GlFramebuffer = 0x8D40;
    private const int GlColorAttachment0 = 0x8CE0;
    private const int GlFramebufferComplete = 0x8CD5;
    private const int GlArrayBuffer = 0x8892;
    private const int GlStaticDraw = 0x88E4;
    private const int GlFloat = 0x1406;
    private const int GlTriangles = 0x0004;
    private const int GlVertexShader = 0x8B31;
    private const int GlFragmentShader = 0x8B30;
    private const int GlCompileStatus = 0x8B81;
    private const int GlLinkStatus = 0x8B82;

    private readonly object _sync = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly ManualResetEventSlim _surfaceReady = new(false);
    private readonly MediaPresentationFailureTracker _failureTracker = new(maximumAttempts: 1);
    private readonly MediaCompositionOutputSizePolicy _sizePolicy = new();
    private readonly float[] _transformMatrix = new float[16];

    private Thread? _workerThread;
    private MediaVideoOptions _videoOptions = new();
    private MediaVideoStretch _stretch = MediaVideoStretch.Uniform;
    private GpuSurface? _surface;
    private GpuInteropFeature? _interop;
    private IDispatcher? _dispatcher;
    private PixelSize _viewportPixelSize;

    private SurfaceTexture? _surfaceTexture;
    private FrameListener? _frameListener;
    private global::Android.Views.Surface? _decoderSurface;
    private Exception? _surfaceFailure;

    private readonly IntPtr[] _hardwareBuffers = new IntPtr[2];
    private readonly IntPtr[] _eglImages = new IntPtr[2];
    private readonly int[] _slotTextures = new int[2];
    private readonly int[] _slotFbos = new int[2];
    private readonly ImportedGpuTexture?[] _importedTextures = new ImportedGpuTexture?[2];
    private readonly long[] _slotGenerations = new long[2];

    private int _sourceWidth;
    private int _sourceHeight;
    private int _slotWidth;
    private int _slotHeight;
    private int _nextSlot;
    private long _generationCounter;
    private int _frameAvailable;
    private bool _needsReimport;
    private bool _clearRequested;
    private bool _releaseRequested;
    private TaskCompletionSource<object?>? _releaseCompletion;
    private bool _presentationNotified;
    private bool _stopWorker;
    private bool _disposed;

    internal static bool IsPlatformSupported =>
        OperatingSystem.IsAndroidVersionAtLeast(26);

    public MediaFrameStorageKind PreferredFrameStorage => MediaFrameStorageKind.CpuMemory;

    public MediaVideoStretch Stretch
    {
        get => _stretch;
        set => _stretch = value;
    }

    public event EventHandler? FramePresented;

    public event Action<object?, MediaPresentationFailure>? PresentationFailed;

    public bool Supports(MediaFrameStorageKind storageKind, MediaPixelFormat pixelFormat) => false;

    public bool TryPresent(IMediaFrameLease frame) => false;

    public object? GetVideoOutputFeature(Type featureType)
    {
        ArgumentNullException.ThrowIfNull(featureType);
        return featureType.IsInstanceOfType(this) ? this : null;
    }

    public void ConfigureVideoOptions(MediaVideoOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (_sync)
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
            if (handles[i] == ExternalGpuHandleKind.HardwareBuffer)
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
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            if (!ReferenceEquals(_interop, interop))
            {
                _needsReimport = true;
            }

            _surface = surface;
            _interop = interop;
            _dispatcher = dispatcher;
            _viewportPixelSize = pixelSize;
        }

        _signal.Set();
    }

    public void UpdateViewportSize(PixelSize pixelSize)
    {
        lock (_sync)
        {
            _viewportPixelSize = pixelSize;
        }
    }

    public void OnResourcesInvalidated()
    {
        lock (_sync)
        {
            _needsReimport = true;
            if (_surface is { IsDisposed: false })
            {
                _surface.Clear();
            }
        }

        _signal.Set();
    }

    public void OnContextLost()
    {
        lock (_sync)
        {
            if (_surface is { IsDisposed: false })
            {
                _surface.Clear();
            }
        }

        ReportFailure(new GpuInteropException("AwAUI Android GPU interop context was lost."));
    }

    public void DetachGpuViewport()
    {
        lock (_sync)
        {
            if (_surface is { IsDisposed: false })
            {
                _surface.Clear();
            }

            _surface = null;
            _interop = null;
            _dispatcher = null;
            _needsReimport = true;
        }

        _signal.Set();
    }

    public global::Android.Views.Surface AcquireDecoderSurface(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_sync)
        {
            if (_decoderSurface?.IsValid == true)
            {
                return _decoderSurface;
            }

            _surfaceFailure = null;
            _releaseRequested = false;
            _surfaceReady.Reset();
            EnsureWorkerStartedLocked();
        }

        _signal.Set();
        _surfaceReady.Wait(cancellationToken);

        lock (_sync)
        {
            if (_surfaceFailure is not null)
            {
                throw new PlatformNotSupportedException(
                    "The AwAUI Android HardwareBuffer GPU surface is unavailable.",
                    _surfaceFailure);
            }

            return _decoderSurface ?? throw new PlatformNotSupportedException(
                "The AwAUI Android HardwareBuffer GPU surface was not created.");
        }
    }

    public void SetDecodedVideoSize(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        lock (_sync)
        {
            if (_sourceWidth == width && _sourceHeight == height)
            {
                return;
            }

            _sourceWidth = width;
            _sourceHeight = height;
            _surfaceTexture?.SetDefaultBufferSize(width, height);
        }

        _signal.Set();
    }

    public void Clear()
    {
        _failureTracker.Reset();
        _sizePolicy.Reset();
        lock (_sync)
        {
            _clearRequested = true;
            _presentationNotified = false;
            if (_surface is { IsDisposed: false })
            {
                _surface.Clear();
            }
        }

        _signal.Set();
    }

    public ValueTask ReleaseResourcesAsync()
    {
        TaskCompletionSource<object?>? completion;
        lock (_sync)
        {
            if (_disposed || _workerThread is null)
            {
                return ValueTask.CompletedTask;
            }

            completion = _releaseCompletion ??= new TaskCompletionSource<object?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _releaseRequested = true;
            _surfaceReady.Reset();
        }

        _signal.Set();
        return new ValueTask(completion.Task);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        Thread? worker;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _stopWorker = true;
            worker = _workerThread;
            _surfaceReady.Set();
        }

        _signal.Set();
        if (worker is not null && worker.IsAlive)
        {
            await Task.Run(() => worker.Join(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
        }

        _signal.Dispose();
        _surfaceReady.Dispose();
    }

    private void EnsureWorkerStartedLocked()
    {
        if (_workerThread is not null)
        {
            return;
        }

        _workerThread = new Thread(WorkerLoop)
        {
            Name = "FrameFlux.AwAUI.AndroidGpu",
            IsBackground = true
        };
        _workerThread.Start();
    }

    private unsafe void WorkerLoop()
    {
        IntPtr eglDisplay = IntPtr.Zero;
        IntPtr eglSurface = IntPtr.Zero;
        IntPtr eglContext = IntPtr.Zero;
        EglGetNativeClientBufferAndroidDelegate? getNativeClientBuffer = null;
        EglCreateImageDelegate? createImage = null;
        EglDestroyImageDelegate? destroyImage = null;
        GlEglImageTargetTexture2DDelegate? imageTargetTexture = null;
        int oesTexture = 0;
        int program = 0;
        int vertexShader = 0;
        int fragmentShader = 0;
        int vertexBuffer = 0;
        int uTexture = -1;
        int uTransform = -1;

        try
        {
            eglDisplay = EglGetDisplay(IntPtr.Zero);
            if (eglDisplay == IntPtr.Zero || EglInitialize(eglDisplay, out _, out _) == 0)
            {
                throw new PlatformNotSupportedException("Unable to initialize Android EGL display.");
            }

            int[] configAttribs =
            [
                EglRedSize, 8,
                EglGreenSize, 8,
                EglBlueSize, 8,
                EglAlphaSize, 8,
                EglSurfaceType, EglPbufferBit,
                EglRenderableType, EglOpenGlEs3Bit,
                EglNone
            ];
            if (EglChooseConfig(eglDisplay, configAttribs, out var config, 1, out var numConfigs) == 0 || numConfigs == 0)
            {
                throw new PlatformNotSupportedException("Unable to choose Android EGL ES 3 pbuffer config.");
            }

            eglSurface = EglCreatePbufferSurface(eglDisplay, config, [EglWidth, 1, EglHeight, 1, EglNone]);
            eglContext = EglCreateContext(eglDisplay, config, IntPtr.Zero, [EglContextClientVersion, 3, EglNone]);
            if (eglSurface == IntPtr.Zero || eglContext == IntPtr.Zero ||
                EglMakeCurrent(eglDisplay, eglSurface, eglSurface, eglContext) == 0)
            {
                throw new PlatformNotSupportedException("Unable to activate Android offscreen EGL ES 3 context.");
            }

            getNativeClientBuffer = LoadEgl<EglGetNativeClientBufferAndroidDelegate>("eglGetNativeClientBufferANDROID");
            createImage = LoadEgl<EglCreateImageDelegate>("eglCreateImageKHR");
            destroyImage = LoadEgl<EglDestroyImageDelegate>("eglDestroyImageKHR");
            imageTargetTexture = LoadEgl<GlEglImageTargetTexture2DDelegate>("glEGLImageTargetTexture2DOES");

            InitializeOesProgram(
                out program,
                out vertexShader,
                out fragmentShader,
                out vertexBuffer,
                out uTexture,
                out uTransform);

            while (true)
            {
                _signal.WaitOne(100);

                bool stop;
                bool release;
                bool clear;
                bool needsSurface;
                lock (_sync)
                {
                    stop = _stopWorker;
                    release = _releaseRequested;
                    clear = _clearRequested;
                    _clearRequested = false;
                    needsSurface = !stop && !release && _decoderSurface is null;
                }

                if (stop)
                {
                    break;
                }

                if (release)
                {
                    ReleaseActiveResources(eglDisplay, destroyImage, ref oesTexture);
                    TaskCompletionSource<object?>? completion;
                    lock (_sync)
                    {
                        _releaseRequested = false;
                        completion = _releaseCompletion;
                        _releaseCompletion = null;
                    }

                    completion?.TrySetResult(null);
                    continue;
                }

                if (clear)
                {
                    lock (_sync)
                    {
                        if (_surface is { IsDisposed: false })
                        {
                            _surface.Clear();
                        }
                    }
                }

                if (needsSurface)
                {
                    CreateDecoderSurface(ref oesTexture);
                }

                if (Interlocked.Exchange(ref _frameAvailable, 0) != 0 && _surfaceTexture is not null)
                {
                    ProcessAvailableFrame(
                        eglDisplay,
                        getNativeClientBuffer,
                        createImage,
                        destroyImage,
                        imageTargetTexture,
                        oesTexture,
                        program,
                        vertexBuffer,
                        uTexture,
                        uTransform);
                }
            }
        }
        catch (Exception exception)
        {
            Trace.TraceError("FrameFlux AwAUI Android HardwareBuffer worker failed: {0}", exception);
            lock (_sync)
            {
                _surfaceFailure = exception;
                _surfaceReady.Set();
            }

            ReportFailure(exception);
        }
        finally
        {
            ReleaseActiveResources(eglDisplay, destroyImage, ref oesTexture);

            if (vertexBuffer != 0)
            {
                GlDeleteBuffers(1, &vertexBuffer);
            }

            if (program != 0)
            {
                GlDeleteProgram(program);
            }

            if (vertexShader != 0)
            {
                GlDeleteShader(vertexShader);
            }

            if (fragmentShader != 0)
            {
                GlDeleteShader(fragmentShader);
            }

            if (eglDisplay != IntPtr.Zero)
            {
                EglMakeCurrent(eglDisplay, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (eglContext != IntPtr.Zero)
                {
                    EglDestroyContext(eglDisplay, eglContext);
                }

                if (eglSurface != IntPtr.Zero)
                {
                    EglDestroySurface(eglDisplay, eglSurface);
                }

                EglTerminate(eglDisplay);
            }

            TaskCompletionSource<object?>? pendingRelease;
            lock (_sync)
            {
                pendingRelease = _releaseCompletion;
                _releaseCompletion = null;
                _surfaceReady.Set();
            }

            pendingRelease?.TrySetResult(null);
        }
    }

    private unsafe void CreateDecoderSurface(ref int oesTexture)
    {
        if (oesTexture == 0)
        {
            int tex = 0;
            GlGenTextures(1, &tex);
            oesTexture = tex;
            GlBindTexture(GlTextureExternalOes, oesTexture);
            GlTexParameteri(GlTextureExternalOes, GlTextureMinFilter, GlLinear);
            GlTexParameteri(GlTextureExternalOes, GlTextureMagFilter, GlLinear);
            GlTexParameteri(GlTextureExternalOes, GlTextureWrapS, GlClampToEdge);
            GlTexParameteri(GlTextureExternalOes, GlTextureWrapT, GlClampToEdge);
            GlBindTexture(GlTextureExternalOes, 0);
        }

        var st = new SurfaceTexture(oesTexture);
        var listener = new FrameListener(this);
        st.SetOnFrameAvailableListener(listener);
        if (_sourceWidth > 0 && _sourceHeight > 0)
        {
            st.SetDefaultBufferSize(_sourceWidth, _sourceHeight);
        }

        var surface = new global::Android.Views.Surface(st);
        lock (_sync)
        {
            _surfaceTexture = st;
            _frameListener = listener;
            _decoderSurface = surface;
            _surfaceFailure = null;
            _surfaceReady.Set();
        }
    }

    private unsafe void ProcessAvailableFrame(
        IntPtr eglDisplay,
        EglGetNativeClientBufferAndroidDelegate getNativeClientBuffer,
        EglCreateImageDelegate createImage,
        EglDestroyImageDelegate destroyImage,
        GlEglImageTargetTexture2DDelegate imageTargetTexture,
        int oesTexture,
        int program,
        int vertexBuffer,
        int uTexture,
        int uTransform)
    {
        _surfaceTexture!.UpdateTexImage();
        _surfaceTexture.GetTransformMatrix(_transformMatrix);

        GpuSurface? uiSurface;
        GpuInteropFeature? interop;
        int srcWidth;
        int srcHeight;
        PixelSize viewportSize;
        MediaVideoOptions options;
        bool needsReimport;

        lock (_sync)
        {
            uiSurface = _surface;
            interop = _interop;
            srcWidth = _sourceWidth;
            srcHeight = _sourceHeight;
            viewportSize = _viewportPixelSize;
            options = _videoOptions;
            needsReimport = _needsReimport;
            _needsReimport = false;
        }

        if (uiSurface is null || uiSurface.IsDisposed || interop is null || !interop.IsAvailable ||
            srcWidth <= 0 || srcHeight <= 0)
        {
            return;
        }

        var (outWidth, outHeight) = _sizePolicy.Resolve(
            srcWidth,
            srcHeight,
            viewportSize.Width,
            viewportSize.Height,
            _stretch.ToCompositionStretchKind(),
            options.ResolveCompositionScalingMode(),
            options.MaximumWidth,
            options.MaximumHeight);

        if (_slotWidth != outWidth || _slotHeight != outHeight)
        {
            ReleaseHardwareBufferSlots(eglDisplay, destroyImage);
            AllocateHardwareBufferSlots(
                eglDisplay,
                getNativeClientBuffer,
                createImage,
                imageTargetTexture,
                outWidth,
                outHeight);
            needsReimport = true;
        }

        var slot = _nextSlot;
        _nextSlot = slot ^ 1;

        GlBindFramebuffer(GlFramebuffer, _slotFbos[slot]);
        GlViewport(0, 0, outWidth, outHeight);
        GlUseProgram(program);
        GlBindBuffer(GlArrayBuffer, vertexBuffer);
        GlEnableVertexAttribArray(0);
        GlVertexAttribPointer(0, 2, GlFloat, 0, sizeof(float) * 4, IntPtr.Zero);
        GlEnableVertexAttribArray(1);
        GlVertexAttribPointer(1, 2, GlFloat, 0, sizeof(float) * 4, (IntPtr)(sizeof(float) * 2));

        GlActiveTexture(GlTexture0);
        GlBindTexture(GlTextureExternalOes, oesTexture);
        GlUniform1i(uTexture, 0);
        fixed (float* matPtr = _transformMatrix)
        {
            GlUniformMatrix4fv(uTransform, 1, 0, matPtr);
        }

        GlDrawArrays(GlTriangles, 0, 6);
        GlBindFramebuffer(GlFramebuffer, 0);
        GlFinish();

        if (needsReimport)
        {
            uiSurface.Clear();
            DisposeImportedTextures();
        }

        var imported = _importedTextures[slot];
        if (imported is null || !imported.IsValid)
        {
            imported?.Dispose();
            imported = interop.ImportTexture(new ExternalGpuTextureDesc
            {
                HandleKind = ExternalGpuHandleKind.HardwareBuffer,
                Handle = _hardwareBuffers[slot],
                Width = outWidth,
                Height = outHeight,
                Format = ExternalGpuPixelFormat.Rgba8Unorm,
                TopLeftOrigin = false,
                IsPremultiplied = true,
                OwnsHandle = false
            });
            _importedTextures[slot] = imported;
        }

        var frameSync = new ExternalGpuFrameSync { Kind = ExternalGpuSyncKind.ImplicitSameQueue };
        uiSurface.Present(imported, in frameSync);
        _failureTracker.ReportSuccess();

        if (!_presentationNotified)
        {
            _presentationNotified = true;
            var dispatcher = _dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                FramePresented?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                dispatcher.Post(() => FramePresented?.Invoke(this, EventArgs.Empty));
            }
        }
    }

    private unsafe void AllocateHardwareBufferSlots(
        IntPtr eglDisplay,
        EglGetNativeClientBufferAndroidDelegate getNativeClientBuffer,
        EglCreateImageDelegate createImage,
        GlEglImageTargetTexture2DDelegate imageTargetTexture,
        int width,
        int height)
    {
        _slotWidth = width;
        _slotHeight = height;
        var attribs = stackalloc int[3] { EglImagePreservedKhr, EglTrue, EglNone };

        for (var i = 0; i < 2; i++)
        {
            var desc = new AHardwareBufferDesc
            {
                Width = (uint)width,
                Height = (uint)height,
                Layers = 1,
                Format = AhbFormatR8G8B8A8Unorm,
                Usage = AhbUsageGpuSampledImage | AhbUsageGpuColorOutput
            };
            IntPtr ahb = IntPtr.Zero;
            var rc = AHardwareBufferAllocate(in desc, out ahb);
            if (rc != 0 || ahb == IntPtr.Zero)
            {
                throw new InvalidOperationException($"AHardwareBuffer_allocate failed (error={rc}).");
            }

            var clientBuffer = getNativeClientBuffer(ahb);
            if (clientBuffer == IntPtr.Zero)
            {
                AHardwareBufferRelease(ahb);
                throw new InvalidOperationException("eglGetNativeClientBufferANDROID returned null.");
            }

            var eglImage = createImage(eglDisplay, IntPtr.Zero, EglNativeBufferAndroid, clientBuffer, (IntPtr)attribs);
            if (eglImage == IntPtr.Zero)
            {
                AHardwareBufferRelease(ahb);
                throw new InvalidOperationException($"eglCreateImageKHR(EGL_NATIVE_BUFFER_ANDROID) failed (0x{EglGetError():X4}).");
            }

            int tex = 0;
            GlGenTextures(1, &tex);
            GlBindTexture(GlTexture2D, tex);
            imageTargetTexture(GlTexture2D, eglImage);
            GlTexParameteri(GlTexture2D, GlTextureMinFilter, GlLinear);
            GlTexParameteri(GlTexture2D, GlTextureMagFilter, GlLinear);
            GlTexParameteri(GlTexture2D, GlTextureWrapS, GlClampToEdge);
            GlTexParameteri(GlTexture2D, GlTextureWrapT, GlClampToEdge);
            GlBindTexture(GlTexture2D, 0);

            int fbo = 0;
            GlGenFramebuffers(1, &fbo);
            GlBindFramebuffer(GlFramebuffer, fbo);
            GlFramebufferTexture2D(GlFramebuffer, GlColorAttachment0, GlTexture2D, tex, 0);
            if (GlCheckFramebufferStatus(GlFramebuffer) != GlFramebufferComplete)
            {
                GlBindFramebuffer(GlFramebuffer, 0);
                throw new InvalidOperationException("Incomplete FBO for Android AHardwareBuffer render target.");
            }

            GlBindFramebuffer(GlFramebuffer, 0);

            _hardwareBuffers[i] = ahb;
            _eglImages[i] = eglImage;
            _slotTextures[i] = tex;
            _slotFbos[i] = fbo;
            _slotGenerations[i] = ++_generationCounter;
        }
    }

    private unsafe void ReleaseActiveResources(
        IntPtr eglDisplay,
        EglDestroyImageDelegate? destroyImage,
        ref int oesTexture)
    {
        lock (_sync)
        {
            if (_surface is { IsDisposed: false })
            {
                _surface.Clear();
            }
        }

        DisposeImportedTextures();
        ReleaseHardwareBufferSlots(eglDisplay, destroyImage);

        global::Android.Views.Surface? surface;
        SurfaceTexture? st;
        FrameListener? listener;
        lock (_sync)
        {
            surface = _decoderSurface;
            st = _surfaceTexture;
            listener = _frameListener;
            _decoderSurface = null;
            _surfaceTexture = null;
            _frameListener = null;
            _presentationNotified = false;
        }

        if (st is not null)
        {
            st.SetOnFrameAvailableListener(null);
        }

        surface?.Release();
        surface?.Dispose();
        st?.Release();
        st?.Dispose();
        listener?.Dispose();

        if (oesTexture != 0)
        {
            var t = oesTexture;
            GlDeleteTextures(1, &t);
            oesTexture = 0;
        }
    }

    private unsafe void ReleaseHardwareBufferSlots(IntPtr eglDisplay, EglDestroyImageDelegate? destroyImage)
    {
        for (var i = 0; i < 2; i++)
        {
            if (_slotFbos[i] != 0)
            {
                var fbo = _slotFbos[i];
                GlDeleteFramebuffers(1, &fbo);
                _slotFbos[i] = 0;
            }

            if (_slotTextures[i] != 0)
            {
                var tex = _slotTextures[i];
                GlDeleteTextures(1, &tex);
                _slotTextures[i] = 0;
            }

            if (_eglImages[i] != IntPtr.Zero && destroyImage is not null && eglDisplay != IntPtr.Zero)
            {
                destroyImage(eglDisplay, _eglImages[i]);
                _eglImages[i] = IntPtr.Zero;
            }

            if (_hardwareBuffers[i] != IntPtr.Zero)
            {
                AHardwareBufferRelease(_hardwareBuffers[i]);
                _hardwareBuffers[i] = IntPtr.Zero;
            }

            _slotGenerations[i] = 0;
        }

        _slotWidth = 0;
        _slotHeight = 0;
    }

    private void DisposeImportedTextures()
    {
        for (var i = 0; i < _importedTextures.Length; i++)
        {
            _importedTextures[i]?.Dispose();
            _importedTextures[i] = null;
        }
    }

    private unsafe void InitializeOesProgram(
        out int program,
        out int vertexShader,
        out int fragmentShader,
        out int vertexBuffer,
        out int uTexture,
        out int uTransform)
    {
        const string vs = """
            #version 300 es
            in vec2 aPosition;
            in vec2 aTexCoord;
            uniform mat4 uTransform;
            out vec2 vTexCoord;
            void main() {
                gl_Position = vec4(aPosition, 0.0, 1.0);
                vTexCoord = (uTransform * vec4(aTexCoord, 0.0, 1.0)).xy;
            }
            """;
        const string fs = """
            #version 300 es
            #extension GL_OES_EGL_image_external_essl3 : require
            precision mediump float;
            uniform samplerExternalOES uTexture;
            in vec2 vTexCoord;
            out vec4 fragColor;
            void main() {
                fragColor = vec4(texture(uTexture, vTexCoord).rgb, 1.0);
            }
            """;

        vertexShader = CompileShader(GlVertexShader, vs);
        fragmentShader = CompileShader(GlFragmentShader, fs);
        program = GlCreateProgram();
        GlAttachShader(program, vertexShader);
        GlAttachShader(program, fragmentShader);
        GlBindAttribLocation(program, 0, "aPosition");
        GlBindAttribLocation(program, 1, "aTexCoord");
        GlLinkProgram(program);
        var status = 0;
        GlGetProgramiv(program, GlLinkStatus, &status);
        if (status == 0)
        {
            throw new InvalidOperationException("Failed to link Android HardwareBuffer OES shader.");
        }

        uTexture = GlGetUniformLocation(program, "uTexture");
        uTransform = GlGetUniformLocation(program, "uTransform");

        int vb = 0;
        GlGenBuffers(1, &vb);
        vertexBuffer = vb;
        ReadOnlySpan<float> quad =
        [
            -1f, -1f, 0f, 0f,
             1f, -1f, 1f, 0f,
             1f,  1f, 1f, 1f,
            -1f, -1f, 0f, 0f,
             1f,  1f, 1f, 1f,
            -1f,  1f, 0f, 1f
        ];
        GlBindBuffer(GlArrayBuffer, vertexBuffer);
        fixed (float* ptr = quad)
        {
            GlBufferData(GlArrayBuffer, (nint)(quad.Length * sizeof(float)), ptr, GlStaticDraw);
        }
    }

    private static unsafe int CompileShader(int type, string source)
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
            throw new InvalidOperationException("Failed to compile Android HardwareBuffer OES shader.");
        }

        return shader;
    }

    private void ReportFailure(Exception exception)
    {
        if (_disposed || _failureTracker.IsExhausted)
        {
            return;
        }

        var failure = _failureTracker.Register(exception);
        var dispatcher = _dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            PresentationFailed?.Invoke(this, failure);
        }
        else
        {
            dispatcher.Post(() => PresentationFailed?.Invoke(this, failure));
        }
    }

    private void OnSurfaceTextureFrameAvailable()
    {
        Interlocked.Exchange(ref _frameAvailable, 1);
        _signal.Set();
    }

    private sealed class FrameListener(AndroidHardwareBufferGpuOutput owner)
        : Java.Lang.Object, SurfaceTexture.IOnFrameAvailableListener
    {
        public void OnFrameAvailable(SurfaceTexture? surfaceTexture) =>
            owner.OnSurfaceTextureFrameAvailable();
    }

    private static T LoadEgl<T>(string name) where T : Delegate
    {
        var address = EglGetProcAddress(name);
        if (address == IntPtr.Zero)
        {
            throw new PlatformNotSupportedException($"Android EGL entry point '{name}' is unavailable.");
        }

        return Marshal.GetDelegateForFunctionPointer<T>(address);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AHardwareBufferDesc
    {
        public uint Width;
        public uint Height;
        public uint Layers;
        public uint Format;
        public ulong Usage;
        public uint Stride;
        public uint Rfu0;
        public ulong Rfu1;
    }

    [DllImport("libandroid.so", EntryPoint = "AHardwareBuffer_allocate")]
    private static extern int AHardwareBufferAllocate(in AHardwareBufferDesc desc, out IntPtr buffer);

    [DllImport("libandroid.so", EntryPoint = "AHardwareBuffer_release")]
    private static extern void AHardwareBufferRelease(IntPtr buffer);

    [DllImport("libEGL.so", EntryPoint = "eglGetDisplay")]
    private static extern IntPtr EglGetDisplay(IntPtr displayId);

    [DllImport("libEGL.so", EntryPoint = "eglInitialize")]
    private static extern int EglInitialize(IntPtr display, out int major, out int minor);

    [DllImport("libEGL.so", EntryPoint = "eglTerminate")]
    private static extern int EglTerminate(IntPtr display);

    [DllImport("libEGL.so", EntryPoint = "eglChooseConfig")]
    private static extern int EglChooseConfig(IntPtr display, int[] attribs, out IntPtr config, int configSize, out int numConfig);

    [DllImport("libEGL.so", EntryPoint = "eglCreatePbufferSurface")]
    private static extern IntPtr EglCreatePbufferSurface(IntPtr display, IntPtr config, int[] attribs);

    [DllImport("libEGL.so", EntryPoint = "eglDestroySurface")]
    private static extern int EglDestroySurface(IntPtr display, IntPtr surface);

    [DllImport("libEGL.so", EntryPoint = "eglCreateContext")]
    private static extern IntPtr EglCreateContext(IntPtr display, IntPtr config, IntPtr shareContext, int[] attribs);

    [DllImport("libEGL.so", EntryPoint = "eglDestroyContext")]
    private static extern int EglDestroyContext(IntPtr display, IntPtr context);

    [DllImport("libEGL.so", EntryPoint = "eglMakeCurrent")]
    private static extern int EglMakeCurrent(IntPtr display, IntPtr draw, IntPtr read, IntPtr context);

    [DllImport("libEGL.so", EntryPoint = "eglGetError")]
    private static extern int EglGetError();

    [DllImport("libEGL.so", EntryPoint = "eglGetProcAddress")]
    private static extern IntPtr EglGetProcAddress([MarshalAs(UnmanagedType.LPUTF8Str)] string procname);

    [DllImport("libGLESv3.so", EntryPoint = "glGenTextures")]
    private static extern unsafe void GlGenTextures(int n, int* textures);

    [DllImport("libGLESv3.so", EntryPoint = "glDeleteTextures")]
    private static extern unsafe void GlDeleteTextures(int n, int* textures);

    [DllImport("libGLESv3.so", EntryPoint = "glBindTexture")]
    private static extern void GlBindTexture(int target, int texture);

    [DllImport("libGLESv3.so", EntryPoint = "glTexParameteri")]
    private static extern void GlTexParameteri(int target, int name, int value);

    [DllImport("libGLESv3.so", EntryPoint = "glGenFramebuffers")]
    private static extern unsafe void GlGenFramebuffers(int n, int* framebuffers);

    [DllImport("libGLESv3.so", EntryPoint = "glDeleteFramebuffers")]
    private static extern unsafe void GlDeleteFramebuffers(int n, int* framebuffers);

    [DllImport("libGLESv3.so", EntryPoint = "glBindFramebuffer")]
    private static extern void GlBindFramebuffer(int target, int framebuffer);

    [DllImport("libGLESv3.so", EntryPoint = "glFramebufferTexture2D")]
    private static extern void GlFramebufferTexture2D(int target, int attachment, int textarget, int texture, int level);

    [DllImport("libGLESv3.so", EntryPoint = "glCheckFramebufferStatus")]
    private static extern int GlCheckFramebufferStatus(int target);

    [DllImport("libGLESv3.so", EntryPoint = "glViewport")]
    private static extern void GlViewport(int x, int y, int width, int height);

    [DllImport("libGLESv3.so", EntryPoint = "glCreateShader")]
    private static extern int GlCreateShader(int type);

    [DllImport("libGLESv3.so", EntryPoint = "glShaderSource")]
    private static extern unsafe void GlShaderSource(int shader, int count, byte** str, int* length);

    [DllImport("libGLESv3.so", EntryPoint = "glCompileShader")]
    private static extern void GlCompileShader(int shader);

    [DllImport("libGLESv3.so", EntryPoint = "glGetShaderiv")]
    private static extern unsafe void GlGetShaderiv(int shader, int pname, int* parameters);

    [DllImport("libGLESv3.so", EntryPoint = "glDeleteShader")]
    private static extern void GlDeleteShader(int shader);

    [DllImport("libGLESv3.so", EntryPoint = "glCreateProgram")]
    private static extern int GlCreateProgram();

    [DllImport("libGLESv3.so", EntryPoint = "glAttachShader")]
    private static extern void GlAttachShader(int program, int shader);

    [DllImport("libGLESv3.so", EntryPoint = "glBindAttribLocation")]
    private static extern void GlBindAttribLocation(int program, uint index, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport("libGLESv3.so", EntryPoint = "glLinkProgram")]
    private static extern void GlLinkProgram(int program);

    [DllImport("libGLESv3.so", EntryPoint = "glGetProgramiv")]
    private static extern unsafe void GlGetProgramiv(int program, int pname, int* parameters);

    [DllImport("libGLESv3.so", EntryPoint = "glDeleteProgram")]
    private static extern void GlDeleteProgram(int program);

    [DllImport("libGLESv3.so", EntryPoint = "glUseProgram")]
    private static extern void GlUseProgram(int program);

    [DllImport("libGLESv3.so", EntryPoint = "glGetUniformLocation")]
    private static extern int GlGetUniformLocation(int program, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport("libGLESv3.so", EntryPoint = "glUniform1i")]
    private static extern void GlUniform1i(int location, int value);

    [DllImport("libGLESv3.so", EntryPoint = "glUniformMatrix4fv")]
    private static extern unsafe void GlUniformMatrix4fv(int location, int count, byte transpose, float* value);

    [DllImport("libGLESv3.so", EntryPoint = "glActiveTexture")]
    private static extern void GlActiveTexture(int texture);

    [DllImport("libGLESv3.so", EntryPoint = "glGenBuffers")]
    private static extern unsafe void GlGenBuffers(int n, int* buffers);

    [DllImport("libGLESv3.so", EntryPoint = "glDeleteBuffers")]
    private static extern unsafe void GlDeleteBuffers(int n, int* buffers);

    [DllImport("libGLESv3.so", EntryPoint = "glBindBuffer")]
    private static extern void GlBindBuffer(int target, int buffer);

    [DllImport("libGLESv3.so", EntryPoint = "glBufferData")]
    private static extern unsafe void GlBufferData(int target, nint size, void* data, int usage);

    [DllImport("libGLESv3.so", EntryPoint = "glEnableVertexAttribArray")]
    private static extern void GlEnableVertexAttribArray(uint index);

    [DllImport("libGLESv3.so", EntryPoint = "glVertexAttribPointer")]
    private static extern void GlVertexAttribPointer(uint index, int size, int type, byte normalized, int stride, IntPtr pointer);

    [DllImport("libGLESv3.so", EntryPoint = "glDrawArrays")]
    private static extern void GlDrawArrays(int mode, int first, int count);

    [DllImport("libGLESv3.so", EntryPoint = "glFinish")]
    private static extern void GlFinish();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr EglGetNativeClientBufferAndroidDelegate(IntPtr ahb);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr EglCreateImageDelegate(IntPtr display, IntPtr context, int target, IntPtr buffer, IntPtr attribList);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EglDestroyImageDelegate(IntPtr display, IntPtr image);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GlEglImageTargetTexture2DDelegate(int target, IntPtr image);
}
