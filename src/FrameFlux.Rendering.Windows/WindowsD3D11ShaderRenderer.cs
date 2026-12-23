using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace FrameFlux.Rendering.Windows;

/// <summary>
/// Reference-counted per-device D3D11 3D-Engine video shader renderer.
/// Converts and scales <c>NV12</c>, <c>P010</c>, and <c>BGRA/RGBA</c> textures directly into
/// a render target on the 3D Engine using pre-compiled SM4.0 shaders (~64 KB total per device),
/// bypassing Intel VEBOX / <c>ID3D11VideoProcessor</c> driver heaps and eliminating the
/// Video-Engine-to-3D-Engine staging texture copy.
/// </summary>
internal sealed class WindowsD3D11ShaderRendererPool
{
    internal static WindowsD3D11ShaderRendererPool Shared { get; } = new();

    private readonly object _sync = new();
    private readonly Dictionary<IntPtr, Entry> _entries = [];

    internal int ActiveRendererCount
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    internal bool TryAcquire(ID3D11Device device, out Lease? lease)
    {
        ArgumentNullException.ThrowIfNull(device);
        var key = device.NativePointer;
        lock (_sync)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                existing.ActiveLeases++;
                lease = new Lease(this, key, existing);
                return true;
            }

            if (!WindowsD3D11ShaderRenderer.TryCreate(device, out var renderer) || renderer is null)
            {
                lease = null;
                return false;
            }

            var entry = new Entry(renderer) { ActiveLeases = 1 };
            _entries.Add(key, entry);
            lease = new Lease(this, key, entry);
            return true;
        }
    }

    private void Release(IntPtr key, Entry entry)
    {
        var shouldDispose = false;
        lock (_sync)
        {
            if (--entry.ActiveLeases <= 0)
            {
                if (_entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                {
                    _entries.Remove(key);
                }

                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            entry.Renderer.Dispose();
        }
    }

    internal sealed class Entry(WindowsD3D11ShaderRenderer renderer)
    {
        public readonly WindowsD3D11ShaderRenderer Renderer = renderer;
        public int ActiveLeases;
    }

    internal sealed class Lease : IDisposable
    {
        private readonly WindowsD3D11ShaderRendererPool _pool;
        private readonly IntPtr _key;
        private readonly Entry _entry;
        private int _disposed;

        internal Lease(WindowsD3D11ShaderRendererPool pool, IntPtr key, Entry entry)
        {
            _pool = pool;
            _key = key;
            _entry = entry;
        }

        internal WindowsD3D11ShaderRenderer Renderer => _entry.Renderer;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _pool.Release(_key, _entry);
        }
    }
}

