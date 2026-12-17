// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Core;

/// <summary>Result of fitting a Per-Character Shadow Map (PCSM) strictly around one character's world bounds
/// in both XY and Z, with world-space texel snapping to eliminate shadow edge shimmering.</summary>
public sealed record PerCharacterShadowResult(
    Matrix4x4 LightView,
    Matrix4x4 LightProjection,
    Matrix4x4 LightViewProjection,
    Matrix4x4 WorldToLightClip,
    Vector3 WorldBoundsMin,
    Vector3 WorldBoundsMax,
    Vector2 TexelWorldSize,
    float DepthRange,
    int Resolution);

/// <summary>
/// Pure CPU shadow projection math for Modern V2 Per-Character Shadow Maps (PCSM).
/// Unlike <see cref="ModernDirectionalShadowProjection"/>, both XY and Z are tightly fitted to the
/// character's bounds alone (never diluted by large stage casters) and snapped to an origin-anchored
/// world-space texel grid to prevent shadow swimming under character motion.
/// Left-handed D3D [0, 1] depth convention; <c>lightDirection</c> points toward the light.
/// </summary>
public static class PerCharacterShadowProjection
{
    public static PerCharacterShadowResult Fit(
        SceneSnapshot scene,
        IReadOnlyList<int> characterMaterialIndices,
        int shadowResolution = 2048,
        float paddingFraction = 0.05f,
        float receiverBackExtension = 0f)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(characterMaterialIndices);
        if (characterMaterialIndices.Count == 0)
            throw new ArgumentException("At least one character material index is required for PCSM.", nameof(characterMaterialIndices));

        if (!TryComputeMaterialWorldBounds(scene, characterMaterialIndices, out var worldMin, out var worldMax))
            throw new ArgumentException("Selected character materials contain no valid geometry.", nameof(characterMaterialIndices));

