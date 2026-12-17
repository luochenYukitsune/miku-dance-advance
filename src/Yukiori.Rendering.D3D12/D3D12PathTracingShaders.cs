// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Rendering.D3D12;

/// <summary>HLSL compute, denoiser, and resolve shaders for full multi-bounce path tracing.
/// Reuses <see cref="D3D12HardwareRayGi.TraceSource"/> (DXR RayQuery 1.1) and
/// <see cref="D3D12SoftwareRayGi.TraceSource"/> (Software BVH Compute) so both backends share
/// identical camera rays, alpha cutout traversal, NEE direct lights, Russian Roulette,
/// firefly clamping, progressive accumulation, and ToonHybrid / Physical shading contracts.</summary>
internal static class D3D12PathTracingShaders
{
    internal static DxcShaderWarmupRequest GetTracePrewarmRequest(bool hardware, bool textureMorph, bool subTexture)
    {
        var defines = hardware ? new Dictionary<string, string?> { ["PT_HARDWARE"] = "1" } : null;
        return new(TraceShaderSource(hardware, textureMorph, subTexture), "CSPathTrace", hardware ? "cs_6_5" : "cs_6_0", defines);
    }

    internal static DxcShaderWarmupRequest GetDenoisePrewarmRequest()
        => new(DenoiserSource, "CSDenoise", "cs_6_0");

    internal static IEnumerable<D3D12FxcShaderRequest> GetResolvePrewarmRequests()
    {
        const Vortice.D3DCompiler.ShaderFlags flags = Vortice.D3DCompiler.ShaderFlags.EnableStrictness | Vortice.D3DCompiler.ShaderFlags.IeeeStrictness;
        yield return new(ResolveSource, "VSResolve", "pathtrace-resolve.hlsl", "vs_5_1", flags);
        yield return new(ResolveSource, "PSResolve", "pathtrace-resolve.hlsl", "ps_5_1", flags);
    }

    internal static string TraceShaderSource(bool hardware, bool textureMorph, bool subTexture, bool skyEnv = false)
    {
        string shared = SharedHeader;
        shared = D3D12EmbeddedShaders.ReplaceAnchorWithLineSync(
            shared,
            "// PT_DIFFUSE_ALBEDO_HOOK",
            textureMorph ? TextureMorphHook : DefaultDiffuseHook);
        shared = D3D12EmbeddedShaders.ReplaceAnchorWithLineSync(
            shared,
            "// PT_SUBTEXTURE_HOOK",
            subTexture ? SubTextureUvHook : DefaultSubTextureUvHook);

        _ = skyEnv;
        string trace = hardware
            ? D3D12EmbeddedShaders.PrependLineDirective("RayGiHardwareTrace.hlsl", D3D12HardwareRayGi.TraceSource)
            : D3D12EmbeddedShaders.PrependLineDirective("RayGiSoftwareTrace.hlsl", D3D12SoftwareRayGi.TraceSource);
        return shared + "\n"
            + trace + "\n"
            + D3D12EmbeddedShaders.PrependLineDirective("NativeLightModel.hlsl", NativeLightModel.Hlsl) + "\n"
            + PathTraceIntegrator;
    }

    private static string SharedHeader => D3D12EmbeddedShaders.ReadWithLineDirective("PathTracingCommon.hlsl");

    private static string DefaultDiffuseHook => D3D12EmbeddedShaders.ReadWithLineDirective("PathTracingDiffuseDefault.hlsl");

    private static string TextureMorphHook => D3D12EmbeddedShaders.ReadWithLineDirective("PathTracingDiffuseMorph.hlsl");

    private static string DefaultSubTextureUvHook => D3D12EmbeddedShaders.ReadWithLineDirective("PathTracingSubTextureDefault.hlsl");

    private static string SubTextureUvHook => D3D12EmbeddedShaders.ReadWithLineDirective("PathTracingSubTexture.hlsl");

    private static string PathTraceIntegrator => D3D12EmbeddedShaders.ReadWithLineDirective("PathTracingIntegrator.hlsl");

    internal static readonly string DenoiserSource = D3D12EmbeddedShaders.ReadWithLineDirective("PathTracingDenoiser.hlsl");

    internal static readonly string ResolveSource = D3D12EmbeddedShaders.ReadWithLineDirective("PathTracingResolve.hlsl");
}