internal sealed class WindowsD3D11ShaderSourceViews : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly ID3D11Texture2D _sourceTexture;
    private readonly Dictionary<int, SliceViews> _sliceViews = [];
    private bool _disposed;

    internal WindowsD3D11ShaderSourceViews(
        ID3D11Device device,
        ID3D11Texture2D sourceTexture,
        in Texture2DDescription sourceDescription)
    {
        _device = device;
        _sourceTexture = sourceTexture;
        Format = sourceDescription.Format;
        TextureWidth = checked((int)sourceDescription.Width);
        TextureHeight = checked((int)sourceDescription.Height);
        ArraySize = checked((int)sourceDescription.ArraySize);
    }

    internal Format Format { get; }
    internal int TextureWidth { get; }
    internal int TextureHeight { get; }
    internal int ArraySize { get; }
    internal bool IsYuv => Format is Format.NV12 or Format.P010;

    internal bool TryGetSliceViews(int arraySlice, out SliceViews views)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var clampedSlice = Math.Clamp(arraySlice, 0, Math.Max(0, ArraySize - 1));
        if (_sliceViews.TryGetValue(clampedSlice, out views))
        {
            return true;
        }

        ID3D11ShaderResourceView? primary = null;
        ID3D11ShaderResourceView? chroma = null;
        try
        {
            // Direct3D 11 requires ArraySize == 1 when creating planar YUV (NV12 / P010)
            // Texture2DArray shader-resource views; FirstArraySlice selects the exact slice.
            if (IsYuv)
            {
                var yFormat = Format == Format.P010 ? Format.R16_UNorm : Format.R8_UNorm;
                var uvFormat = Format == Format.P010 ? Format.R16G16_UNorm : Format.R8G8_UNorm;

                var yDesc = new ShaderResourceViewDescription
                {
                    Format = yFormat,
                    ViewDimension = ShaderResourceViewDimension.Texture2DArray,
                    Texture2DArray = new Texture2DArrayShaderResourceView
                    {
                        MostDetailedMip = 0,
                        MipLevels = 1,
                        FirstArraySlice = checked((uint)clampedSlice),
                        ArraySize = 1
                    }
                };
                var uvDesc = new ShaderResourceViewDescription
                {
                    Format = uvFormat,
                    ViewDimension = ShaderResourceViewDimension.Texture2DArray,
                    Texture2DArray = new Texture2DArrayShaderResourceView
                    {
                        MostDetailedMip = 0,
                        MipLevels = 1,
                        FirstArraySlice = checked((uint)clampedSlice),
                        ArraySize = 1
                    }
                };

                primary = _device.CreateShaderResourceView(_sourceTexture, yDesc);
                chroma = _device.CreateShaderResourceView(_sourceTexture, uvDesc);
            }
            else
            {
                var rgbaDesc = new ShaderResourceViewDescription
                {
                    Format = Format,
                    ViewDimension = ShaderResourceViewDimension.Texture2DArray,
                    Texture2DArray = new Texture2DArrayShaderResourceView
                    {
                        MostDetailedMip = 0,
                        MipLevels = 1,
                        FirstArraySlice = checked((uint)clampedSlice),
                        ArraySize = 1
                    }
                };
                primary = _device.CreateShaderResourceView(_sourceTexture, rgbaDesc);
            }

            views = new SliceViews(primary, chroma);
            _sliceViews.Add(clampedSlice, views);
            return true;
        }
        catch (Exception ex)
        {
            WindowsD3D11ShaderRenderer.SetLastError($"TryGetSliceViews({clampedSlice}): {ex}");
            System.Diagnostics.Trace.TraceWarning(
                "WindowsD3D11ShaderSourceViews.TryGetSliceViews failed: {0}", ex);
            chroma?.Dispose();
            primary?.Dispose();
            views = default;
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var slice in _sliceViews.Values)
        {
            slice.ChromaView?.Dispose();
            slice.PrimaryView.Dispose();
        }

        _sliceViews.Clear();
    }

    internal readonly record struct SliceViews(
        ID3D11ShaderResourceView PrimaryView,
        ID3D11ShaderResourceView? ChromaView);
}

internal sealed class WindowsD3D11ShaderRenderer : IDisposable
{
    private static readonly ID3D11ShaderResourceView[] NullSrvs = [null!, null!];
    private static readonly ID3D11RenderTargetView[] NullRtvs = [null!];
    private static readonly Color4 OpaqueBlack = new(0f, 0f, 0f, 1f);

    private readonly ID3D11VertexShader _vertexShader;
    private readonly ID3D11PixelShader _nv12PixelShader;
    private readonly ID3D11PixelShader _rgbaPixelShader;
    private readonly ID3D11Buffer _constantBuffer;
    private readonly ID3D11SamplerState _linearSampler;
    private readonly ID3D11RasterizerState _rasterizerState;
    private readonly ID3D11BlendState _blendState;
    private readonly ID3D11ShaderResourceView[] _yuvSrvs = new ID3D11ShaderResourceView[2];
    private readonly ID3D11ShaderResourceView[] _rgbaSrvs = new ID3D11ShaderResourceView[1];
    private bool _disposed;

    private WindowsD3D11ShaderRenderer(
        ID3D11VertexShader vertexShader,
        ID3D11PixelShader nv12PixelShader,
        ID3D11PixelShader rgbaPixelShader,
        ID3D11Buffer constantBuffer,
        ID3D11SamplerState linearSampler,
        ID3D11RasterizerState rasterizerState,
        ID3D11BlendState blendState)
    {
        _vertexShader = vertexShader;
        _nv12PixelShader = nv12PixelShader;
        _rgbaPixelShader = rgbaPixelShader;
        _constantBuffer = constantBuffer;
        _linearSampler = linearSampler;
        _rasterizerState = rasterizerState;
        _blendState = blendState;
    }

    internal static string? LastError { get; private set; }

    internal static void SetLastError(string error) => LastError = error;

    internal static bool CanRender(in Texture2DDescription sourceDescription) =>
        (sourceDescription.BindFlags & BindFlags.ShaderResource) != 0 &&
        sourceDescription.SampleDescription.Count == 1 &&
        sourceDescription.Width > 0 &&
        sourceDescription.Height > 0 &&
        sourceDescription.ArraySize > 0 &&
        sourceDescription.Format is Format.NV12 or Format.P010 or Format.B8G8R8A8_UNorm or Format.R8G8B8A8_UNorm;

