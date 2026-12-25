using System.Runtime.InteropServices;

namespace FrameFlux.AwAUI.Rendering.Linux;

/// <summary>
/// Self-contained X11 child window + EGL/GLES3 presenter for AwAUI Linux NativeSurface mode,
/// supporting both VAAPI/V4L2 NV12/P010 DMA-BUF zero-copy import and CPU BGRA32 upload.
/// </summary>
internal sealed unsafe class LinuxX11EglPresenter : ILinuxDmaBufGlApi, IDisposable
{
    private const int EglNone = 0x3038;
    private const int EglRedSize = 0x3024;
    private const int EglGreenSize = 0x3023;
    private const int EglBlueSize = 0x3022;
    private const int EglAlphaSize = 0x3021;
    private const int EglSurfaceType = 0x3033;
    private const int EglWindowBit = 0x0004;
    private const int EglRenderableType = 0x3040;
    private const int EglNativeVisualId = 0x302E;
    private const int EglOpenGlEs3Bit = 0x0040;
    private const int EglContextClientVersion = 0x3098;
    private const int EglOpenGlEsApi = 0x30A0;
    private const long VisualIdMask = 0x1;
    private const uint InputOutput = 1;
    private const ulong CwBackPixel = 1UL << 1;
    private const ulong CwBorderPixel = 1UL << 3;
    private const ulong CwColormap = 1UL << 13;
    private const int GlArrayBuffer = 0x8892;
    private const int GlBlend = 0x0BE2;
    private const int GlOne = 1;
    private const int GlOneMinusSrcAlpha = 0x0303;
    private const int GlColorBufferBit = 0x00004000;
    private const int GlCompileStatus = 0x8B81;
    private const int GlStaticDraw = 0x88E4;
    private const int GlDynamicDraw = 0x88E8;
    private const int GlFloat = 0x1406;
    private const int GlFragmentShader = 0x8B30;
    private const int GlLinear = 0x2601;
    private const int GlLinkStatus = 0x8B82;
    private const int GlRed = 0x1903;
    private const int GlR8 = 0x8229;
    private const int GlRg = 0x8227;
    private const int GlRg8 = 0x822B;
    private const int GlRgba = 0x1908;
    private const int GlTexture0 = 0x84C0;
    private const int GlTexture2D = 0x0DE1;
    private const int GlTextureMagFilter = 0x2800;
    private const int GlTextureMinFilter = 0x2801;
    private const int GlTextureWrapS = 0x2802;
    private const int GlTextureWrapT = 0x2803;
    private const int GlClampToEdge = 0x812F;
    private const int GlTriangles = 0x0004;
    private const int GlUnpackRowLength = 0x0CF2;
    private const int GlUnpackAlignment = 0x0CF5;
    private const int GlUnsignedByte = 0x1401;
    private const int GlVertexShader = 0x8B31;

    private readonly object _glSync = new();
    private readonly float[] _vertices = new float[24];
    private bool _shareDisplayContext = true;
    private LinuxSharedX11EglDisplayPool.Lease? _sharedDisplayLease;
    private IntPtr _xDisplay;
    private IntPtr _window;
    private IntPtr _colormap;
    private IntPtr _eglDisplay;
    private IntPtr _eglContext;
    private IntPtr _eglSurface;
    private LinuxDmaBufEglBridge? _dmaBufBridge;
    private int _program;
    private int _yuv420pProgram;
    private int _cpuProgram;
    private int _overlayProgram;
    private int _vertexShader;
    private int _fragmentShader;
    private int _yuv420pFragmentShader;
    private int _cpuFragmentShader;
    private int _overlayFragmentShader;
    private int _cpuTexture;
    private int _cpuTextureWidth;
    private int _cpuTextureHeight;
    private int _cpuTexY;
    private int _cpuTexUv;
    private int _cpuTexU;
    private int _cpuTexV;
    private int _cpuYWidth;
    private int _cpuYHeight;
    private int _cpuUvWidth;
    private int _cpuUvHeight;
    private int _cpuChromaWidth;
    private int _cpuChromaHeight;
    private int _overlayTexture;
    private int _overlayTextureWidth;
    private int _overlayTextureHeight;
    private byte[]? _overlayPixels;
    private int _overlayPixelWidth;
    private int _overlayPixelHeight;
    private bool _hasOverlay;
    private bool _overlayDirty;
    private byte[]? _stagingBuffer;
    private int _vertexBuffer;
    private int _overlayVertexBuffer;
    private int _uTextureYLocation = -1;
    private int _uTextureUvLocation = -1;
    private int _uYuv420pYLocation = -1;
    private int _uYuv420pULocation = -1;
    private int _uYuv420pVLocation = -1;
    private int _uCpuTextureLocation = -1;
    private int _uOverlayTextureLocation = -1;
    private int _cachedSourceWidth;
    private int _cachedSourceHeight;
    private int _cachedTargetWidth;
    private int _cachedTargetHeight;
    private MediaVideoStretch _cachedStretch;
    private bool _verticesUploaded;
    private bool _disposed;

    internal bool ShareDisplayContext
    {
        get => _shareDisplayContext;
        set => _shareDisplayContext = value;
    }

