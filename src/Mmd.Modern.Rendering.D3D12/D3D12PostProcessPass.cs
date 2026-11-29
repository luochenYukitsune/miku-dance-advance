using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Mmd.Modern.Core;
using Vortice;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Mmd.Modern.Rendering.D3D12;

/// <summary>
/// Executes ordered screen-space post-process effects across the 4 compositor hook points
/// (BeforePostProcess, BeforeBloom, AfterToneCurve, FinalOutput), supporting 1..4 serial
/// sub-passes per effect reusing the space2 resource ABI and FXC SM 5.1 caching.
/// </summary>
internal sealed class D3D12PostProcessPass(D3D12GpuRuntime runtime, D3D12GpuCache cache)
{
    private const ShaderFlags CompileFlags = ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness;
    private static readonly SceneTexture WhiteTexture = new("pp-white", 1, 1, [255, 255, 255, 255]);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PostProcessConstantsGpu(
        Vector4 Viewport,       // x=width, y=height, z=1/width, w=1/height
        Vector4 Timing,         // x=timeSeconds, y=frameIndex, z=near, w=far
        Vector4 AlphaAndDepth,  // x=hookPoint(0..3), y=straightAlphaMode(0..2), z=hasSceneDepth(0|1), w=fovRadiansOrZero
        Vector4 CameraPosition, // xyz=eye, w=isOrthographic(0|1)
        Matrix4x4 ViewProjection,
        Matrix4x4 InvViewProjection);

    private readonly record struct PixelShaderKey(
        string EffectId,
        string SubPassId,
        string ContentHash,
        string EntryPoint,
        D3D12PostProcessHookPoint HookPoint,
        bool HasSceneDepth,
        int StraightAlphaMode);

    private byte[]? fullscreenVs;
    private readonly Dictionary<PixelShaderKey, byte[]> compiledPixelShaders = [];

