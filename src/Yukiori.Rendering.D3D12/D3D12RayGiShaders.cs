// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;

namespace Yukiori.Rendering.D3D12;

/// <summary>Material acceptance, random sequence and radiance are identical for both native intersection backends.</summary>
internal static class D3D12RayGiShaders
{
    internal static DxcShaderWarmupRequest GetPrewarmRequest(bool hardware, RayGiComposition composition, bool textureMorph, bool nativeLights, bool subTexture, bool skyEnv = false)
    {
        var defines = new Dictionary<string, string?>();
        if (hardware) defines.Add("GI_HARDWARE", "1");
        if (composition == RayGiComposition.ToonPalette) defines.Add("GI_TOON", "1");
        if (skyEnv) defines.Add("GI_SKY_ENV", "1");
        return new(Source(hardware, textureMorph, nativeLights, subTexture), "CSMain", hardware ? "cs_6_5" : "cs_6_0", defines);
    }

    internal static readonly string Shared = D3D12EmbeddedShaders.ReadWithLineDirective("RayGiCommon.hlsl");

    internal static readonly string Integrator = D3D12EmbeddedShaders.ReadWithLineDirective("RayGiIntegrator.hlsl");

    private static string DiffuseTextureMorphAlbedo => D3D12EmbeddedShaders.ReadWithLineDirective("RayGiDiffuseTextureMorph.hlsl");

    // Position/direction and artistic distance/cone falloff match NativeDirect. Secondary
    // diffuse radiance uses the existing integrator's Lambert cosine/pi, not primary toon.
    // Reference: Microsoft's MIT D3D12RaytracingSimpleLighting hit-position diffuse example;
    // no sample source copied. Visibility is the shared alpha-aware TraceAny implementation.
    private static string NativeLightSource => D3D12EmbeddedShaders.ReplaceAnchorWithLineSync(
        D3D12EmbeddedShaders.ReadWithLineDirective("RayGiNativeLights.hlsl"),
        "NATIVE_LIGHT_MODEL",
        D3D12EmbeddedShaders.PrependLineDirective("NativeLightModel.hlsl", NativeLightModel.Hlsl));

    private static string SubTextureCoordinates => D3D12EmbeddedShaders.ReadWithLineDirective("RayGiSubTextureCoords.hlsl");

    internal static string Source(bool hardware,bool textureMorph=false,bool nativeLights=false,bool subTexture=false)
    {
        string integrator=Integrator;
        if(nativeLights)
        {
            const string anchor="float3 light=normalize(GiLightDirectionDistance.xyz),outgoing=material.Emission.rgb;";
            if(!integrator.Contains(anchor,StringComparison.Ordinal))
                throw new InvalidOperationException("The native-light GI variant cannot locate its secondary shading.");
            integrator=D3D12EmbeddedShaders.InsertAfterAnchorWithLineSync(
                integrator,
                anchor,
                "outgoing+=GiNativeOutgoing(hit.TriangleIndex,hit.Barycentrics,q,normal);",
                "The native-light GI variant cannot locate its secondary shading.");
        }
        string shared=textureMorph?MorphShared():Shared;
        if(subTexture)
        {
            int start=shared.IndexOf("float3 GetAlbedo(",StringComparison.Ordinal);
            const string coordinate="SampleTexture(material.SphereTexture,GiSphereUv(tri,bary),material.DiffuseTexture.w).a";
            if(start<0||!shared.Contains(coordinate,StringComparison.Ordinal))
                throw new InvalidOperationException("The GI SubTexture variant cannot locate its shared visibility function.");
            shared=D3D12EmbeddedShaders.InsertBeforeAnchorWithLineSync(shared,"float3 GetAlbedo(",SubTextureCoordinates);
            shared=shared.Replace(coordinate,"SampleTexture(material.SphereTexture,material.SphereTexture.w==3?GiSubTextureUvAt(triangleIndex,bary):GiSphereUv(tri,bary),material.DiffuseTexture.w).a",StringComparison.Ordinal);
        }
        string trace=hardware
            ?D3D12EmbeddedShaders.PrependLineDirective("RayGiHardwareTrace.hlsl",D3D12HardwareRayGi.TraceSource)
            :D3D12EmbeddedShaders.PrependLineDirective("RayGiSoftwareTrace.hlsl",D3D12SoftwareRayGi.TraceSource);
        return shared+"\n"+trace+"\n"
            +(nativeLights?NativeLightSource+"\n":"")
            +integrator;
    }

    private static string MorphShared()
    {
        int start=Shared.IndexOf("float3 GetAlbedo(",StringComparison.Ordinal);
        if(start<0)throw new InvalidOperationException("The GI factor variant cannot locate its albedo function.");
        int end=Shared.IndexOf("bool AcceptCandidate(",start,StringComparison.Ordinal);
        if(end<0)throw new InvalidOperationException("The GI factor variant cannot locate its visibility function.");
        // Accepted identity, traversal, opacity and integrator source literals stay unchanged.
        return D3D12EmbeddedShaders.ReplaceAnchorWithLineSync(Shared,Shared[start..end],DiffuseTextureMorphAlbedo);
    }
}