        return FitFromWorldBounds(worldMin, worldMax, scene.LightDirection, shadowResolution, paddingFraction, scene.World, receiverBackExtension);
    }

    public static PerCharacterShadowResult FitFromWorldBounds(
        Vector3 worldMin,
        Vector3 worldMax,
        Vector3 lightDirection,
        int shadowResolution = 2048,
        float paddingFraction = 0.05f,
        Matrix4x4? sceneWorld = null,
        float receiverBackExtension = 0f)
    {
        if (!Finite(worldMin) || !Finite(worldMax)
            || worldMin.X > worldMax.X || worldMin.Y > worldMax.Y || worldMin.Z > worldMax.Z)
            throw new ArgumentException("Character world bounds must be finite with min <= max.");
        if (!Finite(lightDirection) || !float.IsFinite(lightDirection.LengthSquared()) || lightDirection.LengthSquared() < 1e-12f)
            throw new ArgumentException("Light direction must be finite and nonzero.", nameof(lightDirection));
        if (shadowResolution is < 64 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(shadowResolution), "Shadow resolution must be between 64 and 4096.");
        if (!float.IsFinite(paddingFraction) || paddingFraction is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(paddingFraction), "Padding fraction must be finite and between 0 and 1.");
        if (!float.IsFinite(receiverBackExtension) || receiverBackExtension < 0f)
            throw new ArgumentOutOfRangeException(nameof(receiverBackExtension), "Receiver back extension must be finite and nonnegative.");

        var lightView = BuildOriginAnchoredLightView(lightDirection);

        Vector3 lightMin = new(float.MaxValue), lightMax = new(float.MinValue);
        for (int corner = 0; corner < 8; corner++)
        {
            var p = new Vector3(
                (corner & 1) == 0 ? worldMin.X : worldMax.X,
                (corner & 2) == 0 ? worldMin.Y : worldMax.Y,
                (corner & 4) == 0 ? worldMin.Z : worldMax.Z);
            var lp = Vector3.Transform(p, lightView);
            lightMin = Vector3.Min(lightMin, lp);
            lightMax = Vector3.Max(lightMax, lp);
        }

        Vector3 rawExtent = lightMax - lightMin;
        float padX = MathF.Max(rawExtent.X * paddingFraction, 0.01f);
        float padY = MathF.Max(rawExtent.Y * paddingFraction, 0.01f);
        float padZ = MathF.Max(rawExtent.Z * paddingFraction, 0.01f);

        // Include a 1-texel safety margin so snapping center by <= 0.5 texels never clips character bounds.
        float snapMarginScale = shadowResolution / (shadowResolution - 2f);
        float halfX = (rawExtent.X * 0.5f + padX) * snapMarginScale;
        float halfY = (rawExtent.Y * 0.5f + padY) * snapMarginScale;

        float texelWorldX = (2f * halfX) / shadowResolution;
        float texelWorldY = (2f * halfY) / shadowResolution;

        float rawCenterX = (lightMin.X + lightMax.X) * 0.5f;
        float rawCenterY = (lightMin.Y + lightMax.Y) * 0.5f;
        float halfParity = (shadowResolution & 1) * 0.5f;

        float snappedCenterX = (MathF.Floor(rawCenterX / texelWorldX - halfParity + 0.5f) + halfParity) * texelWorldX;
        float snappedCenterY = (MathF.Floor(rawCenterY / texelWorldY - halfParity + 0.5f) + halfParity) * texelWorldY;

        float minX = snappedCenterX - halfX;
        float maxX = snappedCenterX + halfX;
        float minY = snappedCenterY - halfY;
        float maxY = snappedCenterY + halfY;
        float minZ = lightMin.Z - padZ;
        float maxZ = lightMax.Z + padZ + receiverBackExtension;

        float rangeX = maxX - minX;
        float rangeY = maxY - minY;
        float rangeZ = maxZ - minZ;

        var lightProjection = new Matrix4x4(
            2f / rangeX, 0f, 0f, 0f,
            0f, 2f / rangeY, 0f, 0f,
            0f, 0f, 1f / rangeZ, 0f,
            -(maxX + minX) / rangeX,
            -(maxY + minY) / rangeY,
            -minZ / rangeZ, 1f);

        var lightViewProjection = lightView * lightProjection;
        var world = sceneWorld ?? Matrix4x4.Identity;
        var worldToLightClip = world * lightViewProjection;

        if (!Finite(lightViewProjection) || !Finite(worldToLightClip) || !Matrix4x4.Invert(lightViewProjection, out _))
            throw new ArgumentException("Character bounds cannot produce an invertible finite shadow projection.");

        return new PerCharacterShadowResult(
            LightView: lightView,
            LightProjection: lightProjection,
            LightViewProjection: lightViewProjection,
            WorldToLightClip: worldToLightClip,
            WorldBoundsMin: worldMin,
            WorldBoundsMax: worldMax,
            TexelWorldSize: new Vector2(texelWorldX, texelWorldY),
            DepthRange: rangeZ,
            Resolution: shadowResolution);
    }

    /// <summary>Computes tight world-space AABB strictly for the listed material indices,
    /// supporting deferred GPU-skinned ranges without triggering CPU vertex materialization.</summary>
    public static bool TryComputeMaterialWorldBounds(
        SceneSnapshot scene,
        IReadOnlyList<int> materialIndices,
        out Vector3 worldMin,
        out Vector3 worldMax)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(materialIndices);

        worldMin = new Vector3(float.MaxValue);
        worldMax = new Vector3(float.MinValue);
        if (scene.IsEmpty || materialIndices.Count == 0)
            return false;

        var selected = new HashSet<int>();
        foreach (int index in materialIndices)
        {
            if (index >= 0 && index < scene.Materials.Count)
                selected.Add(index);
        }
        if (selected.Count == 0)
            return false;

        bool anyVertex = false;
        if (!scene.HasDeferredDeformation)
        {
            foreach (int matIndex in selected)
            {
                var material = scene.Materials[matIndex];
                int end = material.StartIndex + material.IndexCount;
                for (int i = material.StartIndex; i < end; i++)
                {
                    var position = Vector3.Transform(scene.Vertices[(int)scene.Indices[i]].Position, scene.World);
                    worldMin = Vector3.Min(worldMin, position);
                    worldMax = Vector3.Max(worldMax, position);
                    anyVertex = true;
                }
            }
        }
        else
        {
            var ranges = scene.DeformationRanges;
            var hitRanges = new HashSet<int>();
            var staticView = scene.StaticVertexView;
            foreach (int matIndex in selected)
            {
                var material = scene.Materials[matIndex];
                int end = material.StartIndex + material.IndexCount;
                for (int i = material.StartIndex; i < end; i++)
                {
                    int vertex = (int)scene.Indices[i];
                    int rangeIdx = ModernDirectionalShadowProjection.FindDeformationRange(ranges, vertex);
                    if (rangeIdx >= 0)
                    {
                        hitRanges.Add(rangeIdx);
                    }
                    else
                    {
                        var position = Vector3.Transform(staticView.GetVertex(vertex).Position, scene.World);
                        worldMin = Vector3.Min(worldMin, position);
                        worldMax = Vector3.Max(worldMax, position);
                        anyVertex = true;
                    }
                }
            }
            foreach (int rangeIdx in hitRanges)
            {
                ModernDirectionalShadowProjection.AccumulateDeformationBounds(ranges[rangeIdx], scene.World, ref worldMin, ref worldMax);
                anyVertex = true;
            }
        }

        return anyVertex;
    }

    public static Matrix4x4 BuildOriginAnchoredLightView(Vector3 lightDirection)
    {
        Vector3 towardLight = Vector3.Normalize(lightDirection);
        Vector3 z = -towardLight;
        Vector3 up = MathF.Abs(z.Y) < 0.99f ? Vector3.UnitY : Vector3.UnitZ;
        Vector3 x = Vector3.Normalize(Vector3.Cross(up, z));
        Vector3 y = Vector3.Cross(z, x);
        return new Matrix4x4(
            x.X, y.X, z.X, 0f,
            x.Y, y.Y, z.Y, 0f,
            x.Z, y.Z, z.Z, 0f,
            0f, 0f, 0f, 1f);
    }

    public static bool Finite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    public static bool Finite(Matrix4x4 value) =>
        float.IsFinite(value.M11) && float.IsFinite(value.M12) && float.IsFinite(value.M13) && float.IsFinite(value.M14) &&
        float.IsFinite(value.M21) && float.IsFinite(value.M22) && float.IsFinite(value.M23) && float.IsFinite(value.M24) &&
        float.IsFinite(value.M31) && float.IsFinite(value.M32) && float.IsFinite(value.M33) && float.IsFinite(value.M34) &&
        float.IsFinite(value.M41) && float.IsFinite(value.M42) && float.IsFinite(value.M43) && float.IsFinite(value.M44);
}
