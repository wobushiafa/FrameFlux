using FrameFlux.Rendering.Windows;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Xunit;

namespace FrameFlux.AwAUI.Tests;

public sealed class WindowsD3D11KeyedMutexSameKeyTests
{
    [Fact]
    public void KeyedMutexSameKey_AllowsRepeatedConsumerRepaintsWithoutTimeout()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        D3D11.D3D11CreateDevice(
            null,
            DriverType.Warp,
            DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_0],
            out ID3D11Device producerDevice,
            out ID3D11DeviceContext producerContext).CheckError();

        D3D11.D3D11CreateDevice(
            null,
            DriverType.Warp,
            DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_0],
            out ID3D11Device consumerDevice,
            out ID3D11DeviceContext consumerContext).CheckError();

        using (producerDevice)
        using (producerContext)
        using (consumerDevice)
        using (consumerContext)
        using (var composition = new WindowsD3D11CompositionTexture(
            WindowsD3D11CompositionSynchronization.KeyedMutexSameKey,
            shareStagingTexture: false))
        {
            var srcDesc = new Texture2DDescription
            {
                Width = 16,
                Height = 16,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget
            };

            using var sourceTexture = producerDevice.CreateTexture2D(srcDesc);
            var inputFrame = new MediaD3D11TextureBuffer(sourceTexture.NativePointer, 0);

            Assert.True(composition.TryPresent(16, 16, 16, 16, inputFrame, out var output));
            Assert.NotEqual(IntPtr.Zero, output.SharedHandle);
            Assert.Equal(16, output.Width);
            Assert.Equal(16, output.Height);

            // Simulate AwAUI D3D11Device importing the shared texture and repainting the SAME frame
            // 5 consecutive times without a new video frame arriving (e.g. hover / UI animation).
            using var imported = consumerDevice.OpenSharedResource<ID3D11Texture2D>(output.SharedHandle);
            using var mutex = imported.QueryInterface<IDXGIKeyedMutex>();
            for (var repaint = 0; repaint < 5; repaint++)
            {
                mutex.AcquireSync(0UL, 16);
                mutex.ReleaseSync(0UL);
            }

            // Producer can still immediately acquire key 0 and write the next video frame.
            Assert.True(composition.TryPresent(16, 16, 16, 16, inputFrame, out var output2));
            Assert.Equal(output.Generation, output2.Generation);
        }
    }
}