    internal static bool TryCreate(ID3D11Device device, out WindowsD3D11ShaderRenderer? renderer)
    {
        renderer = null;
        ID3D11VertexShader? vs = null;
        ID3D11PixelShader? psNv12 = null;
        ID3D11PixelShader? psRgba = null;
        ID3D11Buffer? cb = null;
        ID3D11SamplerState? sampler = null;
        ID3D11RasterizerState? rasterizer = null;
        ID3D11BlendState? blend = null;
        try
        {
            vs = device.CreateVertexShader(WindowsD3D11VideoShaderBytecode.VertexShader);
            psNv12 = device.CreatePixelShader(WindowsD3D11VideoShaderBytecode.Nv12PixelShader);
            psRgba = device.CreatePixelShader(WindowsD3D11VideoShaderBytecode.RgbaPixelShader);

            var cbDesc = new BufferDescription(
                checked((uint)Marshal.SizeOf<ShaderColorParams>()),
                BindFlags.ConstantBuffer,
                ResourceUsage.Dynamic,
                CpuAccessFlags.Write);
            cb = device.CreateBuffer(cbDesc);

            var samplerDesc = SamplerDescription.LinearClamp;
            sampler = device.CreateSamplerState(samplerDesc);

            var rasterizerDesc = new RasterizerDescription(CullMode.None, FillMode.Solid)
            {
                DepthClipEnable = false
            };
            rasterizer = device.CreateRasterizerState(rasterizerDesc);

            var blendDesc = BlendDescription.Opaque;
            blend = device.CreateBlendState(blendDesc);

            renderer = new WindowsD3D11ShaderRenderer(vs, psNv12, psRgba, cb, sampler, rasterizer, blend);
            return true;
        }
        catch (Exception ex)
        {
            LastError = $"TryCreate: {ex}";
            System.Diagnostics.Trace.TraceWarning("WindowsD3D11ShaderRenderer.TryCreate failed: {0}", ex);
            blend?.Dispose();
            rasterizer?.Dispose();
            sampler?.Dispose();
            cb?.Dispose();
            psRgba?.Dispose();
            psNv12?.Dispose();
            vs?.Dispose();
            return false;
        }
    }

    internal static bool TryCreateSourceViews(
        ID3D11Device device,
        ID3D11Texture2D sourceTexture,
        in Texture2DDescription sourceDescription,
        int initialSlice,
        out WindowsD3D11ShaderSourceViews? views)
    {
        views = null;
        if (!CanRender(sourceDescription))
        {
            return false;
        }

        var candidate = new WindowsD3D11ShaderSourceViews(device, sourceTexture, sourceDescription);
        if (!candidate.TryGetSliceViews(initialSlice, out _))
        {
            candidate.Dispose();
            return false;
        }

        views = candidate;
        return true;
    }

    /// <summary>
    /// Renders <paramref name="sourceViews"/> into <paramref name="targetView"/> on the 3D Engine.
    /// Caller MUST hold <see cref="WindowsD3D11DeviceSynchronizer.EnterScope"/> for the device.
    /// </summary>
    internal unsafe bool TryDraw(
        ID3D11DeviceContext context,
        WindowsD3D11ShaderSourceViews sourceViews,
        ID3D11RenderTargetView targetView,
        int sourceWidth,
        int sourceHeight,
        int destLeft,
        int destTop,
        int destWidth,
        int destHeight,
        int arraySlice,
        bool clearTarget = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!sourceViews.TryGetSliceViews(arraySlice, out var sliceViews))
        {
            return false;
        }

        var texW = Math.Max(1, sourceViews.TextureWidth);
        var texH = Math.Max(1, sourceViews.TextureHeight);
        var clampedSrcW = Math.Clamp(sourceWidth, 1, texW);
        var clampedSrcH = Math.Clamp(sourceHeight, 1, texH);
        var clampedDestW = Math.Max(1, destWidth);
        var clampedDestH = Math.Max(1, destHeight);

        var uvTexW = Math.Max(1f, texW * 0.5f);
        var uvTexH = Math.Max(1f, texH * 0.5f);
        var uvSrcW = Math.Max(1f, clampedSrcW * 0.5f);
        var uvSrcH = Math.Max(1f, clampedSrcH * 0.5f);

        var isBt709 = clampedSrcW >= 1280 || clampedSrcH >= 720;
        var isP010 = sourceViews.Format == Format.P010;

        // Enable 4-tap bilinear box downscale when shrinking by more than 2x on either axis
        // to avoid shimmering/aliasing on surveillance tile overlays and fine detail.
        var stepX = clampedSrcW > clampedDestW * 2
            ? 0.25f * (clampedSrcW / (float)clampedDestW) / texW
            : 0f;
        var stepY = clampedSrcH > clampedDestH * 2
            ? 0.25f * (clampedSrcH / (float)clampedDestH) / texH
            : 0f;

