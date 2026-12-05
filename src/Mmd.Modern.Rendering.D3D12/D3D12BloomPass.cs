using System.Numerics;
using System.Runtime.InteropServices;
using Vortice;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Mmd.Modern.Rendering.D3D12;

/// <summary>Multi-level mip-pyramid bloom on display-domain scene color (opaque RGBA8 or premultiplied RGBA16F).
/// Scratch targets and descriptors retire through the recording slot fence.</summary>
internal sealed class D3D12BloomPass(D3D12GpuRuntime runtime, D3D12GpuCache cache)
{
    private const int MaxMipLevels = 5;

    internal sealed record Result(D3D12GpuTarget Output, int DrawCalls);

    private (byte[] Vertex, byte[] Prefilter, byte[] Downsample, byte[] Upsample, byte[] Composite)? shaders;
    private (byte[] Vertex, byte[] Prefilter, byte[] Downsample, byte[] Upsample, byte[] Composite)? alphaShaders;

    internal static List<(int Width, int Height)> ComputeMipChain(int width, int height)
    {
        var levels = new List<(int Width, int Height)>(MaxMipLevels);
        int w = Math.Max(1, width / 2);
        int h = Math.Max(1, height / 2);
        for (int i = 0; i < MaxMipLevels; i++)
        {
            levels.Add((w, h));
            if (w <= 2 && h <= 2) break;
            int nw = w <= 2 ? w : Math.Max(2, w / 2);
            int nh = h <= 2 ? h : Math.Max(2, h / 2);
            if (nw == w && nh == h) break;
            w = nw;
            h = nh;
        }
        return levels;
    }

    internal static ulong Measure(D3D12GpuRuntime runtime, int width, int height, bool active, bool alphaCoverage = false)
    {
        if (!active) return 0;
        ulong Allocation(ResourceDescription description)
        {
            ulong bytes = runtime.Device.GetResourceAllocationInfo(0, [description]).SizeInBytes;
            if (bytes == 0 || bytes == ulong.MaxValue)
                throw new NotSupportedException("Device cannot estimate Bloom resources.");
            return bytes;
        }
        ulong sum = Allocation(ResourceDescription.Texture2D(
            alphaCoverage ? Format.R16G16B16A16_Float : Format.R8G8B8A8_UNorm,
            (uint)width, (uint)height, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget));
        var mips = ComputeMipChain(width, height);
        for (int i = 0; i < mips.Count; i++)
        {
            ulong mipBytes = Allocation(ResourceDescription.Texture2D(
                Format.R16G16B16A16_Float, (uint)mips[i].Width, (uint)mips[i].Height,
                mipLevels: 1, flags: ResourceFlags.AllowRenderTarget));
            // Downsample uses every mip; upsample allocates one target per mip except the coarsest.
            sum = checked(sum + mipBytes * (i == mips.Count - 1 ? 1UL : 2UL));
        }
        ulong constants = Allocation(ResourceDescription.Buffer(1024 * 1024));
        return checked((sum + constants) * D3D12SsaaGiMemoryBudget.MaximumInFlightFrames);
    }

