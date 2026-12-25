using System.Runtime.InteropServices;

namespace FrameFlux.AwAUI.Rendering.Linux;

internal interface ILinuxDmaBufGlApi
{
    IntPtr GetProcAddress(string name);

    int GenTexture();

    void DeleteTexture(int texture);

    void BindTexture(int target, int texture);

    void TexParameteri(int target, int name, int value);
}

internal sealed class LinuxDmaBufEglBridge : IDisposable
{
    internal const uint DrmFormatNv12 = 0x3231564E;
    internal const uint DrmFormatP010 = 0x30313050;
    private const uint DrmFormatR8 = 0x20203852;
    private const uint DrmFormatGr88 = 0x38385247;
    private const uint DrmFormatR16 = 0x20363152;
    private const uint DrmFormatGr1616 = 0x32335247;
    private const int EglHeight = 0x3056;
    private const int EglWidth = 0x3057;
    private const int EglNone = 0x3038;
    private const int EglLinuxDmaBuf = 0x3270;
    private const int EglLinuxDrmFourcc = 0x3271;
    private const int EglDmaBufPlane0Fd = 0x3272;
    private const int EglDmaBufPlane0Offset = 0x3273;
    private const int EglDmaBufPlane0Pitch = 0x3274;
    private const int EglDmaBufPlane0ModifierLo = 0x3443;
    private const int EglDmaBufPlane0ModifierHi = 0x3444;
    private const int GlTexture2D = 0x0DE1;
    private const int GlLinear = 0x2601;
    private const int GlClampToEdge = 0x812F;
    private const int GlTextureMinFilter = 0x2801;
    private const int GlTextureMagFilter = 0x2800;
    private const int GlTextureWrapS = 0x2802;
    private const int GlTextureWrapT = 0x2803;
    private const ulong DrmFormatModifierInvalid = 0x00FFFFFFFFFFFFFF;

    private readonly IntPtr _display;
    private readonly ILinuxDmaBufGlApi _gl;
    private readonly EglCreateImageDelegate _createImage;
    private readonly EglDestroyImageDelegate _destroyImage;
    private readonly GlEglImageTargetTexture2DDelegate _imageTargetTexture;
    private readonly bool _supportsModifiers;
    private int _textureY;
    private int _textureUv;
    private bool _disposed;

    internal LinuxDmaBufEglBridge(ILinuxDmaBufGlApi gl, IntPtr eglDisplay = default)
    {
        _gl = gl;
        _display = eglDisplay != IntPtr.Zero ? eglDisplay : EglGetCurrentDisplay();
        if (_display == IntPtr.Zero)
        {
            throw new PlatformNotSupportedException(
                "The active Linux OpenGL ES context is not backed by EGL.");
        }

        var extensions = Marshal.PtrToStringAnsi(EglQueryString(_display, 0x3055)) ?? string.Empty;
        if (!HasExtension(extensions, "EGL_EXT_image_dma_buf_import"))
        {
            throw new PlatformNotSupportedException(
                "The active EGL display cannot import DMA-BUF images.");
        }

        _supportsModifiers = HasExtension(extensions, "EGL_EXT_image_dma_buf_import_modifiers");
        _createImage = LoadEgl<EglCreateImageDelegate>("eglCreateImageKHR");
        _destroyImage = LoadEgl<EglDestroyImageDelegate>("eglDestroyImageKHR");
        var imageTargetAddress = gl.GetProcAddress("glEGLImageTargetTexture2DOES");
        if (imageTargetAddress == IntPtr.Zero)
        {
            throw new PlatformNotSupportedException(
                "The active OpenGL ES context cannot bind EGL images.");
        }

        _imageTargetTexture = Marshal.GetDelegateForFunctionPointer<
            GlEglImageTargetTexture2DDelegate>(imageTargetAddress);

        _textureY = CreateTexture(gl);
        _textureUv = CreateTexture(gl);
    }

    internal int TextureY => _textureY;

    internal int TextureUv => _textureUv;

    internal static bool HasExtension(string extensions, string name) =>
        extensions.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Contains(name, StringComparer.Ordinal);

    internal void Import(int width, int height, MediaDmaBufFrameBuffer dmaBuf)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var objects = dmaBuf.Objects.Span;
        var layers = dmaBuf.Layers.Span;
        MediaDmaBufPlane planeY;
        MediaDmaBufPlane planeUv;
        uint formatY;
        uint formatUv;

        if (layers.Length == 1 &&
            layers[0].Format is DrmFormatNv12 or DrmFormatP010 &&
            layers[0].Planes.Length == 2)
        {
            var planes = layers[0].Planes.Span;
            var tenBit = layers[0].Format == DrmFormatP010;
            planeY = planes[0];
            planeUv = planes[1];
            formatY = tenBit ? DrmFormatR16 : DrmFormatR8;
            formatUv = tenBit ? DrmFormatGr1616 : DrmFormatGr88;
        }
        else if (layers.Length == 2 &&
                 layers[0].Planes.Length == 1 &&
                 layers[1].Planes.Length == 1 &&
                 ((layers[0].Format == DrmFormatR8 && layers[1].Format == DrmFormatGr88) ||
                  (layers[0].Format == DrmFormatR16 && layers[1].Format == DrmFormatGr1616)))
        {
            planeY = layers[0].Planes.Span[0];
            planeUv = layers[1].Planes.Span[0];
            formatY = layers[0].Format;
            formatUv = layers[1].Format;
        }
        else
        {
            throw new NotSupportedException(
                $"Unsupported Linux DRM PRIME DMA-BUF layout ({layers.Length} layers).");
        }

