using System.Numerics;
using System.Runtime.InteropServices;
using Mmd.Modern.Core;
using Vortice;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Mmd.Modern.Rendering.D3D12;

/// <summary>Screen-space constant-pixel-width depth rim light reusing 1x or MSAA-resolved depth.
/// Supports opaque RGBA8 and premultiplied RGBA16F (StraightAlpha coverage-preserving).
/// Scratch targets and descriptors retire through the recording slot fence.</summary>
internal sealed class D3D12DepthRimPass(D3D12GpuRuntime runtime, D3D12GpuCache cache)
{
    private static readonly Vector3 DefaultRimColor = new(1f, 0.96f, 0.90f);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct DepthRimConstants(
        Matrix4x4 InvViewProjection,
        Matrix4x4 ViewProjection,
        Vector4 CameraEyeAndOrtho, // xyz = camera eye, w = 1 if orthographic else 0
        Vector4 CameraForward,     // xyz = normalize(target - eye), w = 0
        Vector4 LightDirAndBias,   // xyz = normalize(lightDirection), w = lightBias
        Vector4 Metrics,           // width, height, 1/width, 1/height
        Vector4 Params,            // strength, widthPixels, depthThreshold, 0
        Vector4 RimColor);         // rgb, 0

    private (byte[] Vertex, byte[] Pixel)? shaders;
    private (byte[] Vertex, byte[] Pixel)? alphaShaders;

    internal static ulong Measure(
        D3D12GpuRuntime runtime,
        int width,
        int height,
        bool active,
        bool alphaCoverage = false,
        bool msaaResolve = false)
    {
        if (!active) return 0;
        ulong Allocation(ResourceDescription description)
        {
            ulong bytes = runtime.Device.GetResourceAllocationInfo(0, [description]).SizeInBytes;
            if (bytes == 0 || bytes == ulong.MaxValue)
                throw new NotSupportedException("Device cannot estimate Depth Rim resources.");
            return bytes;
        }

        ulong colorOut = Allocation(ResourceDescription.Texture2D(
            alphaCoverage ? Format.R16G16B16A16_Float : Format.R8G8B8A8_UNorm,
            (uint)width, (uint)height, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget));
        ulong resolve = msaaResolve
            ? Allocation(ResourceDescription.Texture2D(
                Format.R32_Float, (uint)width, (uint)height, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget))
            : 0UL;
        ulong constants = Allocation(ResourceDescription.Buffer(1024 * 1024));
        return checked((colorOut + resolve + constants) * D3D12SsaaGiMemoryBudget.MaximumInFlightFrames);
    }