    internal IntPtr CreateWindow(IntPtr parent)
    {
        lock (_glSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_window != IntPtr.Zero)
            {
                return _window;
            }

            return CreateWindowCore(parent);
        }
    }

    private IntPtr CreateWindowCore(IntPtr parent)
    {

        try
        {
            IntPtr config;
            int visualId;
            if (_shareDisplayContext)
            {
                _sharedDisplayLease = LinuxSharedX11EglDisplayPool.Shared.Acquire(
                    CreateSharedDisplayAndContext,
                    DestroySharedDisplayAndContext);
                var shared = _sharedDisplayLease.Resources;
                _xDisplay = shared.XDisplay;
                _eglDisplay = shared.EglDisplay;
                _eglContext = shared.EglContext;
                config = shared.EglConfig;
                visualId = shared.NativeVisualId;
            }
            else
            {
                var dedicated = CreateSharedDisplayAndContext();
                _xDisplay = dedicated.XDisplay;
                _eglDisplay = dedicated.EglDisplay;
                _eglContext = dedicated.EglContext;
                config = dedicated.EglConfig;
                visualId = dedicated.NativeVisualId;
            }

            var visualTemplate = new XVisualInfo { VisualId = (UIntPtr)(uint)visualId };
            var visualInfos = XGetVisualInfo(_xDisplay, VisualIdMask, ref visualTemplate, out var visualCount);
            if (visualInfos == IntPtr.Zero || visualCount == 0)
            {
                throw new PlatformNotSupportedException($"Unable to resolve opaque X11 visual 0x{visualId:X}.");
            }

            XVisualInfo visualInfo;
            try
            {
                visualInfo = Marshal.PtrToStructure<XVisualInfo>(visualInfos);
            }
            finally
            {
                XFree(visualInfos);
            }

            _colormap = XCreateColormap(_xDisplay, parent, visualInfo.Visual, 0);
            if (_colormap == IntPtr.Zero)
            {
                throw new InvalidOperationException("Unable to create X11 video colormap.");
            }

            var attributes = new XSetWindowAttributes
            {
                BackgroundPixel = UIntPtr.Zero,
                BorderPixel = UIntPtr.Zero,
                Colormap = _colormap
            };
            _window = XCreateWindow(
                _xDisplay,
                parent,
                0,
                0,
                1,
                1,
                0,
                visualInfo.Depth,
                InputOutput,
                visualInfo.Visual,
                (UIntPtr)(CwBackPixel | CwBorderPixel | CwColormap),
                ref attributes);
            if (_window == IntPtr.Zero)
            {
                throw new InvalidOperationException("Unable to create X11 native video child window.");
            }

            XSync(_xDisplay, false);

            _eglSurface = EglCreateWindowSurface(_eglDisplay, config, _window, [EglNone]);
            if (_eglSurface == IntPtr.Zero)
            {
                throw new InvalidOperationException($"eglCreateWindowSurface failed (0x{EglGetError():X4}).");
            }

            using var scope = MakeCurrentScope();
            InitializeGl();
            return _window;
        }
        catch
        {
            DestroyWindow();
            throw;
        }
    }

    internal void Present(
        MediaDmaBufFrameBuffer dmaBuf,
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight,
        MediaVideoStretch stretch)
    {
        lock (_glSync)
        {
            if (_disposed || _eglSurface == IntPtr.Zero)
            {
                return;
            }

            using var scope = MakeCurrentScope();
            _dmaBufBridge ??= new LinuxDmaBufEglBridge(this, _eglDisplay);
            _dmaBufBridge.Import(sourceWidth, sourceHeight, dmaBuf);

            targetWidth = Math.Max(1, targetWidth);
            targetHeight = Math.Max(1, targetHeight);
            GlViewport(0, 0, targetWidth, targetHeight);
            GlClearColor(0f, 0f, 0f, 1f);
            GlClear(GlColorBufferBit);

            UploadVertices(sourceWidth, sourceHeight, targetWidth, targetHeight, stretch);

            GlUseProgram(_program);
            GlActiveTexture(GlTexture0);
            GlBindTexture(GlTexture2D, _dmaBufBridge.TextureY);
            GlUniform1i(_uTextureYLocation, 0);

            GlActiveTexture(GlTexture0 + 1);
            GlBindTexture(GlTexture2D, _dmaBufBridge.TextureUv);
            GlUniform1i(_uTextureUvLocation, 1);

            GlDrawArrays(GlTriangles, 0, 6);
            DrawOverlayIfPresent();
            EglSwapBuffers(_eglDisplay, _eglSurface);
        }
    }

    internal void PresentCpuBgra(
        MediaCpuFrameBuffer cpuFrame,
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight,
        MediaVideoStretch stretch)
    {
        lock (_glSync)
        {
            if (_disposed || _eglSurface == IntPtr.Zero || cpuFrame.Plane0 == IntPtr.Zero)
            {
                return;
            }

            using var scope = MakeCurrentScope();
            UploadCpuBgraTexture(cpuFrame, sourceWidth, sourceHeight);

            targetWidth = Math.Max(1, targetWidth);
            targetHeight = Math.Max(1, targetHeight);
            GlViewport(0, 0, targetWidth, targetHeight);
            GlClearColor(0f, 0f, 0f, 1f);
            GlClear(GlColorBufferBit);

            UploadVertices(sourceWidth, sourceHeight, targetWidth, targetHeight, stretch);

            GlUseProgram(_cpuProgram);
            GlActiveTexture(GlTexture0);
            GlBindTexture(GlTexture2D, _cpuTexture);
            GlUniform1i(_uCpuTextureLocation, 0);

            GlDrawArrays(GlTriangles, 0, 6);
            DrawOverlayIfPresent();
            EglSwapBuffers(_eglDisplay, _eglSurface);
        }
    }

    internal void PresentCpuNv12(
        MediaCpuFrameBuffer cpuFrame,
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight,
        MediaVideoStretch stretch)
    {
        lock (_glSync)
        {
            if (_disposed || _eglSurface == IntPtr.Zero || cpuFrame.Plane0 == IntPtr.Zero || cpuFrame.Plane1 == IntPtr.Zero)
            {
                return;
            }

            using var scope = MakeCurrentScope();
            var uvWidth = (sourceWidth + 1) / 2;
            var uvHeight = (sourceHeight + 1) / 2;
            UploadPlaneTexture(ref _cpuTexY, ref _cpuYWidth, ref _cpuYHeight, GlR8, GlRed, sourceWidth, sourceHeight, cpuFrame.Plane0Stride, 1, cpuFrame.Plane0);
            UploadPlaneTexture(ref _cpuTexUv, ref _cpuUvWidth, ref _cpuUvHeight, GlRg8, GlRg, uvWidth, uvHeight, cpuFrame.Plane1Stride, 2, cpuFrame.Plane1);

            targetWidth = Math.Max(1, targetWidth);
            targetHeight = Math.Max(1, targetHeight);
            GlViewport(0, 0, targetWidth, targetHeight);
            GlClearColor(0f, 0f, 0f, 1f);
            GlClear(GlColorBufferBit);

            UploadVertices(sourceWidth, sourceHeight, targetWidth, targetHeight, stretch);

            GlUseProgram(_program);
            GlActiveTexture(GlTexture0);
            GlBindTexture(GlTexture2D, _cpuTexY);
            GlUniform1i(_uTextureYLocation, 0);

            GlActiveTexture(GlTexture0 + 1);
            GlBindTexture(GlTexture2D, _cpuTexUv);
            GlUniform1i(_uTextureUvLocation, 1);

            GlDrawArrays(GlTriangles, 0, 6);
            DrawOverlayIfPresent();
            EglSwapBuffers(_eglDisplay, _eglSurface);
        }
    }

    internal void PresentCpuYuv420P(
        MediaCpuFrameBuffer cpuFrame,
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight,
        MediaVideoStretch stretch)
    {
        lock (_glSync)
        {
            if (_disposed || _eglSurface == IntPtr.Zero ||
                cpuFrame.Plane0 == IntPtr.Zero || cpuFrame.Plane1 == IntPtr.Zero || cpuFrame.Plane2 == IntPtr.Zero)
            {
                return;
            }

            using var scope = MakeCurrentScope();
            var chromaWidth = (sourceWidth + 1) / 2;
            var chromaHeight = (sourceHeight + 1) / 2;
            UploadPlaneTexture(ref _cpuTexY, ref _cpuYWidth, ref _cpuYHeight, GlR8, GlRed, sourceWidth, sourceHeight, cpuFrame.Plane0Stride, 1, cpuFrame.Plane0);
            var uW = _cpuChromaWidth;
            var uH = _cpuChromaHeight;
            UploadPlaneTexture(ref _cpuTexU, ref uW, ref uH, GlR8, GlRed, chromaWidth, chromaHeight, cpuFrame.Plane1Stride, 1, cpuFrame.Plane1);
            UploadPlaneTexture(ref _cpuTexV, ref _cpuChromaWidth, ref _cpuChromaHeight, GlR8, GlRed, chromaWidth, chromaHeight, cpuFrame.Plane2Stride, 1, cpuFrame.Plane2);

            targetWidth = Math.Max(1, targetWidth);
            targetHeight = Math.Max(1, targetHeight);
            GlViewport(0, 0, targetWidth, targetHeight);
            GlClearColor(0f, 0f, 0f, 1f);
            GlClear(GlColorBufferBit);

            UploadVertices(sourceWidth, sourceHeight, targetWidth, targetHeight, stretch);

            GlUseProgram(_yuv420pProgram);
            GlActiveTexture(GlTexture0);
            GlBindTexture(GlTexture2D, _cpuTexY);
            GlUniform1i(_uYuv420pYLocation, 0);

            GlActiveTexture(GlTexture0 + 1);
            GlBindTexture(GlTexture2D, _cpuTexU);
            GlUniform1i(_uYuv420pULocation, 1);

            GlActiveTexture(GlTexture0 + 2);
            GlBindTexture(GlTexture2D, _cpuTexV);
            GlUniform1i(_uYuv420pVLocation, 2);

            GlDrawArrays(GlTriangles, 0, 6);
            DrawOverlayIfPresent();
            EglSwapBuffers(_eglDisplay, _eglSurface);
        }
    }

    internal void SetOverlayRgba(ReadOnlySpan<byte> premultipliedRgba, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            ClearOverlay();
            return;
        }

        var requiredBytes = checked(width * height * 4);
        if (premultipliedRgba.Length < requiredBytes)
        {
            return;
        }

        lock (_glSync)
        {
            if (_disposed)
            {
                return;
            }

            if (_overlayPixels is null || _overlayPixels.Length < requiredBytes)
            {
                _overlayPixels = new byte[requiredBytes];
            }

            premultipliedRgba.Slice(0, requiredBytes).CopyTo(_overlayPixels);
            _overlayPixelWidth = width;
            _overlayPixelHeight = height;
            _hasOverlay = true;
            _overlayDirty = true;
        }
    }

    internal void ClearOverlay()
    {
        lock (_glSync)
        {
            _hasOverlay = false;
            _overlayDirty = false;
            _overlayPixelWidth = 0;
            _overlayPixelHeight = 0;
        }
    }

    internal void Clear()
    {
        lock (_glSync)
        {
            if (_disposed || _eglSurface == IntPtr.Zero)
            {
                return;
            }

            try
            {
                using var scope = MakeCurrentScope();
                GlClearColor(0f, 0f, 0f, 1f);
                GlClear(GlColorBufferBit);
                DrawOverlayIfPresent();
                EglSwapBuffers(_eglDisplay, _eglSurface);
            }
            catch
            {
            }
        }
    }

    internal void DestroyWindow()
    {
        lock (_glSync)
        {
            DestroyWindowCore();
        }
    }

    private void DestroyWindowCore()
    {
        if (_eglDisplay != IntPtr.Zero && _eglSurface != IntPtr.Zero && _eglContext != IntPtr.Zero)
        {
            try
            {
                using var scope = MakeCurrentScope();
                ReleaseGl();
            }
            catch
            {
            }
        }

        if (_eglDisplay != IntPtr.Zero && _eglSurface != IntPtr.Zero)
        {
            EglDestroySurface(_eglDisplay, _eglSurface);
            _eglSurface = IntPtr.Zero;
        }

        if (_xDisplay != IntPtr.Zero)
        {
            if (_window != IntPtr.Zero)
            {
                XDestroyWindow(_xDisplay, _window);
                _window = IntPtr.Zero;
            }

            if (_colormap != IntPtr.Zero)
            {
                XFreeColormap(_xDisplay, _colormap);
                _colormap = IntPtr.Zero;
            }

            XFlush(_xDisplay);
        }

        if (_sharedDisplayLease is not null)
        {
            _sharedDisplayLease.Dispose();
            _sharedDisplayLease = null;
            _xDisplay = IntPtr.Zero;
            _eglDisplay = IntPtr.Zero;
            _eglContext = IntPtr.Zero;
        }
        else if (_xDisplay != IntPtr.Zero || _eglDisplay != IntPtr.Zero)
        {
            DestroySharedDisplayAndContext(new LinuxX11EglDisplayResources(_xDisplay, _eglDisplay, _eglContext, IntPtr.Zero, 0));
            _xDisplay = IntPtr.Zero;
            _eglDisplay = IntPtr.Zero;
            _eglContext = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        lock (_glSync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            DestroyWindowCore();
        }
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

    private void InitializeGl()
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
        const string yuvFs = """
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
        const string cpuFs = """
            #version 300 es
            precision mediump float;
            uniform sampler2D uTexture;
            in vec2 vTexCoord;
            out vec4 fragColor;
            void main() {
                vec4 bgra = texture(uTexture, vTexCoord);
                fragColor = vec4(bgra.b, bgra.g, bgra.r, 1.0);
            }
            """;
        const string overlayFs = """
            #version 300 es
            precision mediump float;
            uniform sampler2D uOverlayTexture;
            in vec2 vTexCoord;
            out vec4 fragColor;
            void main() {
                fragColor = texture(uOverlayTexture, vTexCoord);
            }
            """;

        _vertexShader = CompileShader(GlVertexShader, vs);
        _fragmentShader = CompileShader(GlFragmentShader, yuvFs);
        _yuv420pFragmentShader = CompileShader(GlFragmentShader, yuv420pFs);
        _cpuFragmentShader = CompileShader(GlFragmentShader, cpuFs);
        _overlayFragmentShader = CompileShader(GlFragmentShader, overlayFs);
        _program = LinkProgram(_vertexShader, _fragmentShader);
        _yuv420pProgram = LinkProgram(_vertexShader, _yuv420pFragmentShader);
        _cpuProgram = LinkProgram(_vertexShader, _cpuFragmentShader);
        _overlayProgram = LinkProgram(_vertexShader, _overlayFragmentShader);

        _uTextureYLocation = GlGetUniformLocation(_program, "uTextureY");
        _uTextureUvLocation = GlGetUniformLocation(_program, "uTextureUv");
        _uYuv420pYLocation = GlGetUniformLocation(_yuv420pProgram, "uTextureY");
        _uYuv420pULocation = GlGetUniformLocation(_yuv420pProgram, "uTextureU");
        _uYuv420pVLocation = GlGetUniformLocation(_yuv420pProgram, "uTextureV");
        _uCpuTextureLocation = GlGetUniformLocation(_cpuProgram, "uTexture");
        _uOverlayTextureLocation = GlGetUniformLocation(_overlayProgram, "uOverlayTexture");

        int vb = 0;
        GlGenBuffers(1, &vb);
        _vertexBuffer = vb;

        int ovb = 0;
        GlGenBuffers(1, &ovb);
        _overlayVertexBuffer = ovb;
        ReadOnlySpan<float> overlayQuad =
        [
            -1f, -1f, 0f, 1f,
             1f, -1f, 1f, 1f,
             1f,  1f, 1f, 0f,
            -1f, -1f, 0f, 1f,
             1f,  1f, 1f, 0f,
            -1f,  1f, 0f, 0f
        ];
        GlBindBuffer(GlArrayBuffer, _overlayVertexBuffer);
        fixed (float* ovPtr = overlayQuad)
        {
            GlBufferData(GlArrayBuffer, (nint)(overlayQuad.Length * sizeof(float)), ovPtr, GlStaticDraw);
        }

        GlBindBuffer(GlArrayBuffer, 0);

        _cpuTexture = GenTexture();
        GlBindTexture(GlTexture2D, _cpuTexture);
        GlTexParameteri(GlTexture2D, GlTextureMinFilter, GlLinear);
        GlTexParameteri(GlTexture2D, GlTextureMagFilter, GlLinear);
        GlTexParameteri(GlTexture2D, GlTextureWrapS, GlClampToEdge);
        GlTexParameteri(GlTexture2D, GlTextureWrapT, GlClampToEdge);
        GlBindTexture(GlTexture2D, 0);
        _verticesUploaded = false;
        if (_hasOverlay && _overlayPixels is not null)
        {
            _overlayDirty = true;
        }
    }

    private void ReleaseGl()
    {
        _dmaBufBridge?.Release();
        _dmaBufBridge = null;
        if (_cpuTexture != 0)
        {
            DeleteTexture(_cpuTexture);
            _cpuTexture = 0;
            _cpuTextureWidth = 0;
            _cpuTextureHeight = 0;
        }

        if (_overlayTexture != 0)
        {
            DeleteTexture(_overlayTexture);
            _overlayTexture = 0;
            _overlayTextureWidth = 0;
            _overlayTextureHeight = 0;
        }

        if (_cpuTexY != 0) { DeleteTexture(_cpuTexY); _cpuTexY = 0; _cpuYWidth = 0; _cpuYHeight = 0; }
        if (_cpuTexUv != 0) { DeleteTexture(_cpuTexUv); _cpuTexUv = 0; _cpuUvWidth = 0; _cpuUvHeight = 0; }
        if (_cpuTexU != 0) { DeleteTexture(_cpuTexU); _cpuTexU = 0; }
        if (_cpuTexV != 0) { DeleteTexture(_cpuTexV); _cpuTexV = 0; _cpuChromaWidth = 0; _cpuChromaHeight = 0; }

        if (_vertexBuffer != 0)
        {
            var vb = _vertexBuffer;
            GlDeleteBuffers(1, &vb);
            _vertexBuffer = 0;
        }

        if (_overlayVertexBuffer != 0)
        {
            var ovb = _overlayVertexBuffer;
            GlDeleteBuffers(1, &ovb);
            _overlayVertexBuffer = 0;
        }

        if (_program != 0)
        {
            GlDeleteProgram(_program);
            _program = 0;
        }

        if (_yuv420pProgram != 0)
        {
            GlDeleteProgram(_yuv420pProgram);
            _yuv420pProgram = 0;
        }

        if (_cpuProgram != 0)
        {
            GlDeleteProgram(_cpuProgram);
            _cpuProgram = 0;
        }

        if (_overlayProgram != 0)
        {
            GlDeleteProgram(_overlayProgram);
            _overlayProgram = 0;
        }

        if (_vertexShader != 0)
        {
            GlDeleteShader(_vertexShader);
            _vertexShader = 0;
        }

        if (_fragmentShader != 0)
        {
            GlDeleteShader(_fragmentShader);
            _fragmentShader = 0;
        }

        if (_yuv420pFragmentShader != 0)
        {
            GlDeleteShader(_yuv420pFragmentShader);
            _yuv420pFragmentShader = 0;
        }

        if (_cpuFragmentShader != 0)
        {
            GlDeleteShader(_cpuFragmentShader);
            _cpuFragmentShader = 0;
        }

        if (_overlayFragmentShader != 0)
        {
            GlDeleteShader(_overlayFragmentShader);
            _overlayFragmentShader = 0;
        }
    }

    private void DrawOverlayIfPresent()
    {
        if (!_hasOverlay || _overlayPixels is null || _overlayPixelWidth <= 0 || _overlayPixelHeight <= 0 || _overlayProgram == 0)
        {
            return;
        }

        if (_overlayDirty || _overlayTexture == 0)
        {
            if (_overlayTexture == 0)
            {
                _overlayTexture = GenTexture();
                GlBindTexture(GlTexture2D, _overlayTexture);
                GlTexParameteri(GlTexture2D, GlTextureMinFilter, GlLinear);
                GlTexParameteri(GlTexture2D, GlTextureMagFilter, GlLinear);
                GlTexParameteri(GlTexture2D, GlTextureWrapS, GlClampToEdge);
                GlTexParameteri(GlTexture2D, GlTextureWrapT, GlClampToEdge);
            }
            else
            {
                GlBindTexture(GlTexture2D, _overlayTexture);
            }

            GlPixelStorei(GlUnpackAlignment, 4);
            GlPixelStorei(GlUnpackRowLength, 0);
            fixed (byte* ptr = _overlayPixels)
            {
                if (_overlayTextureWidth != _overlayPixelWidth || _overlayTextureHeight != _overlayPixelHeight)
                {
                    GlTexImage2D(GlTexture2D, 0, GlRgba, _overlayPixelWidth, _overlayPixelHeight, 0, GlRgba, GlUnsignedByte, (IntPtr)ptr);
                    _overlayTextureWidth = _overlayPixelWidth;
                    _overlayTextureHeight = _overlayPixelHeight;
                }
                else
                {
                    GlTexSubImage2D(GlTexture2D, 0, 0, 0, _overlayPixelWidth, _overlayPixelHeight, GlRgba, GlUnsignedByte, (IntPtr)ptr);
                }
            }

            GlBindTexture(GlTexture2D, 0);
            _overlayDirty = false;
        }

        GlEnable(GlBlend);
        GlBlendFunc(GlOne, GlOneMinusSrcAlpha);

        GlBindBuffer(GlArrayBuffer, _overlayVertexBuffer);
        GlEnableVertexAttribArray(0);
        GlVertexAttribPointer(0, 2, GlFloat, 0, sizeof(float) * 4, IntPtr.Zero);
        GlEnableVertexAttribArray(1);
        GlVertexAttribPointer(1, 2, GlFloat, 0, sizeof(float) * 4, (IntPtr)(sizeof(float) * 2));

        GlUseProgram(_overlayProgram);
        GlActiveTexture(GlTexture0);
        GlBindTexture(GlTexture2D, _overlayTexture);
        GlUniform1i(_uOverlayTextureLocation, 0);

        GlDrawArrays(GlTriangles, 0, 6);

        GlDisable(GlBlend);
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

    private void UploadCpuBgraTexture(MediaCpuFrameBuffer cpuFrame, int width, int height)
    {
        GlBindTexture(GlTexture2D, _cpuTexture);
        var tightStride = checked(width * 4);
        var packed = cpuFrame.Plane0Stride == tightStride;
        IntPtr dataPtr;
        if (packed)
        {
            dataPtr = cpuFrame.Plane0;
        }
        else
        {
            var required = checked(tightStride * height);
            if (_stagingBuffer is null || _stagingBuffer.Length < required)
            {
                _stagingBuffer = new byte[required];
            }

            fixed (byte* dstBase = _stagingBuffer)
            {
                var srcBase = (byte*)cpuFrame.Plane0;
                for (var row = 0; row < height; row++)
                {
                    Buffer.MemoryCopy(
                        srcBase + (nint)row * cpuFrame.Plane0Stride,
                        dstBase + (nint)row * tightStride,
                        tightStride,
                        tightStride);
                }

                GlPixelStorei(GlUnpackRowLength, 0);
                if (_cpuTextureWidth != width || _cpuTextureHeight != height)
                {
                    GlTexImage2D(GlTexture2D, 0, GlRgba, width, height, 0, GlRgba, GlUnsignedByte, (IntPtr)dstBase);
                    _cpuTextureWidth = width;
                    _cpuTextureHeight = height;
                }
                else
                {
                    GlTexSubImage2D(GlTexture2D, 0, 0, 0, width, height, GlRgba, GlUnsignedByte, (IntPtr)dstBase);
                }
            }

            return;
        }

        GlPixelStorei(GlUnpackRowLength, 0);
        if (_cpuTextureWidth != width || _cpuTextureHeight != height)
        {
            GlTexImage2D(GlTexture2D, 0, GlRgba, width, height, 0, GlRgba, GlUnsignedByte, dataPtr);
            _cpuTextureWidth = width;
            _cpuTextureHeight = height;
        }
        else
        {
            GlTexSubImage2D(GlTexture2D, 0, 0, 0, width, height, GlRgba, GlUnsignedByte, dataPtr);
        }
    }

    private void UploadVertices(
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight,
        MediaVideoStretch stretch)
    {
        GlBindBuffer(GlArrayBuffer, _vertexBuffer);
        if (!_verticesUploaded ||
            _cachedSourceWidth != sourceWidth ||
            _cachedSourceHeight != sourceHeight ||
            _cachedTargetWidth != targetWidth ||
            _cachedTargetHeight != targetHeight ||
            _cachedStretch != stretch)
        {
            var scaleX = 1f;
            var scaleY = 1f;
            if (sourceWidth > 0 && sourceHeight > 0 && targetWidth > 0 && targetHeight > 0)
            {
                var sourceAspect = sourceWidth / (float)sourceHeight;
                var targetAspect = targetWidth / (float)targetHeight;
                switch (stretch)
                {
                    case MediaVideoStretch.Uniform:
                        if (sourceAspect > targetAspect)
                        {
                            scaleY = targetAspect / sourceAspect;
                        }
                        else
                        {
                            scaleX = sourceAspect / targetAspect;
                        }
                        break;
                    case MediaVideoStretch.UniformToFill:
                        if (sourceAspect > targetAspect)
                        {
                            scaleX = sourceAspect / targetAspect;
                        }
                        else
                        {
                            scaleY = targetAspect / sourceAspect;
                        }
                        break;
                    case MediaVideoStretch.None:
                        scaleX = sourceWidth / (float)targetWidth;
                        scaleY = sourceHeight / (float)targetHeight;
                        break;
                }
            }

            _vertices[0] = -scaleX; _vertices[1] = -scaleY; _vertices[2] = 0f; _vertices[3] = 1f;
            _vertices[4] = scaleX; _vertices[5] = -scaleY; _vertices[6] = 1f; _vertices[7] = 1f;
            _vertices[8] = scaleX; _vertices[9] = scaleY; _vertices[10] = 1f; _vertices[11] = 0f;
            _vertices[12] = -scaleX; _vertices[13] = -scaleY; _vertices[14] = 0f; _vertices[15] = 1f;
            _vertices[16] = scaleX; _vertices[17] = scaleY; _vertices[18] = 1f; _vertices[19] = 0f;
            _vertices[20] = -scaleX; _vertices[21] = scaleY; _vertices[22] = 0f; _vertices[23] = 0f;

            fixed (float* ptr = _vertices)
            {
                GlBufferData(GlArrayBuffer, (nint)(_vertices.Length * sizeof(float)), ptr, GlDynamicDraw);
            }

            _cachedSourceWidth = sourceWidth;
            _cachedSourceHeight = sourceHeight;
            _cachedTargetWidth = targetWidth;
            _cachedTargetHeight = targetHeight;
            _cachedStretch = stretch;
            _verticesUploaded = true;
        }

        GlEnableVertexAttribArray(0);
        GlVertexAttribPointer(0, 2, GlFloat, 0, sizeof(float) * 4, IntPtr.Zero);
        GlEnableVertexAttribArray(1);
        GlVertexAttribPointer(1, 2, GlFloat, 0, sizeof(float) * 4, (IntPtr)(sizeof(float) * 2));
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
            throw new InvalidOperationException("Failed to compile Linux X11 EGL video shader.");
        }

        return shader;
    }

    private int LinkProgram(int vs, int fs)
    {
        var program = GlCreateProgram();
        GlAttachShader(program, vs);
        GlAttachShader(program, fs);
        GlBindAttribLocation(program, 0, "aPosition");
        GlBindAttribLocation(program, 1, "aTexCoord");
        GlLinkProgram(program);
        var status = 0;
        GlGetProgramiv(program, GlLinkStatus, &status);
        if (status == 0)
        {
            GlDeleteProgram(program);
            throw new InvalidOperationException("Failed to link Linux X11 EGL video shader program.");
        }

        return program;
    }

    private static LinuxX11EglDisplayResources CreateSharedDisplayAndContext()
    {
        var xDisplay = XOpenDisplay(IntPtr.Zero);
        if (xDisplay == IntPtr.Zero)
        {
            throw new PlatformNotSupportedException("Unable to open X11 display for Linux NativeSurface.");
        }

        IntPtr eglDisplay = IntPtr.Zero;
        IntPtr eglContext = IntPtr.Zero;
        try
        {
            eglDisplay = EglGetDisplay(xDisplay);
            if (eglDisplay == IntPtr.Zero || EglInitialize(eglDisplay, out _, out _) == 0)
            {
                throw new PlatformNotSupportedException("Unable to initialize EGL display on X11.");
            }

            if (EglBindApi(EglOpenGlEsApi) == 0)
            {
                throw new PlatformNotSupportedException("Unable to bind OpenGL ES API for X11 NativeSurface.");
            }

            int[] configAttribs =
            [
                EglRedSize, 8,
                EglGreenSize, 8,
                EglBlueSize, 8,
                EglAlphaSize, 0,
                EglSurfaceType, EglWindowBit,
                EglRenderableType, EglOpenGlEs3Bit,
                EglNone
            ];
            if (EglChooseConfig(eglDisplay, configAttribs, out var config, 1, out var numConfigs) == 0 ||
                numConfigs == 0)
            {
                throw new PlatformNotSupportedException("Unable to choose an opaque EGL config for X11 NativeSurface.");
            }

            if (EglGetConfigAttrib(eglDisplay, config, EglNativeVisualId, out var visualId) == 0 || visualId == 0)
            {
                throw new PlatformNotSupportedException("EGL config did not expose an X11 visual ID.");
            }

            eglContext = EglCreateContext(eglDisplay, config, IntPtr.Zero, [EglContextClientVersion, 3, EglNone]);
            if (eglContext == IntPtr.Zero)
            {
                throw new PlatformNotSupportedException("Unable to create EGL OpenGL ES 3 context for X11 NativeSurface.");
            }

            return new LinuxX11EglDisplayResources(xDisplay, eglDisplay, eglContext, config, visualId);
        }
        catch
        {
            if (eglDisplay != IntPtr.Zero)
            {
                if (eglContext != IntPtr.Zero)
                {
                    EglDestroyContext(eglDisplay, eglContext);
                }

                EglTerminate(eglDisplay);
            }

            XCloseDisplay(xDisplay);
            throw;
        }
    }

    private static void DestroySharedDisplayAndContext(LinuxX11EglDisplayResources resources)
    {
        if (resources.EglDisplay != IntPtr.Zero)
        {
            if (resources.EglContext != IntPtr.Zero)
            {
                EglDestroyContext(resources.EglDisplay, resources.EglContext);
            }

            EglTerminate(resources.EglDisplay);
        }

        if (resources.XDisplay != IntPtr.Zero)
        {
            XCloseDisplay(resources.XDisplay);
        }
    }

    private ContextRestoreScope MakeCurrentScope()
    {
        var prevDisplay = EglGetCurrentDisplay();
        var prevDraw = EglGetCurrentSurface(0x3059);
        var prevRead = EglGetCurrentSurface(0x305A);
        var prevContext = EglGetCurrentContext();
        if (EglMakeCurrent(_eglDisplay, _eglSurface, _eglSurface, _eglContext) == 0)
        {
            throw new InvalidOperationException($"eglMakeCurrent failed (0x{EglGetError():X4}).");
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

    [StructLayout(LayoutKind.Sequential)]
    private struct XVisualInfo
    {
        public IntPtr Visual;
        public UIntPtr VisualId;
        public int Screen;
        public int Depth;
        public int Class;
        public UIntPtr RedMask;
        public UIntPtr GreenMask;
        public UIntPtr BlueMask;
        public int ColormapSize;
        public int BitsPerRgb;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XSetWindowAttributes
    {
        public IntPtr BackgroundPixmap;
        public UIntPtr BackgroundPixel;
        public IntPtr BorderPixmap;
        public UIntPtr BorderPixel;
        public int BitGravity;
        public int WinGravity;
        public int BackingStore;
        public UIntPtr BackingPlanes;
        public UIntPtr BackingPixel;
        public int SaveUnder;
        public IntPtr EventMask;
        public IntPtr DoNotPropagateMask;
        public int OverrideRedirect;
        public IntPtr Colormap;
        public IntPtr Cursor;
    }

    [DllImport("libX11.so.6")]
    private static extern IntPtr XOpenDisplay(IntPtr displayName);

    [DllImport("libX11.so.6")]
    private static extern int XCloseDisplay(IntPtr display);

    [DllImport("libX11.so.6")]
    private static extern IntPtr XGetVisualInfo(IntPtr display, long vinfoMask, ref XVisualInfo vinfoTemplate, out int nitems);

    [DllImport("libX11.so.6")]
    private static extern int XFree(IntPtr data);

    [DllImport("libX11.so.6")]
    private static extern IntPtr XCreateColormap(IntPtr display, IntPtr window, IntPtr visual, int alloc);

    [DllImport("libX11.so.6")]
    private static extern int XFreeColormap(IntPtr display, IntPtr colormap);

    [DllImport("libX11.so.6")]
    private static extern IntPtr XCreateWindow(IntPtr display, IntPtr parent, int x, int y, uint width, uint height, uint borderWidth, int depth, uint windowClass, IntPtr visual, UIntPtr valueMask, ref XSetWindowAttributes attributes);

    [DllImport("libX11.so.6")]
    private static extern int XDestroyWindow(IntPtr display, IntPtr window);

    [DllImport("libX11.so.6")]
    private static extern int XFlush(IntPtr display);

    [DllImport("libX11.so.6")]
    private static extern int XSync(IntPtr display, bool discard);

    [DllImport("libEGL.so.1", EntryPoint = "eglGetDisplay")]
    private static extern IntPtr EglGetDisplay(IntPtr displayId);

    [DllImport("libEGL.so.1", EntryPoint = "eglInitialize")]
    private static extern int EglInitialize(IntPtr display, out int major, out int minor);

    [DllImport("libEGL.so.1", EntryPoint = "eglTerminate")]
    private static extern int EglTerminate(IntPtr display);

    [DllImport("libEGL.so.1", EntryPoint = "eglBindAPI")]
    private static extern int EglBindApi(int api);

    [DllImport("libEGL.so.1", EntryPoint = "eglChooseConfig")]
    private static extern int EglChooseConfig(IntPtr display, int[] attribs, out IntPtr config, int configSize, out int numConfig);

    [DllImport("libEGL.so.1", EntryPoint = "eglGetConfigAttrib")]
    private static extern int EglGetConfigAttrib(IntPtr display, IntPtr config, int attribute, out int value);

    [DllImport("libEGL.so.1", EntryPoint = "eglCreateWindowSurface")]
    private static extern IntPtr EglCreateWindowSurface(IntPtr display, IntPtr config, IntPtr window, int[] attribs);

    [DllImport("libEGL.so.1", EntryPoint = "eglDestroySurface")]
    private static extern int EglDestroySurface(IntPtr display, IntPtr surface);

    [DllImport("libEGL.so.1", EntryPoint = "eglCreateContext")]
    private static extern IntPtr EglCreateContext(IntPtr display, IntPtr config, IntPtr shareContext, int[] attribs);

    [DllImport("libEGL.so.1", EntryPoint = "eglDestroyContext")]
    private static extern int EglDestroyContext(IntPtr display, IntPtr context);

    [DllImport("libEGL.so.1", EntryPoint = "eglMakeCurrent")]
    private static extern int EglMakeCurrent(IntPtr display, IntPtr draw, IntPtr read, IntPtr context);

    [DllImport("libEGL.so.1", EntryPoint = "eglSwapBuffers")]
    private static extern int EglSwapBuffers(IntPtr display, IntPtr surface);

    [DllImport("libEGL.so.1", EntryPoint = "eglGetCurrentDisplay")]
    private static extern IntPtr EglGetCurrentDisplay();

    [DllImport("libEGL.so.1", EntryPoint = "eglGetCurrentSurface")]
    private static extern IntPtr EglGetCurrentSurface(int readdraw);

    [DllImport("libEGL.so.1", EntryPoint = "eglGetCurrentContext")]
    private static extern IntPtr EglGetCurrentContext();

    [DllImport("libEGL.so.1", EntryPoint = "eglGetError")]
    private static extern int EglGetError();

    [DllImport("libEGL.so.1", EntryPoint = "eglGetProcAddress")]
    private static extern IntPtr EglGetProcAddress([MarshalAs(UnmanagedType.LPUTF8Str)] string procname);

    [DllImport("libGLESv2.so.2", EntryPoint = "glGenTextures")]
    private static extern void GlGenTextures(int n, int* textures);

    [DllImport("libGLESv2.so.2", EntryPoint = "glDeleteTextures")]
    private static extern void GlDeleteTextures(int n, int* textures);

    [DllImport("libGLESv2.so.2", EntryPoint = "glBindTexture")]
    private static extern void GlBindTexture(int target, int texture);

    [DllImport("libGLESv2.so.2", EntryPoint = "glTexParameteri")]
    private static extern void GlTexParameteri(int target, int name, int value);

    [DllImport("libGLESv2.so.2", EntryPoint = "glTexImage2D")]
    private static extern void GlTexImage2D(int target, int level, int internalFormat, int width, int height, int border, int format, int type, IntPtr pixels);

    [DllImport("libGLESv2.so.2", EntryPoint = "glTexSubImage2D")]
    private static extern void GlTexSubImage2D(int target, int level, int xoffset, int yoffset, int width, int height, int format, int type, IntPtr pixels);

    [DllImport("libGLESv2.so.2", EntryPoint = "glPixelStorei")]
    private static extern void GlPixelStorei(int pname, int param);

    [DllImport("libGLESv2.so.2", EntryPoint = "glViewport")]
    private static extern void GlViewport(int x, int y, int width, int height);

    [DllImport("libGLESv2.so.2", EntryPoint = "glClearColor")]
    private static extern void GlClearColor(float r, float g, float b, float a);

    [DllImport("libGLESv2.so.2", EntryPoint = "glClear")]
    private static extern void GlClear(int mask);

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

    [DllImport("libGLESv2.so.2", EntryPoint = "glEnable")]
    private static extern void GlEnable(int cap);

    [DllImport("libGLESv2.so.2", EntryPoint = "glDisable")]
    private static extern void GlDisable(int cap);

    [DllImport("libGLESv2.so.2", EntryPoint = "glBlendFunc")]
    private static extern void GlBlendFunc(int sfactor, int dfactor);
}
