using Mmd.Modern.Core;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Mmd.Modern.Rendering.D3D12;

internal sealed partial class D3D12TemporalInputPass
{
    private readonly record struct CharacterPipelineKey(OriginalTextureSampling Sampling, Format DepthFormat, CullMode Cull,
        bool WriteDepth, bool Reactive, bool Ground, bool Stencil, bool Simple, bool ModernOutline,
        bool SubTexture, OriginalTextureSampling ShadowSampling, bool FrontCounterClockwise, bool EditorVisibility = false,
        bool SharedEditorGeometry = false);
    private sealed record CharacterPipeline(ID3D12RootSignature Root, ID3D12PipelineState State);
    private readonly Dictionary<CharacterPipelineKey, CharacterPipeline> characterPipelines = [];
    private readonly Dictionary<string, byte[]> characterShaders = [];

    private CharacterPipeline GetCharacterPipeline(CharacterPipelineKey key)
    {
        if (characterPipelines.TryGetValue(key, out var existing)) return existing;
        var sampler = new StaticSamplerDescription(ShaderVisibility.Pixel, 0, 0)
        {
            Filter = key.Sampling is OriginalTextureSampling.LinearClamp or OriginalTextureSampling.LinearWrap
                ? Filter.MinMagMipLinear : Filter.MinMagMipPoint,
            AddressU = key.Sampling is OriginalTextureSampling.LinearWrap or OriginalTextureSampling.PointWrap ? TextureAddressMode.Wrap : TextureAddressMode.Clamp,
            AddressV = key.Sampling is OriginalTextureSampling.LinearWrap or OriginalTextureSampling.PointWrap ? TextureAddressMode.Wrap : TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp
        };
        RootParameter[] parameters = [new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.All),
                new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 1, 0)), ShaderVisibility.Pixel),
                new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 1, 1)), ShaderVisibility.Pixel)];
        var samplers = new[] { sampler };
        if (key.SubTexture)
        {
            parameters = [..parameters,
                new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 1, 2)), ShaderVisibility.Pixel),
                new(RootParameterType.ConstantBufferView, new RootDescriptor(1, 0), ShaderVisibility.All),
                new(RootParameterType.ConstantBufferView, new RootDescriptor(3, 0), ShaderVisibility.Pixel)];
            var shadowSampler = new StaticSamplerDescription(ShaderVisibility.Pixel, 1, 0) {
                Filter = key.ShadowSampling is OriginalTextureSampling.LinearClamp or OriginalTextureSampling.LinearWrap
                    ? Filter.MinMagMipLinear : Filter.MinMagMipPoint,
                AddressU = key.ShadowSampling is OriginalTextureSampling.LinearWrap or OriginalTextureSampling.PointWrap
                    ? TextureAddressMode.Wrap : TextureAddressMode.Clamp,
                AddressV = key.ShadowSampling is OriginalTextureSampling.LinearWrap or OriginalTextureSampling.PointWrap
                    ? TextureAddressMode.Wrap : TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp };
            samplers = [sampler, shadowSampler];
        }
        var root = runtime.CreateRootSignature(new RootSignatureDescription(
            RootSignatureFlags.AllowInputAssemblerInputLayout, parameters, samplers),
            RootSignatureVersion.Version10);
        try
        {
            byte[] Shader(string entry, bool vertex)
            {
                string identity = key.SubTexture ? "subtexture:" + entry : entry;
                if (characterShaders.TryGetValue(identity, out var bytes)) return bytes;
                bytes = D3D12FxcShaderCache.Compile(CharacterShaderSource(key.SubTexture), entry, "CharacterTemporal.hlsl", vertex ? "vs_5_1" : "ps_5_1",
                    ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness);
                runtime.ShaderCompilations++; characterShaders.Add(identity, bytes); return bytes;
            }
            var raster = RasterizerDescription.CullNone; raster.CullMode = key.Cull; raster.FrontCounterClockwise = key.FrontCounterClockwise;
            if (key.ModernOutline) raster = CharacterOutlineRasterization.Biased(raster);
            var depth = DepthStencilDescription.Default;
            depth.DepthFunc = key.Ground || key.Simple ? ComparisonFunction.Less : ComparisonFunction.LessEqual;
            depth.DepthWriteMask = key.WriteDepth ? DepthWriteMask.All : DepthWriteMask.Zero;
            if (key.Stencil)
            {
                depth.StencilEnable = true; depth.StencilReadMask = 255; depth.StencilWriteMask = 255;
                depth.FrontFace.StencilFunc = key.Ground ? ComparisonFunction.Greater : ComparisonFunction.Always;
                depth.FrontFace.StencilPassOp = StencilOperation.Replace; depth.BackFace = depth.FrontFace;
            }
            var blend = BlendDescription.Opaque;
            blend.RenderTarget = (RenderTargetBlendDescription[])blend.RenderTarget.Clone();
            if (key.Reactive)
            {
                var target = blend.RenderTarget[0]; target.BlendEnable = true;
                target.SrcBlend = Blend.One; target.DestBlend = Blend.One; target.BlendOp = BlendOperation.Max;
                target.SrcBlendAlpha = Blend.One; target.DestBlendAlpha = Blend.One; target.BlendOpAlpha = BlendOperation.Max;
                blend.RenderTarget[0] = target;
            }
            else
            {
                // Both MRTs use the PS's exact 0/1 source alpha as a write selector. Unlike discard,
                // alpha=0 preserves the previous opaque inputs while still updating the real DSV/stencil.
                // With independent blending disabled this descriptor applies to both depth and motion MRTs.
                var target = blend.RenderTarget[0]; target.BlendEnable = true;
                target.SrcBlend = Blend.SourceAlpha; target.DestBlend = Blend.InverseSourceAlpha; target.BlendOp = BlendOperation.Add;
                target.SrcBlendAlpha = Blend.One; target.DestBlendAlpha = Blend.Zero; target.BlendOpAlpha = BlendOperation.Add;
                blend.RenderTarget[0] = target;
            }
            InputElementDescription[] layout = [
                new("POSITION", 0, Format.R32G32B32_Float, 0, 0), new("POSITION", 1, Format.R32G32B32_Float, 12, 0),
                new("NORMAL", 0, Format.R32G32B32_Float, 24, 0), new("TEXCOORD", 0, Format.R32G32_Float, 36, 0),
                new("POSITION", 2, Format.R32G32B32_Float, 44, 0)];
            if(key.SharedEditorGeometry)
                layout=[new("POSITION",0,Format.R32G32B32_Float,0,0),new("POSITION",1,Format.R32G32B32_Float,0,0),
                    new("NORMAL",0,Format.R32G32B32_Float,12,1),new("TEXCOORD",0,Format.R32G32_Float,24,1),
                    new("POSITION",2,Format.R32G32B32_Float,0,1)];
            if (key.SubTexture) layout = [..layout,key.SharedEditorGeometry
                ?new("TEXCOORD",1,Format.R32G32B32A32_Float,0,2):new("TEXCOORD",1,Format.R32G32B32A32_Float,0,1)];
            layout = [..layout, new("TEXCOORD",2,Format.R32G32B32A32_Float,0,3),
                new("TEXCOORD",3,Format.R32G32B32A32_Float,16,3)];
            var state = runtime.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature = root, VertexShader = Shader("VSCharacter", true), PixelShader = Shader(key.EditorVisibility ? "PSGuideVisibility" : key.Reactive ? "PSReactive" : "PSOpaque", false),
                InputLayout = new InputLayoutDescription(layout),
                BlendState = blend, SampleMask = uint.MaxValue, RasterizerState = raster, DepthStencilState = depth,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = key.Reactive ? [Format.R8_UNorm] : [Format.R32_Float, Format.R32G32_Float],
                DepthStencilFormat = key.DepthFormat, SampleDescription = new(1, 0)
            });
            runtime.PipelineCreations++;
            var created = new CharacterPipeline(root, state); characterPipelines.Add(key, created); return created;
        }
        catch { root.Dispose(); throw; }
    }

    internal static IEnumerable<D3D12FxcShaderRequest> GetCharacterPrewarmRequests(bool subTexture, bool includeReactive, bool includeEditorVisibility)
    {
        const ShaderFlags flags = ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness;
        string source = CharacterShaderSource(subTexture);
        yield return new(source, "VSCharacter", "CharacterTemporal.hlsl", "vs_5_1", flags);
        yield return new(source, "PSOpaque", "CharacterTemporal.hlsl", "ps_5_1", flags);
        if (includeReactive) yield return new(source, "PSReactive", "CharacterTemporal.hlsl", "ps_5_1", flags);
        if (includeEditorVisibility) yield return new(source, "PSGuideVisibility", "CharacterTemporal.hlsl", "ps_5_1", flags);
    }

    internal static string CharacterShaderSource(bool subTexture)
    {
        if (!subTexture) return CharacterSource;
        string source = CharacterSource
            .Replace("Texture2D<float4> DiffuseMap : register(t0);", "", StringComparison.Ordinal)
            .Replace("Texture2D<float4> SphereMap : register(t1);", "", StringComparison.Ordinal)
            .Replace("SamplerState SelectedSampler : register(s0);", "", StringComparison.Ordinal)
            .Replace("float3 SourcePosition : POSITION2;", "float3 SourcePosition : POSITION2; float4 AdditionalUv : TEXCOORD1;", StringComparison.Ordinal)
            .Replace("float4 LightClip : TEXCOORD4;", "float4 LightClip : TEXCOORD4; float3 CoverageNormal : TEXCOORD5; float3 CoverageWorldPosition : TEXCOORD6; float2 AdditionalUv : TEXCOORD7;", StringComparison.Ordinal);
        source = D3D12EmbeddedShaders.ReplaceAnchorWithLineSync(
            source,
            "o.LightClip = Controls.z > 0 ? mul(float4(Extent.z == 3 ? v.SourcePosition : v.Current,1),LightViewProjection) : float4(0,0,0,1);",
            D3D12EmbeddedShaders.ReadWithLineDirective("CharacterTemporalSubTextureVs.hlsl"));
        int start = source.IndexOf("float ActualAlpha(Vertex v)", StringComparison.Ordinal);
        int end = source.IndexOf("struct Targets", start, StringComparison.Ordinal);
        source = D3D12EmbeddedShaders.ReplaceAnchorWithLineSync(
            source,
            source[start..end],
            D3D12EmbeddedShaders.ReadWithLineDirective("CharacterTemporalSubTextureAlpha.hlsl"));
        return OriginalFrameShaders.TemporalSubTextureCoverageSource() + "\n" + source;
    }

    // Independently authored geometry/alpha contract, matching OriginalFrameShaders and OriginalOutlineMath.
    // Reactive policy follows AMD FidelityFX SDK 2.3 docs/techniques/super-resolution-upscaler.md:
    // sampled compositing alpha, clamped to .9. Max blend keeps overlapping layers conservative.
    // Official cached reference/license: references/rendering-upscale-20261022/fidelityfx-current/docs/license.md.
    // No upstream shader implementation is copied into this pass.
    private static string CharacterSource => D3D12EmbeddedShaders.ReadWithLineDirective("CharacterTemporal.hlsl");
}