        ImportPlane(_textureY, width, height, formatY, planeY, objects);
        ImportPlane(_textureUv, (width + 1) / 2, (height + 1) / 2, formatUv, planeUv, objects);
    }

    public void Dispose() => _disposed = true;

    internal void Release()
    {
        if (_textureY != 0)
        {
            _gl.DeleteTexture(_textureY);
            _textureY = 0;
        }

        if (_textureUv != 0)
        {
            _gl.DeleteTexture(_textureUv);
            _textureUv = 0;
        }

        _disposed = true;
    }

    private unsafe void ImportPlane(
        int texture,
        int width,
        int height,
        uint format,
        MediaDmaBufPlane plane,
        ReadOnlySpan<MediaDmaBufObject> objects)
    {
        if ((uint)plane.ObjectIndex >= (uint)objects.Length)
        {
            throw new InvalidOperationException("DMA-BUF plane references an invalid object.");
        }

        var item = objects[plane.ObjectIndex];
        int* attributes = stackalloc int[18];
        var index = 0;
        attributes[index++] = EglWidth;
        attributes[index++] = width;
        attributes[index++] = EglHeight;
        attributes[index++] = height;
        attributes[index++] = EglLinuxDrmFourcc;
        attributes[index++] = unchecked((int)format);
        attributes[index++] = EglDmaBufPlane0Fd;
        attributes[index++] = item.FileDescriptor;
        attributes[index++] = EglDmaBufPlane0Offset;
        attributes[index++] = checked((int)plane.Offset);
        attributes[index++] = EglDmaBufPlane0Pitch;
        attributes[index++] = checked((int)plane.Pitch);
        if (item.FormatModifier != DrmFormatModifierInvalid)
        {
            if (!_supportsModifiers && item.FormatModifier != 0)
            {
                throw new PlatformNotSupportedException(
                    "The DMA-BUF uses a modifier that the active EGL display cannot import.");
            }

            if (_supportsModifiers)
            {
                attributes[index++] = EglDmaBufPlane0ModifierLo;
                attributes[index++] = unchecked((int)(item.FormatModifier & 0xFFFFFFFFUL));
                attributes[index++] = EglDmaBufPlane0ModifierHi;
                attributes[index++] = unchecked((int)(item.FormatModifier >> 32));
            }
        }

        attributes[index] = EglNone;

        var image = _createImage(_display, IntPtr.Zero, EglLinuxDmaBuf, IntPtr.Zero, (IntPtr)attributes);
        if (image == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                $"eglCreateImageKHR failed for DMA-BUF plane 0x{format:X8} (EGL error 0x{EglGetError():X4}).");
        }

        try
        {
            _gl.BindTexture(GlTexture2D, texture);
            _imageTargetTexture(GlTexture2D, image);
            _gl.BindTexture(GlTexture2D, 0);
        }
        finally
        {
            _destroyImage(_display, image);
        }
    }

    private static int CreateTexture(ILinuxDmaBufGlApi gl)
    {
        var texture = gl.GenTexture();
        gl.BindTexture(GlTexture2D, texture);
        gl.TexParameteri(GlTexture2D, GlTextureMinFilter, GlLinear);
        gl.TexParameteri(GlTexture2D, GlTextureMagFilter, GlLinear);
        gl.TexParameteri(GlTexture2D, GlTextureWrapS, GlClampToEdge);
        gl.TexParameteri(GlTexture2D, GlTextureWrapT, GlClampToEdge);
        gl.BindTexture(GlTexture2D, 0);
        return texture;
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

    [DllImport("libEGL.so.1", EntryPoint = "eglGetCurrentDisplay")]
    private static extern IntPtr EglGetCurrentDisplay();

    [DllImport("libEGL.so.1", EntryPoint = "eglGetError")]
    private static extern int EglGetError();

    [DllImport("libEGL.so.1", EntryPoint = "eglGetProcAddress")]
    private static extern IntPtr EglGetProcAddress([MarshalAs(UnmanagedType.LPUTF8Str)] string procname);

    [DllImport("libEGL.so.1", EntryPoint = "eglQueryString")]
    private static extern IntPtr EglQueryString(IntPtr display, int name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr EglCreateImageDelegate(
        IntPtr display,
        IntPtr context,
        int target,
        IntPtr buffer,
        IntPtr attribList);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EglDestroyImageDelegate(IntPtr display, IntPtr image);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GlEglImageTargetTexture2DDelegate(int target, IntPtr image);
}
