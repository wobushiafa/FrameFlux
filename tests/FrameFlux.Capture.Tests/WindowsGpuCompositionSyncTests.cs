using System.Diagnostics;
using System.Runtime.InteropServices;
using FrameFlux.Rendering.Windows;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.Direct3D9;
using Vortice.DXGI;
using Xunit;

namespace FrameFlux.Capture.Tests;

public sealed class WindowsGpuCompositionSyncTests
{
    private const int Width = 1280;
    private const int Height = 720;

    [Fact]
    public void SharedComposition_RapidAlternatingBgraFrames_HasZeroTornTilesAcrossD3D9AndMil()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var verifier = D3D9MilVerificationContext.TryCreate(Width, Height);
        if (verifier is null)
        {
            return;
        }

        const int frameBytes = Width * Height * 4;
        var redBuffer = Marshal.AllocHGlobal(frameBytes);
        var blueBuffer = Marshal.AllocHGlobal(frameBytes);
        try
        {
            FillSolidBgra(redBuffer, Width * Height, 0xFFFF0000u);
            FillSolidBgra(blueBuffer, Width * Height, 0xFF0000FFu);

            using var pool = new WindowsCaptureD3D11TexturePool();
            using var composition = new WindowsD3D11CompositionTexture(
                WindowsD3D11CompositionSynchronization.Shared);

            for (var frameIndex = 0; frameIndex < 60; frameIndex++)
            {
                var isEven = (frameIndex & 1) == 0;
                var sourceBuffer = isEven ? redBuffer : blueBuffer;
                var expectedPixel = isEven ? 0xFFFF0000u : 0xFF0000FFu;

                Assert.True(pool.TryUploadBgraFrame(
                    sourceBuffer,
                    Width,
                    Height,
                    Width * 4,
                    out var lease));
                using (lease)
                {
                    Assert.NotNull(lease);
                    Assert.True(lease!.TryGetD3D11Texture(out var d3d11Frame));
                    Assert.True(composition.TryPresent(
                        Width,
                        Height,
                        Width,
                        Height,
                        d3d11Frame,
                        out var composed));

                    var badPixels = verifier.CopyViaD3D9AndCountBadPixelsOnMil(
                        composed.SharedHandle,
                        pixel => pixel != expectedPixel);

                    Assert.Equal(0, badPixels);
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(redBuffer);
            Marshal.FreeHGlobal(blueBuffer);
        }
    }

    [Fact]
    public void SharedComposition_RapidAlternatingNv12Frames_HasZeroTornTilesAcrossD3D9AndMil()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var verifier = D3D9MilVerificationContext.TryCreate(Width, Height);
        if (verifier is null)
        {
            return;
        }

        ID3D11Device? device = null;
        ID3D11DeviceContext? context = null;
        try
        {
            var result = D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0],
                out device,
                out context);
            if (result.Failure || device is null || context is null)
            {
                return;
            }
        }
        catch
        {
            device?.Dispose();
            context?.Dispose();
            return;
        }

        using (device)
        using (context)
        using (var mt = device.QueryInterfaceOrNull<ID3D11Multithread>())
        {
            mt?.SetMultithreadProtected(true);

            using var nv12Array = device.CreateTexture2D(new Texture2DDescription
            {
                Width = Width,
                Height = Height,
                MipLevels = 1,
                ArraySize = 2,
                Format = Vortice.DXGI.Format.NV12,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.Decoder
            });

            using var staging = device.CreateTexture2D(new Texture2DDescription
            {
                Width = Width,
                Height = Height,
                MipLevels = 1,
                ArraySize = 2,
                Format = Vortice.DXGI.Format.NV12,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                CPUAccessFlags = CpuAccessFlags.Write
            });

            UploadSolidNv12Slice(context, staging, nv12Array, slice: 0, luma: 235);
            UploadSolidNv12Slice(context, staging, nv12Array, slice: 1, luma: 16);
            context.Flush();

            using var composition = new WindowsD3D11CompositionTexture(
                WindowsD3D11CompositionSynchronization.Shared);

            for (var frameIndex = 0; frameIndex < 40; frameIndex++)
            {
                var slice = frameIndex & 1;
                var expectBright = slice == 0;
                var d3d11Frame = new MediaD3D11TextureBuffer(nv12Array.NativePointer, slice);

                Assert.True(composition.TryPresent(
                    Width,
                    Height,
                    Width,
                    Height,
                    d3d11Frame,
                    out var composed));

                var badPixels = verifier.CopyViaD3D9AndCountBadPixelsOnMil(
                    composed.SharedHandle,
                    pixel =>
                    {
                        var red = (byte)((pixel >> 16) & 0xFF);
                        return expectBright ? red < 200 : red > 40;
                    });

                Assert.Equal(0, badPixels);
            }
        }
    }

    [Fact]
    public unsafe void Pool_TryUploadNv12Frame_ComposesZeroTornTilesAcrossD3D9AndMil()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var verifier = D3D9MilVerificationContext.TryCreate(Width, Height);
        if (verifier is null)
        {
            return;
        }

        var nv12Bytes = Width * Height * 3 / 2;
        var brightNv12 = Marshal.AllocHGlobal(nv12Bytes);
        var darkNv12 = Marshal.AllocHGlobal(nv12Bytes);
        try
        {
            new Span<byte>((void*)brightNv12, Width * Height).Fill(235);
            new Span<byte>((void*)(brightNv12 + (Width * Height)), Width * (Height / 2)).Fill(128);
            new Span<byte>((void*)darkNv12, Width * Height).Fill(16);
            new Span<byte>((void*)(darkNv12 + (Width * Height)), Width * (Height / 2)).Fill(128);

            using var pool = new WindowsCaptureD3D11TexturePool();
            using var composition = new WindowsD3D11CompositionTexture(
                WindowsD3D11CompositionSynchronization.Shared);

            for (var frameIndex = 0; frameIndex < 30; frameIndex++)
            {
                var expectBright = (frameIndex & 1) == 0;
                var src = expectBright ? brightNv12 : darkNv12;

                // Alternate between contiguous positive-stride and bottom-up negative-stride uploads
                var useNegativeStride = (frameIndex & 2) != 0;
                IntPtr yPtr;
                IntPtr uvPtr;
                int stride;
                if (useNegativeStride)
                {
                    yPtr = src + (Width * (Height - 1));
                    uvPtr = src + (Width * Height) + (Width * ((Height / 2) - 1));
                    stride = -Width;
                }
                else
                {
                    yPtr = src;
                    uvPtr = src + (Width * Height);
                    stride = Width;
                }

                Assert.True(pool.TryUploadNv12Frame(yPtr, stride, uvPtr, stride, Width, Height, out var lease));
                using (lease)
                {
                    Assert.NotNull(lease);
                    Assert.Equal(MediaPixelFormat.Nv12, lease!.PixelFormat);
                    Assert.True(lease.TryGetD3D11Texture(out var d3d11Frame));
                    Assert.True(composition.TryPresent(
                        Width,
                        Height,
                        Width,
                        Height,
                        d3d11Frame,
                        out var composed));

                    var badPixels = verifier.CopyViaD3D9AndCountBadPixelsOnMil(
                        composed.SharedHandle,
                        pixel =>
                        {
                            var red = (byte)((pixel >> 16) & 0xFF);
                            return expectBright ? red < 200 : red > 40;
                        });

                    Assert.Equal(0, badPixels);
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(brightNv12);
            Marshal.FreeHGlobal(darkNv12);
        }
    }

    [Fact]
    public unsafe void KeyedMutexComposition_RapidAlternatingNv12Frames_HasZeroTornTilesAcrossD3D11Devices()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        ID3D11Device? consumerDevice = null;
        ID3D11DeviceContext? consumerContext = null;
        try
        {
            var result = D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0],
                out consumerDevice,
                out consumerContext);
            if (result.Failure || consumerDevice is null || consumerContext is null)
            {
                return;
            }
        }
        catch
        {
            consumerDevice?.Dispose();
            consumerContext?.Dispose();
            return;
        }

        var nv12Bytes = Width * Height * 3 / 2;
        var brightNv12 = Marshal.AllocHGlobal(nv12Bytes);
        var darkNv12 = Marshal.AllocHGlobal(nv12Bytes);
        const int frameCount = 30;
        var copies = new ID3D11Texture2D?[frameCount];
        try
        {
            new Span<byte>((void*)brightNv12, Width * Height).Fill(235);
            new Span<byte>((void*)(brightNv12 + (Width * Height)), Width * (Height / 2)).Fill(128);
            new Span<byte>((void*)darkNv12, Width * Height).Fill(16);
            new Span<byte>((void*)(darkNv12 + (Width * Height)), Width * (Height / 2)).Fill(128);

            using (consumerDevice)
            using (consumerContext)
            using (var pool = new WindowsCaptureD3D11TexturePool())
            using (var composition = new WindowsD3D11CompositionTexture(
                       WindowsD3D11CompositionSynchronization.KeyedMutex))
            using (var readbackStaging = consumerDevice.CreateTexture2D(new Texture2DDescription
            {
                Width = Width,
                Height = Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Vortice.DXGI.Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                CPUAccessFlags = CpuAccessFlags.Read
            }))
            {
                ID3D11Texture2D? openedShared = null;
                IDXGIKeyedMutex? consumerMutex = null;
                IntPtr openedHandle = IntPtr.Zero;
                try
                {
                    // Queue all frames back-to-back without per-frame CPU readback stalls.
                    for (var frameIndex = 0; frameIndex < frameCount; frameIndex++)
                    {
                        var expectBright = (frameIndex & 1) == 0;
                        var src = expectBright ? brightNv12 : darkNv12;

                        Assert.True(pool.TryUploadNv12Frame(
                            src,
                            Width,
                            src + (Width * Height),
                            Width,
                            Width,
                            Height,
                            out var lease));
                        using (lease)
                        {
                            Assert.NotNull(lease);
                            Assert.True(lease!.TryGetD3D11Texture(out var d3d11Frame));
                            Assert.True(composition.TryPresent(
                                Width,
                                Height,
                                Width,
                                Height,
                                d3d11Frame,
                                out var composed));

                            if (openedShared is null || openedHandle != composed.SharedHandle)
                            {
                                consumerMutex?.Dispose();
                                openedShared?.Dispose();
                                openedShared = consumerDevice.OpenSharedResource<ID3D11Texture2D>(composed.SharedHandle);
                                consumerMutex = openedShared.QueryInterface<IDXGIKeyedMutex>();
                                openedHandle = composed.SharedHandle;
                            }

                            var copy = consumerDevice.CreateTexture2D(new Texture2DDescription
                            {
                                Width = Width,
                                Height = Height,
                                MipLevels = 1,
                                ArraySize = 1,
                                Format = Vortice.DXGI.Format.B8G8R8A8_UNorm,
                                SampleDescription = new SampleDescription(1, 0),
                                Usage = ResourceUsage.Default,
                                BindFlags = BindFlags.ShaderResource
                            });
                            copies[frameIndex] = copy;

                            consumerMutex!.AcquireSync(1, 100);
                            try
                            {
                                consumerContext.CopyResource(copy, openedShared);
                                consumerContext.Flush();
                            }
                            finally
                            {
                                consumerMutex.ReleaseSync(0);
                            }
                        }
                    }

                    for (var frameIndex = 0; frameIndex < frameCount; frameIndex++)
                    {
                        var expectBright = (frameIndex & 1) == 0;
                        consumerContext.CopyResource(readbackStaging, copies[frameIndex]!);
                        var mapped = consumerContext.Map(readbackStaging, 0, MapMode.Read);
                        var badPixels = 0;
                        try
                        {
                            var basePtr = (byte*)mapped.DataPointer;
                            for (var y = 0; y < Height; y++)
                            {
                                var row = (uint*)(basePtr + (y * mapped.RowPitch));
                                for (var x = 0; x < Width; x++)
                                {
                                    var red = (byte)((row[x] >> 16) & 0xFF);
                                    if (expectBright ? red < 200 : red > 40)
                                    {
                                        badPixels++;
                                    }
                                }
                            }
                        }
                        finally
                        {
                            consumerContext.Unmap(readbackStaging, 0);
                        }

                        Assert.Equal(0, badPixels);
                    }
                }
                finally
                {
                    consumerMutex?.Dispose();
                    openedShared?.Dispose();
                    for (var i = 0; i < copies.Length; i++)
                    {
                        copies[i]?.Dispose();
                    }
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(brightNv12);
            Marshal.FreeHGlobal(darkNv12);
        }
    }

    [Fact]
    public unsafe void Pool_TryCopyGpuTexture_SynchronizesBeforeSourceOverwriteAndRejectsKeyedMutex()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var pool = new WindowsCaptureD3D11TexturePool();
        if (!pool.TryGetDeviceNativePointer(out var devicePtr))
        {
            return;
        }

        using var device = new ID3D11Device(devicePtr);
        using var context = device.ImmediateContext;
        using var sourceTex = device.CreateTexture2D(new Texture2DDescription
        {
            Width = Width,
            Height = Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Vortice.DXGI.Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget
        });
        using var keyedMutexSource = device.CreateTexture2D(new Texture2DDescription
        {
            Width = Width,
            Height = Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Vortice.DXGI.Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
            MiscFlags = ResourceOptionFlags.SharedKeyedMutex
        });
        using var readback = device.CreateTexture2D(new Texture2DDescription
        {
            Width = Width,
            Height = Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Vortice.DXGI.Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read
        });

        Assert.False(pool.TryCopyGpuTexture(keyedMutexSource.NativePointer, 0, Width, Height, out var rejectedLease));
        Assert.Null(rejectedLease);

        const int frameBytes = Width * Height * 4;
        var redBuffer = Marshal.AllocHGlobal(frameBytes);
        var blueBuffer = Marshal.AllocHGlobal(frameBytes);
        try
        {
            FillSolidBgra(redBuffer, Width * Height, 0xFFFF0000u);
            FillSolidBgra(blueBuffer, Width * Height, 0xFF0000FFu);

            for (var i = 0; i < 16; i++)
            {
                var isEven = (i & 1) == 0;
                var expectedPixel = isEven ? 0xFFFF0000u : 0xFF0000FFu;
                var initialBuffer = isEven ? redBuffer : blueBuffer;
                var overwriteBuffer = isEven ? blueBuffer : redBuffer;

                context.UpdateSubresource(sourceTex, 0, null, initialBuffer, Width * 4, 0);
                context.Flush();

                Assert.True(pool.TryCopyGpuTexture(sourceTex.NativePointer, 0, Width, Height, out var lease));
                using (lease)
                {
                    // Immediately overwrite source texture (simulating Media Foundation / FrameServer reuse).
                    context.UpdateSubresource(sourceTex, 0, null, overwriteBuffer, Width * 4, 0);
                    context.Flush();

                    Assert.NotNull(lease);
                    Assert.True(lease!.TryGetD3D11Texture(out var copied));
                    Marshal.AddRef(copied.Texture);
                    using var copiedTex = new ID3D11Texture2D(copied.Texture);
                    context.CopySubresourceRegion(readback, 0, 0, 0, 0, copiedTex, (uint)copied.ArraySlice);
                    var mapped = context.Map(readback, 0, MapMode.Read);
                    var badPixels = 0;
                    try
                    {
                        var basePtr = (byte*)mapped.DataPointer;
                        for (var y = 0; y < Height; y++)
                        {
                            var row = (uint*)(basePtr + (y * mapped.RowPitch));
                            for (var x = 0; x < Width; x++)
                            {
                                if (row[x] != expectedPixel)
                                {
                                    badPixels++;
                                }
                            }
                        }
                    }
                    finally
                    {
                        context.Unmap(readback, 0);
                    }

                    Assert.Equal(0, badPixels);
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(redBuffer);
            Marshal.FreeHGlobal(blueBuffer);
        }
    }

    [Fact]
    public void CapturePool_DeviceSharingAndSliceCountProfiles_WorkAsConfigured()
    {
        Assert.Equal(4, WindowsCaptureD3D11TexturePool.ResolveSliceCount(
            new MediaVideoOptions { HardwareMemoryProfile = MediaHardwareMemoryProfile.LowMemory }));
        Assert.Equal(6, WindowsCaptureD3D11TexturePool.ResolveSliceCount(
            new MediaVideoOptions { HardwareMemoryProfile = MediaHardwareMemoryProfile.Balanced }));
        Assert.Equal(12, WindowsCaptureD3D11TexturePool.ResolveSliceCount(
            new MediaVideoOptions { HardwareMemoryProfile = MediaHardwareMemoryProfile.HighQuality }));
        Assert.Equal(9, WindowsCaptureD3D11TexturePool.ResolveSliceCount(
            new MediaVideoOptions { ExtraHardwareFrames = 7 }));

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var sharedPool1 = new WindowsCaptureD3D11TexturePool(sliceCount: 4, shareDevice: true);
        using var sharedPool2 = new WindowsCaptureD3D11TexturePool(sliceCount: 6, shareDevice: true);
        using var dedicatedPool = new WindowsCaptureD3D11TexturePool(sliceCount: 4, shareDevice: false);

        if (!sharedPool1.TryGetDeviceNativePointer(out var sharedPtr1))
        {
            return;
        }

        IntPtr sharedPtr2 = IntPtr.Zero;
        IntPtr dedicatedPtr = IntPtr.Zero;
        try
        {
            Assert.True(sharedPool2.TryGetDeviceNativePointer(out sharedPtr2));
            Assert.True(dedicatedPool.TryGetDeviceNativePointer(out dedicatedPtr));

            Assert.Equal(sharedPtr1, sharedPtr2);
            Assert.NotEqual(sharedPtr1, dedicatedPtr);
            Assert.Equal(4, sharedPool1.SliceCount);
            Assert.Equal(6, sharedPool2.SliceCount);
        }
        finally
        {
            Marshal.Release(sharedPtr1);
            if (sharedPtr2 != IntPtr.Zero) Marshal.Release(sharedPtr2);
            if (dedicatedPtr != IntPtr.Zero) Marshal.Release(dedicatedPtr);
        }
    }

    [Fact]
    public unsafe void SharedStagingTexture_MultiStreamConcurrentNv12Composition_SharesOneScratchWithZeroCrossTalk()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        const int streamCount = 4;
        const int testWidth = 640;
        const int testHeight = 360;
        byte[] streamLumas = [235, 175, 95, 16];

        ID3D11Device? sharedDevice = null;
        ID3D11DeviceContext? sharedContext = null;
        ID3D11Device? consumerDevice = null;
        ID3D11DeviceContext? consumerContext = null;
        try
        {
            var r1 = D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0],
                out sharedDevice,
                out sharedContext);
            var r2 = D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0],
                out consumerDevice,
                out consumerContext);
            if (r1.Failure || r2.Failure || sharedDevice is null || sharedContext is null ||
                consumerDevice is null || consumerContext is null)
            {
                sharedContext?.Dispose();
                sharedDevice?.Dispose();
                consumerContext?.Dispose();
                consumerDevice?.Dispose();
                return;
            }
        }
        catch
        {
            sharedContext?.Dispose();
            sharedDevice?.Dispose();
            consumerContext?.Dispose();
            consumerDevice?.Dispose();
            return;
        }

        using (sharedDevice)
        using (sharedContext)
        using (consumerDevice)
        using (consumerContext)
        using (var mt = sharedDevice.QueryInterfaceOrNull<ID3D11Multithread>())
        using (var nv12Array = sharedDevice.CreateTexture2D(new Texture2DDescription
        {
            Width = testWidth,
            Height = testHeight,
            MipLevels = 1,
            ArraySize = streamCount,
            Format = Vortice.DXGI.Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.Decoder
        }))
        using (var uploadStaging = sharedDevice.CreateTexture2D(new Texture2DDescription
        {
            Width = testWidth,
            Height = testHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = Vortice.DXGI.Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Write
        }))
        using (var readbackStaging = consumerDevice.CreateTexture2D(new Texture2DDescription
        {
            Width = testWidth,
            Height = testHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = Vortice.DXGI.Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read
        }))
        {
            mt?.SetMultithreadProtected(true);
            for (var s = 0; s < streamCount; s++)
            {
                var mapped = sharedContext.Map(uploadStaging, 0, MapMode.Write);
                try
                {
                    var ptr = (byte*)mapped.DataPointer;
                    for (var y = 0; y < testHeight; y++)
                    {
                        new Span<byte>(ptr + (y * mapped.RowPitch), testWidth).Fill(streamLumas[s]);
                    }

                    for (var y = 0; y < testHeight / 2; y++)
                    {
                        new Span<byte>(ptr + ((testHeight + y) * mapped.RowPitch), testWidth).Fill(128);
                    }
                }
                finally
                {
                    sharedContext.Unmap(uploadStaging, 0);
                }

                sharedContext.CopySubresourceRegion(nv12Array, (uint)s, 0, 0, 0, uploadStaging, 0);
            }
            sharedContext.Flush();

            var compositions = new WindowsD3D11CompositionTexture[streamCount];
            var openedShared = new ID3D11Texture2D?[streamCount];
            var consumerMutexes = new IDXGIKeyedMutex?[streamCount];
            var dedicatedComposition = new WindowsD3D11CompositionTexture(
                WindowsD3D11CompositionSynchronization.Shared,
                shareStagingTexture: false);

            try
            {
                for (var s = 0; s < streamCount; s++)
                {
                    compositions[s] = new WindowsD3D11CompositionTexture(
                        WindowsD3D11CompositionSynchronization.KeyedMutex,
                        shareStagingTexture: true);
                }

                for (var round = 0; round < 10; round++)
                {
                    // Present all 4 streams back-to-back on the shared device & shared scratch texture.
                    for (var s = 0; s < streamCount; s++)
                    {
                        var slice = (s + round) % streamCount;
                        var frame = new MediaD3D11TextureBuffer(nv12Array.NativePointer, slice);
                        Assert.True(compositions[s].TryPresent(
                            testWidth,
                            testHeight,
                            testWidth,
                            testHeight,
                            frame,
                            out var composed));

                        if (openedShared[s] is null)
                        {
                            openedShared[s] = consumerDevice.OpenSharedResource<ID3D11Texture2D>(composed.SharedHandle);
                            consumerMutexes[s] = openedShared[s]!.QueryInterface<IDXGIKeyedMutex>();
                        }
                    }

                    // All 4 shared-staging compositions must reference the exact same native scratch texture.
                    var sharedScratchPtr = compositions[0].VideoOutputTexturePointer;
                    Assert.NotEqual(IntPtr.Zero, sharedScratchPtr);
                    for (var s = 1; s < streamCount; s++)
                    {
                        Assert.Equal(sharedScratchPtr, compositions[s].VideoOutputTexturePointer);
                    }

                    // Verify dedicated-staging composition allocates its own distinct scratch texture.
                    Assert.True(dedicatedComposition.TryPresent(
                        testWidth,
                        testHeight,
                        testWidth,
                        testHeight,
                        new MediaD3D11TextureBuffer(nv12Array.NativePointer, 0),
                        out _));
                    Assert.NotEqual(IntPtr.Zero, dedicatedComposition.VideoOutputTexturePointer);
                    Assert.NotEqual(sharedScratchPtr, dedicatedComposition.VideoOutputTexturePointer);
                    Assert.True(WindowsD3D11SharedStagingTexturePool.Shared.ActiveTextureCount >= 1);

                    // Read back each stream's output and verify zero cross-stream bleed.
                    for (var s = 0; s < streamCount; s++)
                    {
                        var expectedSlice = (s + round) % streamCount;
                        var expectedRgb = (int)Math.Round((streamLumas[expectedSlice] - 16) * (255.0 / 219.0));

                        consumerMutexes[s]!.AcquireSync(1, 100);
                        try
                        {
                            consumerContext.CopyResource(readbackStaging, openedShared[s]!);
                            consumerContext.Flush();
                        }
                        finally
                        {
                            consumerMutexes[s]!.ReleaseSync(0);
                        }

                        var mapped = consumerContext.Map(readbackStaging, 0, MapMode.Read);
                        var badPixels = 0;
                        try
                        {
                            var basePtr = (byte*)mapped.DataPointer;
                            for (var y = 0; y < testHeight; y += 8)
                            {
                                var row = (uint*)(basePtr + (y * mapped.RowPitch));
                                for (var x = 0; x < testWidth; x += 8)
                                {
                                    var red = (int)((row[x] >> 16) & 0xFF);
                                    if (Math.Abs(red - expectedRgb) > 25)
                                    {
                                        badPixels++;
                                    }
                                }
                            }
                        }
                        finally
                        {
                            consumerContext.Unmap(readbackStaging, 0);
                        }

                        Assert.Equal(0, badPixels);
                    }
                }
            }
            finally
            {
                dedicatedComposition.Dispose();
                for (var s = 0; s < streamCount; s++)
                {
                    consumerMutexes[s]?.Dispose();
                    openedShared[s]?.Dispose();
                    compositions[s]?.Dispose();
                }
            }

            Assert.Equal(0, WindowsD3D11SharedStagingTexturePool.Shared.ActiveTextureCount);
        }
    }

    [Fact]
    public unsafe void SharedComposition_HardwareDownscaleAndDynamicResize_ProducesZeroBadPixels()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        ID3D11Device? consumerDevice = null;
        ID3D11DeviceContext? consumerContext = null;
        try
        {
            var result = D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0],
                out consumerDevice,
                out consumerContext);
            if (result.Failure || consumerDevice is null || consumerContext is null)
            {
                consumerContext?.Dispose();
                consumerDevice?.Dispose();
                return;
            }
        }
        catch
        {
            consumerContext?.Dispose();
            consumerDevice?.Dispose();
            return;
        }

        var nv12Bytes = Width * Height * 3 / 2;
        var brightNv12 = Marshal.AllocHGlobal(nv12Bytes);
        var redBgraBytes = Width * Height * 4;
        var redBgra = Marshal.AllocHGlobal(redBgraBytes);
        try
        {
            new Span<byte>((void*)brightNv12, Width * Height).Fill(235);
            new Span<byte>((void*)(brightNv12 + (Width * Height)), Width * (Height / 2)).Fill(128);
            FillSolidBgra(redBgra, Width * Height, 0xFFFF0000u);

            using (consumerDevice)
            using (consumerContext)
            using (var pool = new WindowsCaptureD3D11TexturePool(sliceCount: 4, shareDevice: true))
            using (var composition = new WindowsD3D11CompositionTexture(
                       WindowsD3D11CompositionSynchronization.KeyedMutex,
                       shareStagingTexture: true))
            {
                (int OutWidth, int OutHeight, bool UseBgra)[] stages =
                [
                    (512, 288, false),
                    (Width, Height, false),
                    (384, 216, false),
                    (512, 288, true)
                ];

                long previousGeneration = 0;
                foreach (var (outW, outH, useBgra) in stages)
                {
                    CaptureMediaFrameLease? lease;
                    if (useBgra)
                    {
                        Assert.True(pool.TryUploadBgraFrame(redBgra, Width, Height, Width * 4, out lease));
                    }
                    else
                    {
                        Assert.True(pool.TryUploadNv12Frame(
                            brightNv12, Width, brightNv12 + (Width * Height), Width, Width, Height, out lease));
                    }

                    using (lease)
                    {
                        Assert.NotNull(lease);
                        Assert.True(lease!.TryGetD3D11Texture(out var d3d11Frame));
                        if (previousGeneration > 0)
                        {
                            Assert.True(composition.RequiresReset(Width, Height, outW, outH, d3d11Frame));
                            composition.Reset();
                        }

                        Assert.True(composition.TryPresent(
                            Width, Height, outW, outH, d3d11Frame, out var composed));
                        Assert.Equal(outW, composed.Width);
                        Assert.Equal(outH, composed.Height);
                        Assert.True(composed.Generation > previousGeneration);
                        previousGeneration = composed.Generation;

                        using var opened = consumerDevice.OpenSharedResource<ID3D11Texture2D>(composed.SharedHandle);
                        using var mutex = opened.QueryInterface<IDXGIKeyedMutex>();
                        using var readback = consumerDevice.CreateTexture2D(new Texture2DDescription
                        {
                            Width = (uint)outW,
                            Height = (uint)outH,
                            MipLevels = 1,
                            ArraySize = 1,
                            Format = Vortice.DXGI.Format.B8G8R8A8_UNorm,
                            SampleDescription = new SampleDescription(1, 0),
                            Usage = ResourceUsage.Staging,
                            CPUAccessFlags = CpuAccessFlags.Read
                        });

                        mutex.AcquireSync(1, 100);
                        try
                        {
                            consumerContext.CopyResource(readback, opened);
                            consumerContext.Flush();
                        }
                        finally
                        {
                            mutex.ReleaseSync(0);
                        }

                        var mapped = consumerContext.Map(readback, 0, MapMode.Read);
                        var badPixels = 0;
                        try
                        {
                            var basePtr = (byte*)mapped.DataPointer;
                            for (var y = 0; y < outH; y += 4)
                            {
                                var row = (uint*)(basePtr + (y * mapped.RowPitch));
                                for (var x = 0; x < outW; x += 4)
                                {
                                    var pixel = row[x];
                                    var red = (byte)((pixel >> 16) & 0xFF);
                                    var blue = (byte)(pixel & 0xFF);
                                    if (useBgra)
                                    {
                                        if (red < 240 || blue > 15) badPixels++;
                                    }
                                    else
                                    {
                                        if (red < 200) badPixels++;
                                    }
                                }
                            }
                        }
                        finally
                        {
                            consumerContext.Unmap(readback, 0);
                        }

                        Assert.Equal(0, badPixels);
                    }
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(brightNv12);
            Marshal.FreeHGlobal(redBgra);
        }
    }

    [Fact]
    public unsafe void ShaderPipeline_MultiStreamSrvNv12_UsesZeroVideoProcessorsZeroStagingAccurateColorAndEdgeClamp()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // 640x368 padded texture (simulating H.264 16px alignment for 640x360),
        // with bright green poison data in padding rows 360..367 to verify UV half-pixel edge clamping.
        const int streamCount = 4;
        const int activeWidth = 640;
        const int activeHeight = 360;
        const int paddedHeight = 368;
        // BT.601 limited-range test colors: (Y, U, V) -> expected (R, G, B)
        // Red:   Y=81,  U=90,  V=240 -> (255, 0, 0)
        // Green: Y=145, U=54,  V=34  -> (0, 255, 0)
        // Blue:  Y=41,  U=240, V=110 -> (0, 0, 255)
        // White: Y=235, U=128, V=128 -> (255, 255, 255)
        (byte Y, byte U, byte V, byte ExpR, byte ExpG, byte ExpB)[] palette =
        [
            (81, 90, 240, 255, 0, 0),
            (145, 54, 34, 0, 255, 0),
            (41, 240, 110, 0, 0, 255),
            (235, 128, 128, 255, 255, 255)
        ];

        ID3D11Device? sharedDevice = null;
        ID3D11DeviceContext? sharedContext = null;
        ID3D11Device? consumerDevice = null;
        ID3D11DeviceContext? consumerContext = null;
        try
        {
            var r1 = D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0],
                out sharedDevice,
                out sharedContext);
            var r2 = D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0],
                out consumerDevice,
                out consumerContext);
            if (r1.Failure || r2.Failure || sharedDevice is null || sharedContext is null ||
                consumerDevice is null || consumerContext is null)
            {
                sharedContext?.Dispose();
                sharedDevice?.Dispose();
                consumerContext?.Dispose();
                consumerDevice?.Dispose();
                return;
            }
        }
        catch
        {
            sharedContext?.Dispose();
            sharedDevice?.Dispose();
            consumerContext?.Dispose();
            consumerDevice?.Dispose();
            return;
        }

        using (sharedDevice)
        using (sharedContext)
        using (consumerDevice)
        using (consumerContext)
        using (var mt = sharedDevice.QueryInterfaceOrNull<ID3D11Multithread>())
        using (var nv12Array = sharedDevice.CreateTexture2D(new Texture2DDescription
        {
            Width = activeWidth,
            Height = paddedHeight,
            MipLevels = 1,
            ArraySize = streamCount,
            Format = Vortice.DXGI.Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.Decoder
        }))
        using (var uploadStaging = sharedDevice.CreateTexture2D(new Texture2DDescription
        {
            Width = activeWidth,
            Height = paddedHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = Vortice.DXGI.Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Write
        }))
        {
            mt?.SetMultithreadProtected(true);
            for (var s = 0; s < streamCount; s++)
            {
                var (yVal, uVal, vVal, _, _, _) = palette[s];
                var mapped = sharedContext.Map(uploadStaging, 0, MapMode.Write);
                try
                {
                    var ptr = (byte*)mapped.DataPointer;
                    for (var y = 0; y < paddedHeight; y++)
                    {
                        var row = new Span<byte>(ptr + (y * mapped.RowPitch), activeWidth);
                        // Active area uses slice color; padding rows 360..367 use poison bright green Y=145.
                        row.Fill(y < activeHeight ? yVal : (byte)145);
                    }

                    for (var y = 0; y < paddedHeight / 2; y++)
                    {
                        var row = ptr + ((paddedHeight + y) * mapped.RowPitch);
                        var isActive = y < activeHeight / 2;
                        var u = isActive ? uVal : (byte)0;
                        var v = isActive ? vVal : (byte)0;
                        for (var x = 0; x < activeWidth; x += 2)
                        {
                            row[x] = u;
                            row[x + 1] = v;
                        }
                    }
                }
                finally
                {
                    sharedContext.Unmap(uploadStaging, 0);
                }

                sharedContext.CopySubresourceRegion(nv12Array, (uint)s, 0, 0, 0, uploadStaging, 0);
            }
            sharedContext.Flush();

            var baselineProcessors = WindowsD3D11SharedVideoProcessorPool.Shared.ActiveProcessorCount;
            var baselineStaging = WindowsD3D11SharedStagingTexturePool.Shared.ActiveTextureCount;
            var compositions = new WindowsD3D11CompositionTexture[streamCount];

            try
            {
                for (var s = 0; s < streamCount; s++)
                {
                    compositions[s] = new WindowsD3D11CompositionTexture(
                        WindowsD3D11CompositionSynchronization.KeyedMutex,
                        shareStagingTexture: true);
                }

                // Test both 1:1 (640x360) and 4x anti-aliased downscale (160x90) on the shader path.
                (int OutW, int OutH)[] outputSizes = [(activeWidth, activeHeight), (160, 90)];
                foreach (var (outW, outH) in outputSizes)
                {
                    using var readback = consumerDevice.CreateTexture2D(new Texture2DDescription
                    {
                        Width = (uint)outW,
                        Height = (uint)outH,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = Vortice.DXGI.Format.B8G8R8A8_UNorm,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Staging,
                        CPUAccessFlags = CpuAccessFlags.Read
                    });

                    for (var s = 0; s < streamCount; s++)
                    {
                        var frame = new MediaD3D11TextureBuffer(nv12Array.NativePointer, s);
                        Assert.True(compositions[s].TryPresent(
                            activeWidth,
                            activeHeight,
                            outW,
                            outH,
                            frame,
                            out var composed));

                        Assert.True(
                            compositions[s].IsUsingShaderPipeline,
                            $"Shader pipeline not active. LastError={WindowsD3D11ShaderRenderer.LastError}");
                        Assert.Equal(IntPtr.Zero, compositions[s].VideoProcessorPointer);
                        Assert.Equal(IntPtr.Zero, compositions[s].VideoOutputTexturePointer);
                        Assert.Equal(baselineProcessors, WindowsD3D11SharedVideoProcessorPool.Shared.ActiveProcessorCount);
                        Assert.Equal(baselineStaging, WindowsD3D11SharedStagingTexturePool.Shared.ActiveTextureCount);

                        using var opened = consumerDevice.OpenSharedResource<ID3D11Texture2D>(composed.SharedHandle);
                        using var mutex = opened.QueryInterface<IDXGIKeyedMutex>();
                        mutex.AcquireSync(1, 100);
                        try
                        {
                            consumerContext.CopyResource(readback, opened);
                            consumerContext.Flush();
                        }
                        finally
                        {
                            mutex.ReleaseSync(0);
                        }

                        var (_, _, _, expR, expG, expB) = palette[s];
                        var mapped = consumerContext.Map(readback, 0, MapMode.Read);
                        var badPixels = 0;
                        try
                        {
                            var basePtr = (byte*)mapped.DataPointer;
                            // Check interior AND the exact bottom row (outH - 1) to prove zero padding bleed!
                            for (var y = 0; y < outH; y++)
                            {
                                if (y != 0 && y != outH / 2 && y != outH - 1)
                                {
                                    continue;
                                }

                                var row = (uint*)(basePtr + (y * mapped.RowPitch));
                                for (var x = 0; x < outW; x += 4)
                                {
                                    var pixel = row[x];
                                    var a = (byte)((pixel >> 24) & 0xFF);
                                    var r = (byte)((pixel >> 16) & 0xFF);
                                    var g = (byte)((pixel >> 8) & 0xFF);
                                    var b = (byte)(pixel & 0xFF);
                                    if (a != 255 ||
                                        Math.Abs(r - expR) > 12 ||
                                        Math.Abs(g - expG) > 12 ||
                                        Math.Abs(b - expB) > 12)
                                    {
                                        badPixels++;
                                    }
                                }
                            }
                        }
                        finally
                        {
                            consumerContext.Unmap(readback, 0);
                        }

                        Assert.Equal(0, badPixels);
                    }

                    // All 4 streams on the same device must share 1 shader renderer.
                    Assert.Equal(1, WindowsD3D11ShaderRendererPool.Shared.ActiveRendererCount);
                }
            }
            finally
            {
                for (var s = 0; s < streamCount; s++)
                {
                    compositions[s]?.Dispose();
                }
            }

            Assert.Equal(0, WindowsD3D11ShaderRendererPool.Shared.ActiveRendererCount);

            // Also verify a standalone non-array (ArraySize == 1) NV12 texture works on the shader path.
            using var singleNv12 = sharedDevice.CreateTexture2D(new Texture2DDescription
            {
                Width = activeWidth,
                Height = activeHeight,
                MipLevels = 1,
                ArraySize = 1,
                Format = Vortice.DXGI.Format.NV12,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource | BindFlags.Decoder
            });
            using var singleComp = new WindowsD3D11CompositionTexture(
                WindowsD3D11CompositionSynchronization.KeyedMutex,
                shareStagingTexture: true);
            Assert.True(singleComp.TryPresent(
                activeWidth,
                activeHeight,
                activeWidth,
                activeHeight,
                new MediaD3D11TextureBuffer(singleNv12.NativePointer, 0),
                out _));
            Assert.True(
                singleComp.IsUsingShaderPipeline,
                $"Standalone ArraySize==1 NV12 shader failed: {WindowsD3D11ShaderRenderer.LastError}");
        }
    }

    [Fact]
    public unsafe void SharedVideoProcessorFallback_NonSrvNv12_SharesSingleProcessorAcrossMixedOutputSizes()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        const int srcWidth = 640;
        const int srcHeight = 360;

        ID3D11Device? sharedDevice = null;
        ID3D11DeviceContext? sharedContext = null;
        ID3D11Device? consumerDevice = null;
        ID3D11DeviceContext? consumerContext = null;
        try
        {
            var r1 = D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0],
                out sharedDevice,
                out sharedContext);
            var r2 = D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0],
                out consumerDevice,
                out consumerContext);
            if (r1.Failure || r2.Failure || sharedDevice is null || sharedContext is null ||
                consumerDevice is null || consumerContext is null)
            {
                sharedContext?.Dispose();
                sharedDevice?.Dispose();
                consumerContext?.Dispose();
                consumerDevice?.Dispose();
                return;
            }
        }
        catch
        {
            sharedContext?.Dispose();
            sharedDevice?.Dispose();
            consumerContext?.Dispose();
            consumerDevice?.Dispose();
            return;
        }

        using (sharedDevice)
        using (sharedContext)
        using (consumerDevice)
        using (consumerContext)
        using (var mt = sharedDevice.QueryInterfaceOrNull<ID3D11Multithread>())
        using (var nv12Array = sharedDevice.CreateTexture2D(new Texture2DDescription
        {
            Width = srcWidth,
            Height = srcHeight,
            MipLevels = 1,
            ArraySize = 2,
            Format = Vortice.DXGI.Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            // Deliberately omit BindFlags.ShaderResource to exercise the shared VideoProcessor fallback.
            BindFlags = BindFlags.Decoder
        }))
        using (var uploadStaging = sharedDevice.CreateTexture2D(new Texture2DDescription
        {
            Width = srcWidth,
            Height = srcHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = Vortice.DXGI.Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Write
        }))
        {
            mt?.SetMultithreadProtected(true);
            byte[] lumas = [235, 16];
            for (var s = 0; s < 2; s++)
            {
                var mapped = sharedContext.Map(uploadStaging, 0, MapMode.Write);
                try
                {
                    var ptr = (byte*)mapped.DataPointer;
                    for (var y = 0; y < srcHeight; y++)
                    {
                        new Span<byte>(ptr + (y * mapped.RowPitch), srcWidth).Fill(lumas[s]);
                    }
                    for (var y = 0; y < srcHeight / 2; y++)
                    {
                        new Span<byte>(ptr + ((srcHeight + y) * mapped.RowPitch), srcWidth).Fill(128);
                    }
                }
                finally
                {
                    sharedContext.Unmap(uploadStaging, 0);
                }
                sharedContext.CopySubresourceRegion(nv12Array, (uint)s, 0, 0, 0, uploadStaging, 0);
            }
            sharedContext.Flush();

            using (var fullSizeComp = new WindowsD3D11CompositionTexture(
                       WindowsD3D11CompositionSynchronization.KeyedMutex,
                       shareStagingTexture: true))
            using (var thumbComp = new WindowsD3D11CompositionTexture(
                       WindowsD3D11CompositionSynchronization.KeyedMutex,
                       shareStagingTexture: true))
            {
                Assert.True(fullSizeComp.TryPresent(
                    srcWidth, srcHeight, srcWidth, srcHeight,
                    new MediaD3D11TextureBuffer(nv12Array.NativePointer, 0),
                    out var fullComposed));
                Assert.True(thumbComp.TryPresent(
                    srcWidth, srcHeight, 320, 180,
                    new MediaD3D11TextureBuffer(nv12Array.NativePointer, 1),
                    out var thumbComposed));

                Assert.False(fullSizeComp.IsUsingShaderPipeline);
                Assert.False(thumbComp.IsUsingShaderPipeline);
                Assert.NotEqual(IntPtr.Zero, fullSizeComp.VideoProcessorPointer);
                Assert.Equal(fullSizeComp.VideoProcessorPointer, thumbComp.VideoProcessorPointer);
                Assert.Equal(1, WindowsD3D11SharedVideoProcessorPool.Shared.ActiveProcessorCount);

                // Verify both outputs have accurate brightness with zero rect/stream cross-talk.
                AssertSolidBrightness(consumerDevice, consumerContext, fullComposed.SharedHandle, srcWidth, srcHeight, expectBright: true);
                AssertSolidBrightness(consumerDevice, consumerContext, thumbComposed.SharedHandle, 320, 180, expectBright: false);
            }

            Assert.Equal(0, WindowsD3D11SharedVideoProcessorPool.Shared.ActiveProcessorCount);
        }
    }

    private static unsafe void AssertSolidBrightness(
        ID3D11Device consumerDevice,
        ID3D11DeviceContext consumerContext,
        IntPtr sharedHandle,
        int width,
        int height,
        bool expectBright)
    {
        using var opened = consumerDevice.OpenSharedResource<ID3D11Texture2D>(sharedHandle);
        using var mutex = opened.QueryInterface<IDXGIKeyedMutex>();
        using var readback = consumerDevice.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Vortice.DXGI.Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read
        });

        mutex.AcquireSync(1, 100);
        try
        {
            consumerContext.CopyResource(readback, opened);
            consumerContext.Flush();
        }
        finally
        {
            mutex.ReleaseSync(0);
        }

        var mapped = consumerContext.Map(readback, 0, MapMode.Read);
        var bad = 0;
        try
        {
            var basePtr = (byte*)mapped.DataPointer;
            for (var y = 0; y < height; y += 8)
            {
                var row = (uint*)(basePtr + (y * mapped.RowPitch));
                for (var x = 0; x < width; x += 8)
                {
                    var red = (byte)((row[x] >> 16) & 0xFF);
                    if (expectBright ? red < 200 : red > 40)
                    {
                        bad++;
                    }
                }
            }
        }
        finally
        {
            consumerContext.Unmap(readback, 0);
        }

        Assert.Equal(0, bad);
    }

    private static unsafe void FillSolidBgra(IntPtr buffer, int pixelCount, uint argbColor)
    {
        var pixels = (uint*)buffer;
        for (var i = 0; i < pixelCount; i++)
        {
            pixels[i] = argbColor;
        }
    }

    private static unsafe void UploadSolidNv12Slice(
        ID3D11DeviceContext context,
        ID3D11Texture2D staging,
        ID3D11Texture2D target,
        uint slice,
        byte luma)
    {
        var mapped = context.Map(staging, slice, MapMode.Write);
        try
        {
            var ptr = (byte*)mapped.DataPointer;
            for (var y = 0; y < Height; y++)
            {
                new Span<byte>(ptr + (y * mapped.RowPitch), Width).Fill(luma);
            }

            for (var y = 0; y < Height / 2; y++)
            {
                new Span<byte>(ptr + ((Height + y) * mapped.RowPitch), Width).Fill(128);
            }
        }
        finally
        {
            context.Unmap(staging, slice);
        }

        context.CopySubresourceRegion(target, slice, 0, 0, 0, staging, slice);
    }

    private sealed class D3D9MilVerificationContext : IDisposable
    {
        private readonly int _width;
        private readonly int _height;
        private readonly IDirect3D9Ex _d3d9;
        private readonly IDirect3DDevice9Ex _producerDevice;
        private readonly IDirect3DQuery9 _producerQuery;
        private readonly IDirect3DTexture9 _backBufferTexture;
        private readonly IDirect3DSurface9 _backBufferSurface;
        private readonly IDirect3DDevice9Ex _milDevice;
        private readonly IDirect3DTexture9 _milSharedTexture;
        private readonly IDirect3DSurface9 _milSharedSurface;
        private readonly IDirect3DSurface9 _milCopyTarget;
        private readonly IDirect3DSurface9 _milSystemSurface;

        private IntPtr _openedD3D11Handle;
        private IDirect3DTexture9? _d3d11SharedTexture;
        private IDirect3DSurface9? _d3d11SharedSurface;

        private D3D9MilVerificationContext(
            int width,
            int height,
            IDirect3D9Ex d3d9,
            IDirect3DDevice9Ex producerDevice,
            IDirect3DQuery9 producerQuery,
            IDirect3DTexture9 backBufferTexture,
            IDirect3DSurface9 backBufferSurface,
            IDirect3DDevice9Ex milDevice,
            IDirect3DTexture9 milSharedTexture,
            IDirect3DSurface9 milSharedSurface,
            IDirect3DSurface9 milCopyTarget,
            IDirect3DSurface9 milSystemSurface)
        {
            _width = width;
            _height = height;
            _d3d9 = d3d9;
            _producerDevice = producerDevice;
            _producerQuery = producerQuery;
            _backBufferTexture = backBufferTexture;
            _backBufferSurface = backBufferSurface;
            _milDevice = milDevice;
            _milSharedTexture = milSharedTexture;
            _milSharedSurface = milSharedSurface;
            _milCopyTarget = milCopyTarget;
            _milSystemSurface = milSystemSurface;
        }

        public static D3D9MilVerificationContext? TryCreate(int width, int height)
        {
            IDirect3D9Ex? d3d9 = null;
            IDirect3DDevice9Ex? producer = null;
            IDirect3DQuery9? producerQuery = null;
            IDirect3DTexture9? backTexture = null;
            IDirect3DSurface9? backSurface = null;
            IDirect3DDevice9Ex? mil = null;
            IDirect3DTexture9? milSharedTex = null;
            IDirect3DSurface9? milSharedSurf = null;
            IDirect3DSurface9? milCopyTarget = null;
            IDirect3DSurface9? milSystemSurface = null;

            try
            {
                d3d9 = D3D9.Direct3DCreate9Ex();
                if (d3d9.AdapterCount == 0)
                {
                    d3d9.Dispose();
                    return null;
                }

                var hwnd = GetDesktopWindow();
                var parameters = new Vortice.Direct3D9.PresentParameters
                {
                    Windowed = true,
                    SwapEffect = Vortice.Direct3D9.SwapEffect.Discard,
                    DeviceWindowHandle = hwnd,
                    PresentationInterval = PresentInterval.Default
                };
                var flags = CreateFlags.HardwareVertexProcessing |
                            CreateFlags.Multithreaded |
                            CreateFlags.FpuPreserve;

                producer = d3d9.CreateDeviceEx(0, DeviceType.Hardware, hwnd, flags, parameters);
                producerQuery = producer.CreateQuery(Vortice.Direct3D9.QueryType.Event);

                var backHandle = IntPtr.Zero;
                backTexture = producer.CreateTexture(
                    (uint)width,
                    (uint)height,
                    1,
                    Vortice.Direct3D9.Usage.RenderTarget,
                    Vortice.Direct3D9.Format.A8R8G8B8,
                    Pool.Default,
                    ref backHandle);
                backSurface = backTexture.GetSurfaceLevel(0);

                mil = d3d9.CreateDeviceEx(0, DeviceType.Hardware, hwnd, flags, parameters);
                milSharedTex = mil.CreateTexture(
                    (uint)width,
                    (uint)height,
                    1,
                    Vortice.Direct3D9.Usage.RenderTarget,
                    Vortice.Direct3D9.Format.A8R8G8B8,
                    Pool.Default,
                    ref backHandle);
                milSharedSurf = milSharedTex.GetSurfaceLevel(0);
                milCopyTarget = mil.CreateRenderTarget(
                    (uint)width,
                    (uint)height,
                    Vortice.Direct3D9.Format.A8R8G8B8,
                    MultisampleType.None,
                    0,
                    lockable: false);
                milSystemSurface = mil.CreateOffscreenPlainSurface(
                    (uint)width,
                    (uint)height,
                    Vortice.Direct3D9.Format.A8R8G8B8,
                    Pool.SystemMemory);

                return new D3D9MilVerificationContext(
                    width,
                    height,
                    d3d9,
                    producer,
                    producerQuery,
                    backTexture,
                    backSurface,
                    mil,
                    milSharedTex,
                    milSharedSurf,
                    milCopyTarget,
                    milSystemSurface);
            }
            catch
            {
                milSystemSurface?.Dispose();
                milCopyTarget?.Dispose();
                milSharedSurf?.Dispose();
                milSharedTex?.Dispose();
                mil?.Dispose();
                backSurface?.Dispose();
                backTexture?.Dispose();
                producerQuery?.Dispose();
                producer?.Dispose();
                d3d9?.Dispose();
                return null;
            }
        }

        public unsafe int CopyViaD3D9AndCountBadPixelsOnMil(
            IntPtr d3d11SharedHandle,
            Func<uint, bool> isBadPixel)
        {
            if (_openedD3D11Handle != d3d11SharedHandle || _d3d11SharedSurface is null)
            {
                _d3d11SharedSurface?.Dispose();
                _d3d11SharedTexture?.Dispose();
                var handle = d3d11SharedHandle;
                _d3d11SharedTexture = _producerDevice.CreateTexture(
                    (uint)_width,
                    (uint)_height,
                    1,
                    Vortice.Direct3D9.Usage.RenderTarget,
                    Vortice.Direct3D9.Format.A8R8G8B8,
                    Pool.Default,
                    ref handle);
                _d3d11SharedSurface = _d3d11SharedTexture.GetSurfaceLevel(0);
                _openedD3D11Handle = d3d11SharedHandle;
            }

            var rect = new Vortice.Direct3D9.Rect(0, 0, _width, _height);
            _producerDevice.StretchRect(
                _d3d11SharedSurface,
                rect,
                _backBufferSurface,
                rect,
                TextureFilter.None);

            WaitForD3D9Event(_producerQuery);

            _milDevice.StretchRect(_milSharedSurface, rect, _milCopyTarget, rect, TextureFilter.None);
            _milDevice.GetRenderTargetData(_milCopyTarget, _milSystemSurface);

            var locked = _milSystemSurface.LockRect(LockFlags.ReadOnly);
            var bad = 0;
            try
            {
                var basePtr = (byte*)locked.DataPointer;
                for (var y = 0; y < _height; y++)
                {
                    var row = (uint*)(basePtr + (y * locked.Pitch));
                    for (var x = 0; x < _width; x++)
                    {
                        if (isBadPixel(row[x]))
                        {
                            bad++;
                        }
                    }
                }
            }
            finally
            {
                _milSystemSurface.UnlockRect();
            }

            return bad;
        }

        private static void WaitForD3D9Event(IDirect3DQuery9 query)
        {
            query.Issue(Issue.End);
            var start = Stopwatch.GetTimestamp();
            var timeoutTicks = Stopwatch.Frequency / 5; // 200 ms guard for test stability
            var iteration = 0;
            while (true)
            {
                if (query.GetData(out bool completed, true) && completed)
                {
                    return;
                }

                if (Stopwatch.GetTimestamp() - start >= timeoutTicks)
                {
                    throw new TimeoutException("Timed out waiting for D3D9 event query.");
                }

                if (iteration++ < 64)
                {
                    Thread.SpinWait(32);
                }
                else
                {
                    Thread.Yield();
                }
            }
        }

        public void Dispose()
        {
            _d3d11SharedSurface?.Dispose();
            _d3d11SharedTexture?.Dispose();
            _milSystemSurface.Dispose();
            _milCopyTarget.Dispose();
            _milSharedSurface.Dispose();
            _milSharedTexture.Dispose();
            _milDevice.Dispose();
            _backBufferSurface.Dispose();
            _backBufferTexture.Dispose();
            _producerQuery.Dispose();
            _producerDevice.Dispose();
            _d3d9.Dispose();
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetDesktopWindow();
    }
}
