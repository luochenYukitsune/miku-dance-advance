// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using Yukiori.Core;
using Vortice.Direct3D12;

namespace Yukiori.Rendering.D3D12;

internal static class CharacterOutlineRasterization
{
    // Positive raster depth units place the extruded hull behind coplanar cloth in standard-Z,
    // and negated in Reverse-Z.
    internal const int DepthBias = 16;

    internal static RasterizerDescription Biased(RasterizerDescription raster)
    {
        raster.DepthBias = DepthBias;
        raster.SlopeScaledDepthBias = 0;
        return raster;
    }
}

internal readonly record struct MaterialSurfaceClassification(bool IsTranslucent, bool IsAlphaTest);

/// <summary>Pure helper queries and material/morph math shared across Modern V2, RayGI, and PathTracing.</summary>
internal static class OriginalStyleHelpers
{
    private sealed record TextureAlphaInfo(bool HasAnyTransparency, bool HasPartialAlpha);
    private static readonly ConditionalWeakTable<SceneTexture, TextureAlphaInfo> TextureAlphaCache = new();
    private static readonly ConditionalWeakTable<SceneVertexColors,
        ConditionalWeakTable<object, ConcurrentDictionary<(int Start, int End), bool>>> VertexColorAlphaCache = new();

    internal static bool HasNativeLights(OriginalFrameScene frame) => frame.Lighting is { } lighting &&
        (lighting.Settings.EnvironmentStrength > 0 || lighting.EffectiveLights.Any(l => l.Enabled && l.Intensity > 0 && l.Color != Vector3.Zero));

    internal static bool HasPrimaryLight(OriginalStyleProfile profile) => profile.LightAmbient != Vector3.Zero;

    internal static bool HasSubTexture(OriginalFrameScene frame)
        => frame.Surface.Materials.Any(m => m.SphereMode == OriginalSphereMode.SubTexture);

    internal static void ValidateSubTexture(OriginalFrameScene? frame, RayGiOptions? gi, D3D12TemporalUpscalingOptions? temporal)
    {
        if (frame is null || !HasSubTexture(frame)) return;
        if (frame.Surface.Snapshot.AdditionalUvs is null)
            throw new ArgumentException("SubTexture requires an explicit UV1 stream.");
    }

    internal static Vector3 ResolveTextureMorphToon(OriginalStyleMaterialBinding binding)
    {
        var factor = binding.TextureFactors.Toon;
        if (factor.IsIdentity) return binding.ToonShadowColor;
        var color = binding.ToonShadowColor;
        return new(
            Add(Multiply(color.X, factor.Multiply.X), factor.Add.X),
            Add(Multiply(color.Y, factor.Multiply.Y), factor.Add.Y),
            Add(Multiply(color.Z, factor.Multiply.Z), factor.Add.Z));
    }

    [MethodImpl(MethodImplOptions.NoInlining)] private static float Multiply(float a, float b) => a * b;
    [MethodImpl(MethodImplOptions.NoInlining)] private static float Add(float a, float b) => a + b;

    internal static float SurfaceMode(OriginalStyleMaterialBinding binding)
        => binding.SphereMode == OriginalSphereMode.SubTexture && binding.SubTextureAdditive ? 4f : (float)binding.SphereMode;

    internal static Vector4 SurfaceToon(OriginalStyleMaterialBinding binding, bool useSceneLighting = false)
        => new(useSceneLighting ? Vector3.Zero : ResolveTextureMorphToon(binding),
            binding.SphereMode == OriginalSphereMode.SubTexture
                ? binding.TextureFactors.Toon.Multiply.W + binding.TextureFactors.Toon.Add.W
                : 1f);

    private static TextureAlphaInfo ClassifyTextureAlpha(SceneTexture texture)
        => TextureAlphaCache.GetValue(texture, static t =>
        {
            bool anyTransparent = false;
            bool partialAlpha = false;
            var rgba = t.Rgba;
            for (int i = 3; i < rgba.Length; i += 4)
            {
                byte a = rgba[i];
                if (a != 255)
                {
                    anyTransparent = true;
                    if (a != 0)
                    {
                        partialAlpha = true;
                        break;
                    }
                }
            }
            return new(anyTransparent, partialAlpha);
        });