    internal static ulong Measure(
        D3D12GpuRuntime runtime,
        int renderWidth,
        int renderHeight,
        int displayWidth,
        int displayHeight,
        Format renderFormat,
        Format displayFormat,
        D3D12PostProcessStackDescriptor? stack,
        SceneSnapshot scene)
    {
        if (stack is null || stack.IsEmpty)
            return 0;

        ulong Allocation(ResourceDescription desc)
        {
            ulong bytes = runtime.Device.GetResourceAllocationInfo(0, [desc]).SizeInBytes;
            if (bytes is 0 or ulong.MaxValue)
                throw new NotSupportedException("Device cannot estimate post-process resources.");
            return bytes;
        }

        ulong total = 0;
        if (stack.HasActiveAt(D3D12PostProcessHookPoint.BeforePostProcess))
        {
            ulong rt = Allocation(ResourceDescription.Texture2D(renderFormat, (uint)renderWidth, (uint)renderHeight,
                mipLevels: 1, flags: ResourceFlags.AllowRenderTarget));
            total = checked(total + rt * 2UL);
        }

        if (stack.HasActiveAt(D3D12PostProcessHookPoint.BeforeBloom)
            || stack.HasActiveAt(D3D12PostProcessHookPoint.AfterToneCurve)
            || stack.HasActiveAt(D3D12PostProcessHookPoint.FinalOutput))
        {
            ulong rt = Allocation(ResourceDescription.Texture2D(displayFormat, (uint)displayWidth, (uint)displayHeight,
                mipLevels: 1, flags: ResourceFlags.AllowRenderTarget));
            total = checked(total + rt * 2UL);
        }

        var inlineAssets = new HashSet<string>(StringComparer.Ordinal);
        var structuredKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var effect in stack.Effects)
        {
            if (!effect.IsActive) continue;
            foreach (var sub in effect.SubPasses)
            {
                if (sub.BufferBindings is not null)
                {
                    foreach (var buf in sub.BufferBindings)
                    {
                        string key = $"{buf.DataKey}:{buf.ElementStrideBytes}:{buf.ElementCount}";
                        if (!structuredKeys.Add(key)) continue;
                        ulong byteCount = (ulong)(buf.Data.IsEmpty ? checked(buf.ElementStrideBytes * buf.ElementCount) : buf.Data.Length);
                        if (byteCount > 0)
                            total = checked(total + Allocation(ResourceDescription.Buffer(byteCount)));
                    }
                }
                if (sub.TextureBindings is not null)
                {
                    foreach (var tex in sub.TextureBindings)
                    {
                        if (tex.InlineTexture is not { } inlineTex) continue;
                        string assetKey = $"{inlineTex.AssetKey}:{inlineTex.Format}:{inlineTex.Width}:{inlineTex.Height}:{tex.Encoding}";
                        if (!inlineAssets.Add(assetKey)) continue;
                        Format fmt = inlineTex.Format switch
                        {
                            D3D12PluginTexturePixelFormat.Rgba8Unorm => tex.Encoding == D3D12PluginTextureEncoding.SrgbColor ? Format.R8G8B8A8_UNorm_SRgb : Format.R8G8B8A8_UNorm,
                            D3D12PluginTexturePixelFormat.Rgba8UnormSrgb => Format.R8G8B8A8_UNorm_SRgb,
                            D3D12PluginTexturePixelFormat.Rgba16Float => Format.R16G16B16A16_Float,
                            D3D12PluginTexturePixelFormat.Rgba32Float => Format.R32G32B32A32_Float,
                            D3D12PluginTexturePixelFormat.R8Unorm => Format.R8_UNorm,
                            _ => Format.R8G8B8A8_UNorm,
                        };
                        var desc = ResourceDescription.Texture2D(fmt, (uint)inlineTex.Width, (uint)inlineTex.Height, mipLevels: 1);
                        total = checked(total + Allocation(desc));
                    }
                }
            }
        }
        _ = scene;
        return total;
    }

    internal D3D12GpuTarget RecordHook(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        D3D12GpuTarget input,
        D3D12GpuTarget? depthTarget,
        D3D12PostProcessHookPoint hookPoint,
        D3D12PostProcessStackDescriptor? stack,
        bool straightAlpha,
        out int drawCalls,
        Action<string, D3D12GpuTarget, D3D12GpuTarget>? onRecorded = null,
        Action<D3D12GpuTarget>? onTarget = null)
    {
        drawCalls = 0;
        if (stack is null || stack.IsEmpty || !stack.HasActiveAt(hookPoint))
            return input;

        if (!ReferenceEquals(context.Runtime, runtime) || !runtime.IsRecording)
            throw new InvalidOperationException("Post-process execution requires an open recording frame.");
        if (input.Depth || !input.Initialized || input.SampleCount != 1)
            throw new InvalidOperationException("Post-process execution requires an initialized 1x color target.");

        int width = input.Width, height = input.Height;
        int straightAlphaMode = input.Format == Format.R16G16B16A16_Float
            ? 1
            : (straightAlpha ? 2 : 0);

        var scene = frame.Surface.Snapshot;
        var camera = frame.Options?.CameraOverride ?? scene.Camera;
        var viewProj = camera.ViewProjection(width, height);
        Matrix4x4.Invert(viewProj, out var invViewProj);
        float fovRad = camera.VerticalFovDegrees is { } deg ? deg * (MathF.PI / 180f) : 0f;

        var device = context.Device;
        var commands = context.Commands;
        var root = GetRootSignature();
        var vs = GetFullscreenVs();
        int srvStride = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);
        var whiteGpu = cache.Texture(WhiteTexture, false);
        var dummyStructuredBuffer = cache.BufferByIdentity("plugin-dummy-structured-v1", new byte[256], ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource, "plugin-dummy-structured-v1").GPUVirtualAddress;

        Span<byte> pluginCbvStaging = stackalloc byte[D3D12PluginResourceLimits.MaxConstantBufferBytes];
        pluginCbvStaging[..256].Clear();
        ulong dummyPluginCbv = context.UploadConstants(pluginCbvStaging[..256]);

        string hookTag = hookPoint switch
        {
            D3D12PostProcessHookPoint.BeforePostProcess => "before-postprocess",
            D3D12PostProcessHookPoint.BeforeBloom => "before-bloom",
            D3D12PostProcessHookPoint.AfterToneCurve => "after-tone-curve",
            D3D12PostProcessHookPoint.FinalOutput => "final-output",
            _ => "hook",
        };

        var current = input;
        D3D12GpuTarget?[] scratchTargets = new D3D12GpuTarget?[3];
        var rtvHeap = runtime.Transients.Heap(new(DescriptorHeapType.RenderTargetView, 3));
        int rtvStride = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);

        D3D12GpuTarget AcquireScratchTarget(D3D12GpuTarget effectInput, D3D12GpuTarget prevOutput, string name)
        {
            for (int slotIndex = 0; slotIndex < scratchTargets.Length; slotIndex++)
            {
                var candidate = scratchTargets[slotIndex];
                if (candidate is not null
                    && !ReferenceEquals(candidate, effectInput)
                    && !ReferenceEquals(candidate, prevOutput)
                    && !ReferenceEquals(candidate, current))
                {
                    return candidate;
                }
            }
            for (int slotIndex = 0; slotIndex < scratchTargets.Length; slotIndex++)
            {
                if (scratchTargets[slotIndex] is not null)
                    continue;
                var res = runtime.Transients.Resource(context, HeapType.Default,
                    ResourceDescription.Texture2D(input.Format, (uint)width, (uint)height, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
                    ResourceStates.RenderTarget);
                var handle = rtvHeap.GetCPUDescriptorHandleForHeapStart().Offset(slotIndex, rtvStride);
                device.CreateRenderTargetView(res, null, handle);
                var created = runtime.Transients.Track(new D3D12GpuTarget(name, res, handle, width, height, input.Format, false));
                scratchTargets[slotIndex] = created;
                return created;
            }
            throw new InvalidOperationException("Exhausted post-process scratch targets.");
        }

        const int descriptorsPerPass = 3 + D3D12PluginResourceLimits.MaxTextureSlots;
        bool depthPreparedForHook = false;

        foreach (var effect in stack.Effects)
        {
            if (!effect.IsActive || effect.HookPoint != hookPoint)
                continue;

            bool hasSceneDepth = hookPoint == D3D12PostProcessHookPoint.BeforePostProcess
                && effect.NeedsSceneDepth
                && depthTarget is not null;

            if (hasSceneDepth && !depthPreparedForHook)
            {
                context.Transition(depthTarget!, ResourceStates.PixelShaderResource);
                depthPreparedForHook = true;
            }

            var effectInput = current;
            var passConstants = new PostProcessConstantsGpu(
                Viewport: new(width, height, 1f / width, 1f / height),
                Timing: new(stack.TimeSeconds, stack.FrameIndex, camera.Near, camera.Far),
                AlphaAndDepth: new((int)hookPoint, straightAlphaMode, hasSceneDepth ? 1f : 0f, fovRad),
                CameraPosition: new(camera.Eye, camera.VerticalFovDegrees is null ? 1f : 0f),
                ViewProjection: viewProj,
                InvViewProjection: invViewProj);
            ulong hostCbvAddr = context.UploadConstants(passConstants);

            var prevPassOutput = effectInput;
            for (int p = 0; p < effect.SubPasses.Count; p++)
            {
                var subPass = effect.SubPasses[p];
                var target = AcquireScratchTarget(effectInput, prevPassOutput, $"$pp-{hookTag}-{effect.EffectId}-{p}");

                var ps = GetPixelShader(effect.EffectId, subPass, hookPoint, hasSceneDepth, straightAlphaMode);
                var pso = GetPipeline(root, vs, ps, effect.EffectId, subPass, hookPoint, hasSceneDepth, straightAlphaMode, input.Format);

                var srvHeap = runtime.Transients.Heap(new(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView,
                    descriptorsPerPass, DescriptorHeapFlags.ShaderVisible));
                runtime.DescriptorHighWater = Math.Max(runtime.DescriptorHighWater, descriptorsPerPass);
                var srvStart = srvHeap.GetCPUDescriptorHandleForHeapStart();

                device.CreateShaderResourceView(effectInput.Resource, null, srvStart);
                device.CreateShaderResourceView(prevPassOutput.Resource, null, srvHeap.GetCPUDescriptorHandleForHeapStart().Offset(1, srvStride));
                if (hasSceneDepth)
                {
                    Format depthSrvFormat = depthTarget!.Depth
                        ? D3D12ScreenSpaceAoPass.DepthSrvFormat(depthTarget.Format)
                        : depthTarget.Format;
                    device.CreateShaderResourceView(depthTarget.Resource, new ShaderResourceViewDescription
                    {
                        Format = depthSrvFormat,
                        ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                        Shader4ComponentMapping = ShaderComponentMapping.Default,
                        Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
                    }, srvHeap.GetCPUDescriptorHandleForHeapStart().Offset(2, srvStride));
                }
                else
                {
                    device.CreateShaderResourceView(whiteGpu, null, srvHeap.GetCPUDescriptorHandleForHeapStart().Offset(2, srvStride));
                }

                WritePluginTextureDescriptors(device, scene, subPass.TextureBindings, srvStart, 3, srvStride, whiteGpu);

                commands.UnsetRenderTargets();
                context.Transition(effectInput, ResourceStates.PixelShaderResource);
                context.Transition(prevPassOutput, ResourceStates.PixelShaderResource);
                if (hasSceneDepth)
                    context.Transition(depthTarget!, ResourceStates.PixelShaderResource);
                context.Transition(target, ResourceStates.RenderTarget);

                commands.SetDescriptorHeaps(srvHeap);
                commands.OMSetRenderTargets(target.Handle);
                commands.RSSetViewport(0, 0, width, height, 0, 1);
                commands.RSSetScissorRect(new RawRect(0, 0, width, height));
                commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                commands.SetGraphicsRootSignature(root);
                commands.SetPipelineState(pso);

                commands.SetGraphicsRootConstantBufferView(0, hostCbvAddr);
                commands.SetGraphicsRootDescriptorTable(1, srvHeap.GetGPUDescriptorHandleForHeapStart());

                if (!subPass.ConstantBufferData.IsEmpty)
                {
                    int padded = (subPass.ConstantBufferData.Length + 255) & ~255;
                    var staged = pluginCbvStaging[..padded];
                    subPass.ConstantBufferData.Span.CopyTo(staged);
                    staged[subPass.ConstantBufferData.Length..].Clear();
                    commands.SetGraphicsRootConstantBufferView(2, context.UploadConstants(staged));
                }
                else
                {
                    commands.SetGraphicsRootConstantBufferView(2, dummyPluginCbv);
                }

                commands.SetGraphicsRootDescriptorTable(3, srvHeap.GetGPUDescriptorHandleForHeapStart().Offset(3, srvStride));

                for (int slot = 0; slot < D3D12PluginResourceLimits.MaxStructuredBufferSlots; slot++)
                {
                    ulong bufAddr = dummyStructuredBuffer;
                    if (subPass.BufferBindings is { Count: > 0 } buffers)
                    {
                        for (int b = 0; b < buffers.Count; b++)
                        {
                            if (buffers[b].SlotIndex == slot)
                            {
                                bufAddr = ResolveBufferAddress(buffers[b], cache);
                                break;
                            }
                        }
                    }
                    commands.SetGraphicsRootShaderResourceView(4 + slot, bufAddr);
                }

                commands.DrawInstanced(3, 1, 0, 0);
                target.Initialized = true;
                commands.UnsetRenderTargets();

                onRecorded?.Invoke($"postprocess:{hookTag}:{effect.EffectId}:{subPass.SubPassId}", target, depthTarget ?? target);
                onTarget?.Invoke(target);
                drawCalls++;
                prevPassOutput = target;
            }
            current = prevPassOutput;
        }

        return current;
    }

    private void WritePluginTextureDescriptors(
        ID3D12Device device,
        SceneSnapshot scene,
        IReadOnlyList<D3D12PluginTextureBinding>? bindings,
        CpuDescriptorHandle srvStart,
        int baseOffset,
        int srvStride,
        ID3D12Resource whiteGpu)
    {
        for (int s = 0; s < D3D12PluginResourceLimits.MaxTextureSlots; s++)
        {
            D3D12PluginTextureBinding? found = null;
            if (bindings is not null)
            {
                for (int j = 0; j < bindings.Count; j++)
                {
                    if (bindings[j].SlotIndex == s) { found = bindings[j]; break; }
                }
            }

            var dst = srvStart;
            dst.Offset(baseOffset + s, srvStride);
            if (found is null || (found.SceneTextureIndex < 0 && found.InlineTexture is null))
            {
                device.CreateShaderResourceView(whiteGpu, null, dst);
                continue;
            }

            if (found.InlineTexture is { } inlineTex)
            {
                var effectiveMip = found.MipRule != D3D12PluginTextureMipRule.FromSource ? found.MipRule : inlineTex.MipRule;
                var gpuTex = cache.PluginInlineTexture(inlineTex, found.Encoding, effectiveMip);
                int mipLevels = effectiveMip == D3D12PluginTextureMipRule.PointNoMip ? 1 : gpuTex.Description.MipLevels;
                device.CreateShaderResourceView(gpuTex, new ShaderResourceViewDescription
                {
                    Format = gpuTex.Description.Format,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = mipLevels },
                }, dst);
            }
            else
            {
                var sceneTex = scene.Textures[found.SceneTextureIndex];
                bool genMips = found.MipRule == D3D12PluginTextureMipRule.GenerateMips && sceneTex.Kind == SceneTextureKind.Image;
                var gpuTex = cache.TextureColor(sceneTex, found.Encoding, genMips);
                int mipLevels = found.MipRule == D3D12PluginTextureMipRule.PointNoMip ? 1 : gpuTex.Description.MipLevels;
                Format viewFormat = found.Encoding == D3D12PluginTextureEncoding.SrgbColor
                    ? Format.R8G8B8A8_UNorm_SRgb
                    : Format.R8G8B8A8_UNorm;
                device.CreateShaderResourceView(gpuTex, new ShaderResourceViewDescription
                {
                    Format = viewFormat,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = mipLevels },
                }, dst);
            }
        }
    }

    private static ulong ResolveBufferAddress(D3D12PluginBufferBinding binding, D3D12GpuCache cache)
    {
        if (!binding.Data.IsEmpty)
        {
            string identity = $"{binding.DataKey}:{binding.ElementStrideBytes}:{binding.ElementCount}:{Convert.ToHexString(SHA256.HashData(binding.Data.Span))}";
            return cache.BufferByIdentity($"pp-struct:{binding.DataKey}",
                binding.Data.Span, ResourceStates.PixelShaderResource, identity).GPUVirtualAddress;
        }
        int byteCount = checked(binding.ElementStrideBytes * binding.ElementCount);
        return cache.BufferByIdentity($"pp-struct:{binding.DataKey}",
            new byte[byteCount], ResourceStates.PixelShaderResource, $"{binding.DataKey}:zero:{byteCount}").GPUVirtualAddress;
    }

    private ID3D12RootSignature GetRootSignature()
        => cache.Get("plugin-postprocess:root", () => runtime.CreateRootSignature(
            new RootSignatureDescription(RootSignatureFlags.None,
                [
                    new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.Pixel),
                    new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 3, 0, 0)), ShaderVisibility.Pixel),
                    new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 2), ShaderVisibility.Pixel),
                    new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, D3D12PluginResourceLimits.MaxTextureSlots, 0, 2)), ShaderVisibility.Pixel),
                    new(RootParameterType.ShaderResourceView, new RootDescriptor(12, 2), ShaderVisibility.Pixel),
                    new(RootParameterType.ShaderResourceView, new RootDescriptor(13, 2), ShaderVisibility.Pixel),
                    new(RootParameterType.ShaderResourceView, new RootDescriptor(14, 2), ShaderVisibility.Pixel),
                    new(RootParameterType.ShaderResourceView, new RootDescriptor(15, 2), ShaderVisibility.Pixel),
                ],
                [
                    StaticSampler(0, 0, Filter.MinMagMipPoint, TextureAddressMode.Clamp),
                    StaticSampler(1, 0, Filter.MinMagMipLinear, TextureAddressMode.Clamp),
                    StaticSampler(0, 2, Filter.MinMagMipLinear, TextureAddressMode.Wrap),
                    StaticSampler(1, 2, Filter.MinMagMipLinear, TextureAddressMode.Clamp),
                    StaticSampler(2, 2, Filter.MinMagMipPoint, TextureAddressMode.Wrap),
                    StaticSampler(3, 2, Filter.MinMagMipPoint, TextureAddressMode.Clamp),
                ]),
            RootSignatureVersion.Version10));

    private static StaticSamplerDescription StaticSampler(int register, int space, Filter filter, TextureAddressMode mode)
        => new(ShaderVisibility.Pixel, register, space)
        {
            Filter = filter,
            AddressU = mode,
            AddressV = mode,
            AddressW = mode,
            MinLOD = 0f,
            MaxLOD = float.MaxValue,
        };

    private byte[] GetFullscreenVs()
    {
        if (fullscreenVs is not null) return fullscreenVs;
        fullscreenVs = D3D12FxcShaderCache.Compile(FullscreenVsSource, "VSMain", "PluginPostProcessVs.hlsl", "vs_5_1", CompileFlags);
        runtime.ShaderCompilations++;
        return fullscreenVs;
    }

    private byte[] GetPixelShader(
        string effectId,
        D3D12PostProcessSubPassDescriptor subPass,
        D3D12PostProcessHookPoint hookPoint,
        bool hasSceneDepth,
        int straightAlphaMode)
    {
        var key = new PixelShaderKey(effectId, subPass.SubPassId, subPass.EffectiveContentHash, subPass.EntryPoint,
            hookPoint, hasSceneDepth, straightAlphaMode);
        if (compiledPixelShaders.TryGetValue(key, out var found))
            return found;

        var sb = new StringBuilder(4096);
        sb.Append("#define MDA_PP_HOOK_POINT ").Append((int)hookPoint).AppendLine();
        sb.Append("#define MDA_PP_HAS_SCENE_DEPTH ").Append(hasSceneDepth ? '1' : '0').AppendLine();
        sb.Append("#define MDA_PP_STRAIGHT_ALPHA ").Append(straightAlphaMode).AppendLine();
        if (subPass.Defines is not null)
        {
            foreach (var (macro, val) in subPass.Defines.OrderBy(static p => p.Key, StringComparer.Ordinal))
                sb.Append("#define ").Append(macro).Append(' ').AppendLine(val);
        }
        sb.AppendLine(PostProcessPreamble);
        sb.AppendLine(subPass.HlslSource.ReplaceLineEndings("\n"));

        string fileToken = $"PluginPostProcess_{SanitizeToken(effectId)}_{SanitizeToken(subPass.SubPassId)}.hlsl";
        var compiled = D3D12FxcShaderCache.Compile(sb.ToString(), subPass.EntryPoint, fileToken, "ps_5_1", CompileFlags);
        runtime.ShaderCompilations++;
        compiledPixelShaders.Add(key, compiled);
        return compiled;
    }

    private ID3D12PipelineState GetPipeline(
        ID3D12RootSignature root,
        byte[] vs,
        byte[] ps,
        string effectId,
        D3D12PostProcessSubPassDescriptor subPass,
        D3D12PostProcessHookPoint hookPoint,
        bool hasSceneDepth,
        int straightAlphaMode,
        Format targetFormat)
    {
        string psoKey = $"pp:pso:{effectId}:{subPass.SubPassId}:{subPass.EffectiveContentHash}:{subPass.EntryPoint}:{(int)hookPoint}:{hasSceneDepth}:{straightAlphaMode}:{targetFormat}";
        return cache.Get(psoKey, () =>
        {
            var pso = runtime.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature = root,
                VertexShader = vs,
                PixelShader = ps,
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = RasterizerDescription.CullNone,
                DepthStencilState = DepthStencilDescription.None,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [targetFormat],
                SampleDescription = new(1, 0),
            });
            runtime.PipelineCreations++;
            return pso;
        });
    }

    private static string SanitizeToken(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_');
        return sb.Length == 0 ? "pp" : sb.ToString();
    }

    private const string FullscreenVsSource = """
        struct MdaPostProcessVSOut {
            float4 Position : SV_Position;
            float2 Uv : TEXCOORD0;
        };
        MdaPostProcessVSOut VSMain(uint id : SV_VertexID) {
            MdaPostProcessVSOut o;
            o.Uv = float2((id << 1) & 2, id & 2);
            o.Position = float4(o.Uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
            return o;
        }
        """;

    private const string PostProcessPreamble = """
        cbuffer MdaPostProcessConstants : register(b0, space0) {
            float4 MdaViewport;          // x=width, y=height, z=1/width, w=1/height
            float4 MdaTiming;            // x=timeSeconds, y=frameIndex, z=near, w=far
            float4 MdaAlphaAndDepth;     // x=hookPoint(0..3), y=straightAlphaMode(0..2), z=hasSceneDepth(0|1), w=fovRadiansOrZero
            float4 MdaCameraPosition;    // xyz=eye, w=isOrthographic(0|1)
            row_major float4x4 MdaViewProjection;
            row_major float4x4 MdaInvViewProjection;
        };
        Texture2D<float4> MdaSceneColor : register(t0, space0);
        Texture2D<float4> MdaPrevPassColor : register(t1, space0);
        Texture2D<float> MdaSceneDepth : register(t2, space0);
        SamplerState MdaPostProcessPointClamp : register(s0, space0);
        SamplerState MdaPostProcessLinearClamp : register(s1, space0);

        SamplerState MdaLinearWrapSampler : register(s0, space2);
        SamplerState MdaLinearClampSampler : register(s1, space2);
        SamplerState MdaPointWrapSampler : register(s2, space2);
        SamplerState MdaPointClampSampler : register(s3, space2);

        struct MdaPostProcessVSOut {
            float4 Position : SV_Position;
            float2 Uv : TEXCOORD0;
        };

        float4 MdaSampleSceneColor(float2 uv) {
            return MdaSceneColor.SampleLevel(MdaPostProcessLinearClamp, uv, 0);
        }
        float4 MdaSamplePrevPassColor(float2 uv) {
            return MdaPrevPassColor.SampleLevel(MdaPostProcessLinearClamp, uv, 0);
        }
        float MdaLoadSceneDepth(int2 pixel) {
            return MdaSceneDepth.Load(int3(pixel, 0));
        }
        float MdaSampleSceneDepth(float2 uv) {
            return MdaSceneDepth.SampleLevel(MdaPostProcessPointClamp, uv, 0);
        }
        """;
}
