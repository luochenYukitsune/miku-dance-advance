// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Text;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Yukiori.Rendering.D3D12.ModernV2;

/// <summary>
/// Embedded Modern V2 HLSL/HLSLI shader source provider and DXC SM6.0+ PSO cache.
/// Uses <see cref="IDxcIncludeSource"/> + native COM <c>IDxcIncludeHandler</c>;
/// ZERO string <c>.Replace()</c> or Regex shader patching.
/// All graphics and compute PSOs bind <see cref="ModernV2Bindless.GlobalRootSignature"/> (zero StaticSamplers)
/// so they participate in <see cref="ID3D12PipelineLibrary"/> disk caching.
/// </summary>
internal sealed class ModernV2ShaderLibrary : IDxcIncludeSource, IDisposable
{
    internal const string ResourcePrefix = "D3D12.ModernV2.Shaders.";

    private static readonly ConcurrentDictionary<string, string> EmbeddedCache = new(StringComparer.OrdinalIgnoreCase);

    internal static IDxcIncludeSource SharedIncludeSource { get; } = new EmbeddedV2IncludeSource();

    private sealed class EmbeddedV2IncludeSource : IDxcIncludeSource
    {
        public bool TryResolveInclude(string normalizedPath, out string content)
            => TryReadEmbedded(normalizedPath, out content);
    }