    private static bool HasTranslucentVertexColor(SceneSnapshot scene, SceneMaterial material)
    {
        if (!material.UseVertexColor || scene.VertexColors is not { } vertexColors || material.IndexCount <= 0)
            return false;

        var colors = vertexColors.Vertices;
        var indices = scene.Indices;
        int start = Math.Max(material.StartIndex, 0);
        int end = Math.Min(start + material.IndexCount, indices.Length);
        if (start >= end)
            return false;

        var cache = VertexColorAlphaCache.GetOrCreateValue(vertexColors).GetOrCreateValue(scene.IndexStorageIdentity);
        if (cache.TryGetValue((start, end), out bool cached))
            return cached;

        bool hasPartialAlpha = false;
        for (int i = start; i < end; i++)
        {
            uint vIdx = indices[i];
            if (vIdx < (uint)colors.Length)
            {
                float a = colors[(int)vIdx].W;
                if (!float.IsFinite(a) || a < 0.999f)
                {
                    hasPartialAlpha = true;
                    break;
                }
            }
        }
        cache[(start, end)] = hasPartialAlpha;
        return hasPartialAlpha;
    }

    internal static MaterialSurfaceClassification ClassifyMaterialSurface(
        OriginalFrameScene frame,
        int index,
        MaterialSemanticRole? semanticRole = null)
    {
        var scene = frame.Surface.Snapshot;
        var material = scene.Materials[index];
        var binding = frame.Surface.Materials[index];

        bool hasDiffuseTex = material.DiffuseTexture >= 0 && material.DiffuseTexture < scene.Textures.Count;
        TextureAlphaInfo? diffuseInfo = hasDiffuseTex ? ClassifyTextureAlpha(scene.Textures[material.DiffuseTexture]) : null;

        bool hasSubTextureStream = binding.SphereMode == OriginalSphereMode.SubTexture
            && binding.SphereTexture >= 0
            && binding.SphereTexture < scene.Textures.Count
            && scene.AdditionalUvs is not null;
        bool isSubTexMultiply = hasSubTextureStream && !(binding.SubTextureAdditive && hasDiffuseTex);
        TextureAlphaInfo? subTexInfo = isSubTexMultiply ? ClassifyTextureAlpha(scene.Textures[binding.SphereTexture]) : null;

        bool hasPartialVertexColorAlpha = HasTranslucentVertexColor(scene, material);

        float toonAlpha = hasSubTextureStream && hasDiffuseTex
            ? binding.TextureFactors.Toon.Multiply.W + binding.TextureFactors.Toon.Add.W
            : 1f;
        bool hasSubTexToonAlpha = hasSubTextureStream
            && hasDiffuseTex
            && (!float.IsFinite(toonAlpha) || toonAlpha < 0.999f);

        bool hasAlphaTestSource = hasDiffuseTex || isSubTexMultiply || hasPartialVertexColorAlpha || hasSubTexToonAlpha;
        bool hasCutoutThreshold = hasAlphaTestSource && material.AlphaCutoff > 0.01f;

        var sampling = frame.Surface.Profile.TextureSampling;
        bool isLinearSampling = sampling is OriginalTextureSampling.LinearClamp or OriginalTextureSampling.LinearWrap;

        bool hasPartialAlpha =
            (diffuseInfo is not null && (diffuseInfo.HasPartialAlpha || (diffuseInfo.HasAnyTransparency && isLinearSampling)))
            || hasPartialVertexColorAlpha
            || (subTexInfo is not null && (subTexInfo.HasPartialAlpha || (subTexInfo.HasAnyTransparency && isLinearSampling)))
            || hasSubTexToonAlpha;

        bool isTranslucent = !float.IsFinite(material.Diffuse.W)
            || material.Diffuse.W < 0.999f
            || (!hasCutoutThreshold && (semanticRole == MaterialSemanticRole.Translucent || hasPartialAlpha));
        bool isAlphaTest = !isTranslucent && hasCutoutThreshold;
        return new(isTranslucent, isAlphaTest);
    }

    internal static bool IsTranslucentMaterial(OriginalFrameScene frame, int index)
        => ClassifyMaterialSurface(frame, index).IsTranslucent;

    internal static int[]? ComputePluginTextureTableSlots(
        D3D12SurfaceStyleMap? surfaceStyles,
        int pluginBaseSlot,
        out int totalPluginDescriptors)
    {
        if (surfaceStyles is null || !surfaceStyles.HasAnyPluginSpace2)
        {
            totalPluginDescriptors = 0;
            return null;
        }
        int dummySlot = pluginBaseSlot;
        int nextSlot = checked(pluginBaseSlot + D3D12PluginResourceLimits.MaxTextureSlots);
        var slots = new int[surfaceStyles.Count];
        for (int i = 0; i < surfaceStyles.Count; i++)
        {
            if (surfaceStyles.GetPluginDraw(i)?.TextureBindings is { Count: > 0 })
            {
                slots[i] = nextSlot;
                nextSlot = checked(nextSlot + D3D12PluginResourceLimits.MaxTextureSlots);
            }
            else
            {
                slots[i] = dummySlot;
            }
        }
        totalPluginDescriptors = nextSlot - pluginBaseSlot;
        return slots;
    }
}