    internal D3D12GpuTarget Record(
        D3D12RecordingContext context,
        D3D12GpuTarget colorInput,
        D3D12GpuTarget depthInput,
        SceneCamera camera,
        Vector3 lightDirection,
        D3D12DepthRimOptions options,
        D3D12GpuTarget? reusableOutput = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        if (!ReferenceEquals(context.Runtime, runtime) || !runtime.IsRecording)
            throw new InvalidOperationException("Depth rim requires an open recording frame on the owning runtime.");
        bool alphaCoverage = colorInput.Format == Format.R16G16B16A16_Float;
        if (colorInput.Depth || (!alphaCoverage && colorInput.Format != Format.R8G8B8A8_UNorm) || !colorInput.Initialized)
            throw new InvalidOperationException("Depth rim requires initialized 1x RGBA8 or RGBA16F color.");
        if (depthInput.Width != colorInput.Width || depthInput.Height != colorInput.Height)
            throw new InvalidOperationException("Depth rim requires 1x depth matching color dimensions.");
        if (!options.IsActive) return colorInput;

        int width = colorInput.Width, height = colorInput.Height;
        var device = context.Device;
        var commands = context.Commands;
        var compiled = GetShaders(alphaCoverage);

        var root = cache.Get("depth-rim:root", () => runtime.CreateRootSignature(
            new RootSignatureDescription(RootSignatureFlags.None,
                [new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.Pixel),
                 new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 2, 0)), ShaderVisibility.Pixel)],
                [new StaticSamplerDescription(ShaderVisibility.Pixel, 0, 0)
                {
                    Filter = Filter.MinMagMipPoint,
                    AddressU = TextureAddressMode.Clamp,
                    AddressV = TextureAddressMode.Clamp,
                    AddressW = TextureAddressMode.Clamp,
                }]),
            RootSignatureVersion.Version10));

        var srvHeap = runtime.Transients.Heap(new(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, 2, DescriptorHeapFlags.ShaderVisible));
        int srvStride = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);
        runtime.DescriptorHighWater = Math.Max(runtime.DescriptorHighWater, 2);

        D3D12GpuTarget output;
        if (reusableOutput is not null)
        {
            output = reusableOutput;
            if (output.Width != width || output.Height != height || output.Format != colorInput.Format)
                throw new InvalidOperationException("Reusable depth rim target must match current frame dimensions and color format.");
            context.Transition(output, ResourceStates.RenderTarget);
        }
        else
        {
            var rtvHeap = runtime.Transients.Heap(new(DescriptorHeapType.RenderTargetView, 1));
            var outResource = runtime.Transients.Resource(context, HeapType.Default,
                ResourceDescription.Texture2D(colorInput.Format, (uint)width, (uint)height, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
                ResourceStates.RenderTarget);
            var outRtv = rtvHeap.GetCPUDescriptorHandleForHeapStart();
            device.CreateRenderTargetView(outResource, null, outRtv);
            output = runtime.Transients.Track(new D3D12GpuTarget("$depth-rim", outResource, outRtv, width, height, colorInput.Format, false));
        }

        Format depthSrvFormat = depthInput.Depth ? D3D12ScreenSpaceAoPass.DepthSrvFormat(depthInput.Format) : depthInput.Format;
        device.CreateShaderResourceView(colorInput.Resource, null, srvHeap.GetCPUDescriptorHandleForHeapStart());
        device.CreateShaderResourceView(depthInput.Resource, new ShaderResourceViewDescription
        {
            Format = depthSrvFormat,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
        }, srvHeap.GetCPUDescriptorHandleForHeapStart().Offset(1, srvStride));

        string psoKey = $"depth-rim:pso:{(alphaCoverage ? "alpha" : "opaque")}:{colorInput.Format}";
        var pipeline = cache.Get(psoKey, () =>
        {
            var pso = runtime.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature = root,
                VertexShader = compiled.Vertex,
                PixelShader = compiled.Pixel,
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = RasterizerDescription.CullNone,
                DepthStencilState = DepthStencilDescription.None,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [colorInput.Format],
                SampleDescription = new(1, 0),
            });
            runtime.PipelineCreations++;
            return pso;
        });

        var vp = camera.ViewProjection(width, height);
        if (!Matrix4x4.Invert(vp, out var invVp))
            invVp = Matrix4x4.Identity;
        bool isOrtho = camera.VerticalFovDegrees is null;
        var camForward = camera.Target - camera.Eye;
        camForward = camForward.LengthSquared() > 1e-8f ? Vector3.Normalize(camForward) : Vector3.UnitZ;
        float lightLenSq = lightDirection.LengthSquared();
        var lightDir = float.IsFinite(lightLenSq) && lightLenSq > 1e-8f ? Vector3.Normalize(lightDirection) : Vector3.UnitY;
        var rimColor = options.Color ?? DefaultRimColor;

        ulong cbAddress = context.UploadConstants(new DepthRimConstants(
            invVp,
            vp,
            new Vector4(camera.Eye, isOrtho ? 1f : 0f),
            new Vector4(camForward, 0f),
            new Vector4(lightDir, options.LightBias),
            new Vector4(width, height, 1f / width, 1f / height),
            new Vector4(options.Strength, options.WidthPixels, options.DepthThreshold, 0f),
            new Vector4(rimColor, 0f)));

        commands.UnsetRenderTargets();
        context.Transition(colorInput, ResourceStates.PixelShaderResource);
        context.Transition(depthInput, ResourceStates.PixelShaderResource);

        commands.SetDescriptorHeaps(srvHeap);
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        commands.RSSetViewport(0, 0, width, height, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, width, height));
        commands.SetGraphicsRootSignature(root);
        commands.SetPipelineState(pipeline);
        commands.SetGraphicsRootConstantBufferView(0, cbAddress);
        commands.SetGraphicsRootDescriptorTable(1, srvHeap.GetGPUDescriptorHandleForHeapStart());
        commands.OMSetRenderTargets(output.Handle);
        commands.DrawInstanced(3, 1, 0, 0);
        commands.UnsetRenderTargets();
        output.Initialized = true;

        return output;
    }

    internal static IEnumerable<D3D12FxcShaderRequest> GetPrewarmRequests(bool alphaCoverage)
    {
        const ShaderFlags flags = ShaderFlags.EnableStrictness | ShaderFlags.OptimizationLevel3;
        if (alphaCoverage)
        {
            yield return new(AlphaSource, "VSMain", "depth-rim-alpha.hlsl", "vs_5_1", flags);
            yield return new(AlphaSource, "PSMainAlpha", "depth-rim-alpha.hlsl", "ps_5_1", flags);
        }
        else
        {
            yield return new(Source, "VSMain", "depth-rim.hlsl", "vs_5_1", flags);
            yield return new(Source, "PSMain", "depth-rim.hlsl", "ps_5_1", flags);
        }
        foreach (var req in D3D12ScreenSpaceAoPass.GetResolvePrewarmRequests())
            yield return req;
    }

    private (byte[] Vertex, byte[] Pixel) GetShaders(bool alphaCoverage)
    {
        const ShaderFlags flags = ShaderFlags.EnableStrictness | ShaderFlags.OptimizationLevel3;
        if (alphaCoverage)
        {
            if (alphaShaders is { } existing) return existing;
            var created = (
                D3D12FxcShaderCache.Compile(AlphaSource, "VSMain", "depth-rim-alpha.hlsl", "vs_5_1", flags),
                D3D12FxcShaderCache.Compile(AlphaSource, "PSMainAlpha", "depth-rim-alpha.hlsl", "ps_5_1", flags));
            alphaShaders = created;
            runtime.ShaderCompilations += 2;
            return created;
        }
        if (shaders is { } compiled) return compiled;
        compiled = (
            D3D12FxcShaderCache.Compile(Source, "VSMain", "depth-rim.hlsl", "vs_5_1", flags),
            D3D12FxcShaderCache.Compile(Source, "PSMain", "depth-rim.hlsl", "ps_5_1", flags));
        shaders = compiled;
        runtime.ShaderCompilations += 2;
        return compiled;
    }

    internal static readonly string Source = D3D12EmbeddedShaders.ReadWithLineDirective("DepthRim.hlsl");

    internal static readonly string AlphaSource = Source + "\n" + D3D12EmbeddedShaders.ReadWithLineDirective("DepthRimAlpha.hlsl");
}