    internal Result Record(D3D12RecordingContext context, D3D12GpuTarget input, D3D12BloomOptions options)
    {
        options.Validate();
        int width = input.Width, height = input.Height;
        bool alphaCoverage = input.Format == Format.R16G16B16A16_Float;
        if (input.Depth || (!alphaCoverage && input.Format != Format.R8G8B8A8_UNorm) || !input.Initialized)
            throw new InvalidOperationException("Bloom requires initialized opaque RGBA8 or premultiplied RGBA16F scene color.");

        var device = context.Device;
        var commands = context.Commands;
        var compiled = GetShaders(alphaCoverage);
        var root = cache.Get("bloom:root", () => runtime.CreateRootSignature(
            new RootSignatureDescription(RootSignatureFlags.None,
                [new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.All),
                 new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 2, 0)), ShaderVisibility.Pixel)],
                [new StaticSamplerDescription(ShaderVisibility.Pixel, 0, 0)
                { Filter = Filter.MinMagLinearMipPoint, AddressU = TextureAddressMode.Clamp, AddressV = TextureAddressMode.Clamp, AddressW = TextureAddressMode.Clamp }]), RootSignatureVersion.Version10));

        var mips = ComputeMipChain(width, height);
        int mipCount = mips.Count;
        // RTVs: mipCount down targets + (mipCount - 1) up targets + 1 final composite target.
        int rtvCount = mipCount + Math.Max(0, mipCount - 1) + 1;
        // SRVs: 2 slots per draw call; total draws = 1 (prefilter) + (mipCount - 1) (down) + (mipCount - 1) (up) + 1 (composite).
        int totalDraws = 2 + Math.Max(0, mipCount - 1) * 2;
        var rtv = runtime.Transients.Heap(new(DescriptorHeapType.RenderTargetView, rtvCount));
        var srv = runtime.Transients.Heap(new(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, totalDraws * 2, DescriptorHeapFlags.ShaderVisible));
        int rtvStride = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
        int srvStride = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);
        runtime.DescriptorHighWater = Math.Max(runtime.DescriptorHighWater, totalDraws * 2);

        int nextRtv = 0;
        D3D12GpuTarget Allocate(string name, int w, int h, Format format)
        {
            var resource = runtime.Transients.Resource(context, HeapType.Default,
                ResourceDescription.Texture2D(format, (uint)w, (uint)h, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
                ResourceStates.RenderTarget);
            var handle = rtv.GetCPUDescriptorHandleForHeapStart().Offset(nextRtv++, rtvStride);
            device.CreateRenderTargetView(resource, null, handle);
            return runtime.Transients.Track(new(name, resource, handle, w, h, format, false));
        }

        var downTargets = new D3D12GpuTarget[mipCount];
        for (int i = 0; i < mipCount; i++)
            downTargets[i] = Allocate($"$bloom-down-{i}", mips[i].Width, mips[i].Height, Format.R16G16B16A16_Float);

        var upTargets = new D3D12GpuTarget[mipCount];
        upTargets[mipCount - 1] = downTargets[mipCount - 1];
        for (int i = mipCount - 2; i >= 0; i--)
            upTargets[i] = Allocate($"$bloom-up-{i}", mips[i].Width, mips[i].Height, Format.R16G16B16A16_Float);

        Format outputFormat = alphaCoverage ? Format.R16G16B16A16_Float : Format.R8G8B8A8_UNorm;
        var composite = Allocate("$bloom-composite", width, height, outputFormat);

        commands.UnsetRenderTargets();
        context.Transition(input, ResourceStates.PixelShaderResource);
        commands.SetDescriptorHeaps(srv);
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        int nextSrv = 0;
        void DrawPass(string passKey, D3D12GpuTarget target, D3D12GpuTarget src0, D3D12GpuTarget src1, byte[] pixel, Vector4 p0, Vector4 p1)
        {
            int slot = nextSrv;
            nextSrv += 2;
            device.CreateShaderResourceView(src0.Resource, null, srv.GetCPUDescriptorHandleForHeapStart().Offset(slot, srvStride));
            device.CreateShaderResourceView(src1.Resource, null, srv.GetCPUDescriptorHandleForHeapStart().Offset(slot + 1, srvStride));

            var pipeline = cache.Get($"bloom:pso:{passKey}:{target.Format}", () =>
            {
                var pso = runtime.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
                {
                    RootSignature = root,
                    VertexShader = compiled.Vertex,
                    PixelShader = pixel,
                    BlendState = BlendDescription.Opaque,
                    SampleMask = uint.MaxValue,
                    RasterizerState = RasterizerDescription.CullNone,
                    DepthStencilState = DepthStencilDescription.None,
                    PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                    RenderTargetFormats = [target.Format],
                    SampleDescription = new(1, 0),
                });
                runtime.PipelineCreations++;
                return pso;
            });

            Span<Vector4> constants = [p0, p1];
            ulong address = context.UploadConstants(MemoryMarshal.AsBytes(constants));

            commands.RSSetViewport(0, 0, target.Width, target.Height, 0, 1);
            commands.RSSetScissorRect(new RawRect(0, 0, target.Width, target.Height));
            commands.OMSetRenderTargets(target.Handle);
            commands.SetGraphicsRootSignature(root);
            commands.SetPipelineState(pipeline);
            commands.SetGraphicsRootConstantBufferView(0, address);
            commands.SetGraphicsRootDescriptorTable(1, srv.GetGPUDescriptorHandleForHeapStart().Offset(slot, srvStride));
            commands.DrawInstanced(3, 1, 0, 0);
            target.Initialized = true;
            commands.UnsetRenderTargets();
        }

        // 1. Prefilter: extract soft-kneed bright regions into downTargets[0].
        Vector4 bloomParams = new(options.Threshold, options.SoftKnee, options.Intensity, options.Scatter);
        DrawPass("prefilter", downTargets[0], input, input, compiled.Prefilter,
            new(1f / width, 1f / height, width, height), bloomParams);

        // 2. Downsample chain.
        for (int i = 1; i < mipCount; i++)
        {
            var prev = downTargets[i - 1];
            context.Transition(prev, ResourceStates.PixelShaderResource);
            DrawPass("downsample", downTargets[i], prev, prev, compiled.Downsample,
                new(1f / prev.Width, 1f / prev.Height, prev.Width, prev.Height), bloomParams);
        }

        // 3. Upsample chain.
        context.Transition(downTargets[mipCount - 1], ResourceStates.PixelShaderResource);
        for (int i = mipCount - 2; i >= 0; i--)
        {
            var low = upTargets[i + 1];
            var high = downTargets[i];
            context.Transition(low, ResourceStates.PixelShaderResource);
            context.Transition(high, ResourceStates.PixelShaderResource);
            DrawPass("upsample", upTargets[i], high, low, compiled.Upsample,
                new(1f / low.Width, 1f / low.Height, low.Width, low.Height), bloomParams);
        }

        // 4. Composite bloom into final scene target.
        context.Transition(upTargets[0], ResourceStates.PixelShaderResource);
        DrawPass("composite", composite, input, upTargets[0], compiled.Composite,
            new(1f / width, 1f / height, width, height), bloomParams);

        return new(composite, totalDraws);
    }

    internal static IEnumerable<D3D12FxcShaderRequest> GetPrewarmRequests(bool alphaCoverage)
    {
        const ShaderFlags flags = ShaderFlags.EnableStrictness | ShaderFlags.OptimizationLevel3;
        if (alphaCoverage)
        {
            yield return new(AlphaSource, "VSMain", "bloom-alpha.hlsl", "vs_5_1", flags);
            yield return new(AlphaSource, "PSPrefilterAlpha", "bloom-alpha.hlsl", "ps_5_1", flags);
            yield return new(AlphaSource, "PSDownsample", "bloom-alpha.hlsl", "ps_5_1", flags);
            yield return new(AlphaSource, "PSUpsample", "bloom-alpha.hlsl", "ps_5_1", flags);
            yield return new(AlphaSource, "PSCompositeAlpha", "bloom-alpha.hlsl", "ps_5_1", flags);
        }
        else
        {
            yield return new(Source, "VSMain", "bloom-native.hlsl", "vs_5_1", flags);
            yield return new(Source, "PSPrefilter", "bloom-native.hlsl", "ps_5_1", flags);
            yield return new(Source, "PSDownsample", "bloom-native.hlsl", "ps_5_1", flags);
            yield return new(Source, "PSUpsample", "bloom-native.hlsl", "ps_5_1", flags);
            yield return new(Source, "PSComposite", "bloom-native.hlsl", "ps_5_1", flags);
        }
    }

    private (byte[] Vertex, byte[] Prefilter, byte[] Downsample, byte[] Upsample, byte[] Composite) GetShaders(bool alphaCoverage)
    {
        const ShaderFlags flags = ShaderFlags.EnableStrictness | ShaderFlags.OptimizationLevel3;
        if (alphaCoverage)
        {
            if (alphaShaders is { } existing) return existing;
            var created = (
                D3D12FxcShaderCache.Compile(AlphaSource, "VSMain", "bloom-alpha.hlsl", "vs_5_1", flags),
                D3D12FxcShaderCache.Compile(AlphaSource, "PSPrefilterAlpha", "bloom-alpha.hlsl", "ps_5_1", flags),
                D3D12FxcShaderCache.Compile(AlphaSource, "PSDownsample", "bloom-alpha.hlsl", "ps_5_1", flags),
                D3D12FxcShaderCache.Compile(AlphaSource, "PSUpsample", "bloom-alpha.hlsl", "ps_5_1", flags),
                D3D12FxcShaderCache.Compile(AlphaSource, "PSCompositeAlpha", "bloom-alpha.hlsl", "ps_5_1", flags));
            alphaShaders = created;
            runtime.ShaderCompilations += 5;
            return created;
        }
        if (shaders is { } compiled) return compiled;
        compiled = (
            D3D12FxcShaderCache.Compile(Source, "VSMain", "bloom-native.hlsl", "vs_5_1", flags),
            D3D12FxcShaderCache.Compile(Source, "PSPrefilter", "bloom-native.hlsl", "ps_5_1", flags),
            D3D12FxcShaderCache.Compile(Source, "PSDownsample", "bloom-native.hlsl", "ps_5_1", flags),
            D3D12FxcShaderCache.Compile(Source, "PSUpsample", "bloom-native.hlsl", "ps_5_1", flags),
            D3D12FxcShaderCache.Compile(Source, "PSComposite", "bloom-native.hlsl", "ps_5_1", flags));
        shaders = compiled;
        runtime.ShaderCompilations += 5;
        return compiled;
    }

    internal static readonly string Source = D3D12EmbeddedShaders.ReadWithLineDirective("Bloom.hlsl");

    internal static readonly string AlphaSource = Source + "\n" + D3D12EmbeddedShaders.ReadWithLineDirective("BloomAlpha.hlsl");
}