    internal static IReadOnlyList<DxcShaderWarmupRequest> GetCorePrewarmRequests()
    {
        var extDefines = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["MDA_V2_HAS_VERTEX_EXTRAS"] = "1",
        };
        var stdZDefines = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["MDA_STANDARD_Z"] = "1",
        };
        var stdZExtDefines = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["MDA_STANDARD_Z"] = "1",
            ["MDA_V2_HAS_VERTEX_EXTRAS"] = "1",
        };

        var requests = new List<DxcShaderWarmupRequest>(34);
        void Add(string fileName, string entryPoint, string profile, IReadOnlyDictionary<string, string?>? defines = null)
            => requests.Add(new DxcShaderWarmupRequest(
                ReadEmbedded(fileName),
                entryPoint,
                profile,
                defines,
                SharedIncludeSource,
                $"ModernV2/{fileName}"));

        Add("ShadowDepth.hlsl", "VSDepth", "vs_6_0");
        Add("ShadowDepth.hlsl", "VSDepth", "vs_6_0", extDefines);
        Add("ShadowDepth.hlsl", "PSDepthCutout", "ps_6_0");
        Add("ShadowDepth.hlsl", "PSDepthCutout", "ps_6_0", extDefines);
        Add("GroundShadow.hlsl", "VSGroundShadow", "vs_6_0");
        Add("GroundShadow.hlsl", "PSGroundShadow", "ps_6_0");

        Add("BasePass.hlsl", "VSMainV2", "vs_6_0");
        Add("BasePass.hlsl", "VSMainV2", "vs_6_0", extDefines);
        Add("BasePass.hlsl", "PSMainV2", "ps_6_0");
        Add("BasePass.hlsl", "PSMainV2", "ps_6_0", extDefines);
        Add("BasePass.hlsl", "PSEyeOverHair", "ps_6_0");
        Add("BasePass.hlsl", "PSEyeOverHair", "ps_6_0", extDefines);

        Add("OutlinePass.hlsl", "VSOutline", "vs_6_0");
        Add("OutlinePass.hlsl", "VSOutline", "vs_6_0", extDefines);
        Add("OutlinePass.hlsl", "VSOutline", "vs_6_0", stdZDefines);
        Add("OutlinePass.hlsl", "VSOutline", "vs_6_0", stdZExtDefines);
        Add("OutlinePass.hlsl", "PSOutline", "ps_6_0");
        Add("OutlinePass.hlsl", "PSOutlineDepth", "ps_6_0");

        Add("SkyBackground.hlsl", "FullscreenVSMain", "vs_6_0");
        Add("SkyBackground.hlsl", "PSSkyBackground", "ps_6_0");

        Add("PostSsaoGtao.hlsl", "PSSsaoRaw", "ps_6_0");
        Add("PostSsaoGtao.hlsl", "PSSsaoBilateralComposite", "ps_6_0");
        Add("PostContactShadow.hlsl", "PSContactShadow", "ps_6_0");
        Add("PostContactShadow.hlsl", "PSContactShadow", "ps_6_0", new Dictionary<string, string?> { ["MDA_V2_CONTACT_MSAA"] = "1" });
        Add("PostDepthRim.hlsl", "PSDepthRim", "ps_6_0");
        Add("PostBloom.hlsl", "PSBloomPrefilter", "ps_6_0");
        Add("PostBloom.hlsl", "PSBloomDownsample", "ps_6_0");
        Add("PostBloom.hlsl", "PSBloomUpsample", "ps_6_0");
        Add("PostBloom.hlsl", "PSBloomComposite", "ps_6_0");
        Add("PostBloom.hlsl", "PSDiffusionBlur", "ps_6_0");
        Add("PostToneMap.hlsl", "PSToneMap", "ps_6_0");
        Add("PostExtractReactive.hlsl", "PSExtractReactive", "ps_6_0");
        Add("PostResolveMsaa.hlsl", "PSResolveMsaa", "ps_6_0");

        return requests;
    }

    private readonly D3D12GpuRuntime runtime;
    private readonly ModernV2Bindless bindless;
    private readonly DxcShaderCompiler compiler;
    private readonly ConcurrentDictionary<string, string> virtualOverlay = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ID3D12PipelineState> pipelines = new(StringComparer.Ordinal);
    private readonly object psoGate = new();
    private bool disposed;

    internal ModernV2ShaderLibrary(D3D12GpuRuntime runtime, ModernV2Bindless bindless, DxcShaderCompiler? compiler = null)
    {
        this.runtime = runtime;
        this.bindless = bindless;
        this.compiler = compiler ?? runtime.GetOrCreateDxcCompiler();
    }

    internal static IReadOnlyList<string> ListEmbeddedV2ShaderNames()
        => typeof(ModernV2ShaderLibrary).Assembly
            .GetManifestResourceNames()
            .Where(static n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            .Select(static n => n[ResourcePrefix.Length..])
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray();

    internal static bool TryReadEmbedded(string name, out string content)
    {
        string normalized = DxcIncludePathUtility.Normalize(name);
        int slash = normalized.LastIndexOf('/');
        string fileName = slash >= 0 ? normalized[(slash + 1)..] : normalized;
        if (EmbeddedCache.TryGetValue(fileName, out content!))
            return true;

        using var stream = typeof(ModernV2ShaderLibrary).Assembly.GetManifestResourceStream(ResourcePrefix + fileName);
        if (stream is null)
        {
            content = string.Empty;
            return false;
        }
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        content = reader.ReadToEnd().ReplaceLineEndings("\n");
        EmbeddedCache[fileName] = content;
        return true;
    }

    internal static string ReadEmbedded(string fileName)
        => TryReadEmbedded(fileName, out string content)
            ? content
            : throw new InvalidOperationException($"Missing embedded Modern V2 shader resource: {ResourcePrefix}{fileName}");

    /// <summary>Registers a virtual HLSLI/HLSL include file (for V2 Style Plugins ABI v2).</summary>
    internal void RegisterVirtualFile(string virtualPath, string hlslContent)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        ArgumentNullException.ThrowIfNull(hlslContent);
        virtualOverlay[DxcIncludePathUtility.Normalize(virtualPath)] = hlslContent.ReplaceLineEndings("\n");
    }

    public bool TryResolveInclude(string normalizedPath, out string content)
    {
        string norm = DxcIncludePathUtility.Normalize(normalizedPath);
        if (virtualOverlay.TryGetValue(norm, out content!))
            return true;
        return TryReadEmbedded(norm, out content);
    }

    internal byte[] CompileVertex(string fileName, string entryPoint = "VSMain", IReadOnlyDictionary<string, string?>? defines = null, string profile = "vs_6_0")
    {
        string src = ReadEmbedded(fileName);
        var res = compiler.CompileVertex(src, entryPoint, profile, this, defines, $"ModernV2/{fileName}");
        if (!res.CacheHit) runtime.ShaderCompilations++;
        return res.Dxil;
    }

    internal byte[] CompilePixel(string fileName, string entryPoint = "PSMain", IReadOnlyDictionary<string, string?>? defines = null, string profile = "ps_6_0")
    {
        string src = ReadEmbedded(fileName);
        var res = compiler.CompilePixel(src, entryPoint, profile, this, defines, $"ModernV2/{fileName}");
        if (!res.CacheHit) runtime.ShaderCompilations++;
        return res.Dxil;
    }

    internal byte[] CompilePluginPixel(ModernV2PluginSurfaceShaderSpec spec, bool hasVertexExtras, string entryPoint = ModernV2ShaderAbi.DefaultPixelEntry, string profile = "ps_6_0")
    {
        var res = ModernV2ShaderAbi.CompilePluginPixel(compiler, spec, hasVertexExtras, entryPoint, profile);
        if (!res.CacheHit) runtime.ShaderCompilations++;
        return res.Dxil;
    }

    internal byte[] CompilePluginOutlinePixel(ModernV2PluginSurfaceShaderSpec spec, string entryPoint = ModernV2ShaderAbi.DefaultOutlinePixelEntry, string profile = "ps_6_0")
    {
        var res = ModernV2ShaderAbi.CompilePluginOutlinePixel(compiler, spec, entryPoint, profile);
        if (!res.CacheHit) runtime.ShaderCompilations++;
        return res.Dxil;
    }

    internal byte[] CompileCompute(string fileName, string entryPoint = "CSMain", IReadOnlyDictionary<string, string?>? defines = null, string profile = "cs_6_0")
    {
        string src = ReadEmbedded(fileName);
        var res = compiler.CompileCompute(src, entryPoint, profile, this, defines, $"ModernV2/{fileName}");
        if (!res.CacheHit) runtime.ShaderCompilations++;
        return res.Dxil;
    }

    internal byte[] CompilePixelSource(string source, string virtualSourceName, string entryPoint = "PSMain", IReadOnlyDictionary<string, string?>? defines = null, string profile = "ps_6_0")
    {
        var res = compiler.CompilePixel(source, entryPoint, profile, this, defines, virtualSourceName);
        if (!res.CacheHit) runtime.ShaderCompilations++;
        return res.Dxil;
    }

    internal ID3D12PipelineState GetOrCreateGraphicsPso(string key, Func<GraphicsPipelineStateDescription> createDescription)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        lock (psoGate)
        {
            if (pipelines.TryGetValue(key, out var existing))
                return existing;
            var desc = createDescription();
            desc.RootSignature = bindless.GlobalRootSignature;
            var pso = runtime.CreateGraphicsPipelineState(desc);
            runtime.PipelineCreations++;
            pipelines[key] = pso;
            return pso;
        }
    }

    internal ID3D12PipelineState GetOrCreateComputePso(string key, byte[] computeShader)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        lock (psoGate)
        {
            if (pipelines.TryGetValue(key, out var existing))
                return existing;
            var pso = runtime.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.GlobalRootSignature,
                ComputeShader = computeShader,
            });
            runtime.PipelineCreations++;
            pipelines[key] = pso;
            return pso;
        }
    }

    internal static InputLayoutDescription ShadowVertexInputLayout { get; } = new(
        new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0, InputClassification.PerVertexData, 0),
        new InputElementDescription("NORMAL", 0, Format.R32G32B32_Float, 12, 0, InputClassification.PerVertexData, 0),
        new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 24, 0, InputClassification.PerVertexData, 0));

    internal static InputLayoutDescription ShadowExtendedVertexInputLayout { get; } = new(
        new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0, InputClassification.PerVertexData, 0),
        new InputElementDescription("NORMAL", 0, Format.R32G32B32_Float, 12, 0, InputClassification.PerVertexData, 0),
        new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 24, 0, InputClassification.PerVertexData, 0),
        new InputElementDescription("NORMAL", 1, Format.R32G32B32_Float, 0, 1, InputClassification.PerVertexData, 0),
        new InputElementDescription("TEXCOORD", 1, Format.R32_Float, 12, 1, InputClassification.PerVertexData, 0),
        new InputElementDescription("COLOR", 0, Format.R32G32B32A32_Float, 16, 1, InputClassification.PerVertexData, 0));

    internal static InputLayoutDescription StandardVertexInputLayout { get; } = new(
        new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0, InputClassification.PerVertexData, 0),
        new InputElementDescription("NORMAL", 0, Format.R32G32B32_Float, 12, 0, InputClassification.PerVertexData, 0),
        new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 24, 0, InputClassification.PerVertexData, 0),
        new InputElementDescription("POSITION", 1, Format.R32G32B32_Float, 0, 2, InputClassification.PerVertexData, 0));

    internal static InputLayoutDescription ExtendedVertexInputLayout { get; } = new(
        new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0, InputClassification.PerVertexData, 0),
        new InputElementDescription("NORMAL", 0, Format.R32G32B32_Float, 12, 0, InputClassification.PerVertexData, 0),
        new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 24, 0, InputClassification.PerVertexData, 0),
        new InputElementDescription("NORMAL", 1, Format.R32G32B32_Float, 0, 1, InputClassification.PerVertexData, 0),
        new InputElementDescription("TEXCOORD", 1, Format.R32_Float, 12, 1, InputClassification.PerVertexData, 0),
        new InputElementDescription("COLOR", 0, Format.R32G32B32A32_Float, 16, 1, InputClassification.PerVertexData, 0),
        new InputElementDescription("POSITION", 1, Format.R32G32B32_Float, 0, 2, InputClassification.PerVertexData, 0));

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lock (psoGate)
        {
            foreach (var pso in pipelines.Values)
                pso.Dispose();
            pipelines.Clear();
        }
    }
}