        var parameters = new ShaderColorParams
        {
            SourceUvScaleX = clampedSrcW / (float)texW,
            SourceUvScaleY = clampedSrcH / (float)texH,
            MinYUvX = 0.5f / texW,
            MinYUvY = 0.5f / texH,
            MaxYUvX = Math.Max(0.5f, clampedSrcW - 0.5f) / texW,
            MaxYUvY = Math.Max(0.5f, clampedSrcH - 0.5f) / texH,
            MinUvUvX = 0.5f / uvTexW,
            MinUvUvY = 0.5f / uvTexH,
            MaxUvUvX = Math.Max(0.5f, uvSrcW - 0.5f) / uvTexW,
            MaxUvUvY = Math.Max(0.5f, uvSrcH - 0.5f) / uvTexH,
            // Slice is selected via FirstArraySlice on the per-slice Texture2DArray SRV.
            SliceIndex = 0f,
            Reserved0 = 0f,
            YOffset = isP010 ? 4096f / 65535f : 16f / 255f,
            YScale = isP010 ? 65535f / 56064f : 255f / 219f,
            UvOffset = isP010 ? 32768f / 65535f : 128f / 255f,
            UvScale = isP010 ? 65535f / 57344f : 255f / 224f,
            RV = isBt709 ? 1.57480f : 1.40200f,
            GU = isBt709 ? -0.187324f : -0.344136f,
            GV = isBt709 ? -0.468124f : -0.714136f,
            BU = isBt709 ? 1.85560f : 1.77200f,
            FilterStepX = stepX,
            FilterStepY = stepY,
            Reserved1 = 0f,
            Reserved2 = 0f
        };

        var mapped = context.Map(_constantBuffer, 0, MapMode.WriteDiscard);
        try
        {
            *(ShaderColorParams*)mapped.DataPointer = parameters;
        }
        finally
        {
            context.Unmap(_constantBuffer, 0);
        }

        if (clearTarget)
        {
            context.ClearRenderTargetView(targetView, OpaqueBlack);
        }

        context.IASetInputLayout(null);
        context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        context.VSSetShader(_vertexShader);
        context.GSSetShader(null);
        context.HSSetShader(null);
        context.DSSetShader(null);
        context.PSSetShader(sourceViews.IsYuv ? _nv12PixelShader : _rgbaPixelShader);
        context.PSSetConstantBuffer(0, _constantBuffer);
        context.PSSetSampler(0, _linearSampler);

        if (sourceViews.IsYuv)
        {
            _yuvSrvs[0] = sliceViews.PrimaryView;
            _yuvSrvs[1] = sliceViews.ChromaView!;
            context.PSSetShaderResources(0, _yuvSrvs);
        }
        else
        {
            _rgbaSrvs[0] = sliceViews.PrimaryView;
            context.PSSetShaderResources(0, _rgbaSrvs);
        }

        context.RSSetState(_rasterizerState);
        context.RSSetViewport(destLeft, destTop, clampedDestW, clampedDestH, 0f, 1f);
        context.OMSetBlendState(_blendState);
        context.OMSetDepthStencilState(null);
        context.OMSetRenderTargets(targetView, null);

        try
        {
            context.Draw(3, 0);
            return true;
        }
        finally
        {
            // Immediately unbind SRVs and RTV so neither decoder texture slices nor
            // swapchain backbuffers retain lingering context references.
            _yuvSrvs[0] = null!;
            _yuvSrvs[1] = null!;
            _rgbaSrvs[0] = null!;
            context.PSSetShaderResources(0, NullSrvs);
            context.OMSetRenderTargets(NullRtvs, null);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _blendState.Dispose();
        _rasterizerState.Dispose();
        _linearSampler.Dispose();
        _constantBuffer.Dispose();
        _rgbaPixelShader.Dispose();
        _nv12PixelShader.Dispose();
        _vertexShader.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShaderColorParams
    {
        public float SourceUvScaleX;
        public float SourceUvScaleY;
        public float MinYUvX;
        public float MinYUvY;
        public float MaxYUvX;
        public float MaxYUvY;
        public float MinUvUvX;
        public float MinUvUvY;
        public float MaxUvUvX;
        public float MaxUvUvY;
        public float SliceIndex;
        public float Reserved0;
        public float YOffset;
        public float YScale;
        public float UvOffset;
        public float UvScale;
        public float RV;
        public float GU;
        public float GV;
        public float BU;
        public float FilterStepX;
        public float FilterStepY;
        public float Reserved1;
        public float Reserved2;
    }
}
