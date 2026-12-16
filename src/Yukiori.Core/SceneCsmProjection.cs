// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Core;

/// <summary>One cascade of a decoupled scene Cascaded Shadow Map (CSM) with world-space texel snapping.</summary>
public sealed record SceneCsmCascade(
    int Index,
    float SplitNear,
    float SplitFar,
    Matrix4x4 LightView,
    Matrix4x4 LightProjection,
    Matrix4x4 LightViewProjection,
    Matrix4x4 WorldToLightClip,
    float TexelWorldSize,
    float DepthRange,
    Vector3 BoundingSphereCenter,
    float BoundingSphereRadius);

/// <summary>Complete 2- or 3-cascade scene CSM projection fitted to the view frustum.</summary>
public sealed record SceneCsmResult(
    IReadOnlyList<SceneCsmCascade> Cascades,
    int Resolution,
    float MaxDistance,
    float SplitLambda);

/// <summary>
/// Pure CPU Cascaded Shadow Map (CSM) projection math for Modern V2 stage/environment shadows.
/// Supports 2 or 3 cascades using the Practical Split Scheme (logarithmic + uniform blend),
/// rotation-invariant minimal frustum-slice bounding spheres, and origin-anchored world-space Texel Snapping.
/// Left-handed D3D [0, 1] depth convention; <c>lightDirection</c> points toward the light.
/// </summary>
public static class SceneCsmProjection
{
    public static float[] ComputeSplitDistances(
        float cameraNear,
        float cameraFar,
        int cascadeCount = 3,
        float maxDistance = 120f,
        float splitLambda = 0.65f)
    {
        if (!float.IsFinite(cameraNear) || cameraNear <= 0f)
            throw new ArgumentOutOfRangeException(nameof(cameraNear), "Camera near plane must be finite and positive.");
        if (!float.IsFinite(cameraFar) || cameraFar <= cameraNear)
            throw new ArgumentOutOfRangeException(nameof(cameraFar), "Camera far plane must be finite and greater than near.");
        if (cascadeCount is < 2 or > 3)
            throw new ArgumentOutOfRangeException(nameof(cascadeCount), "Cascade count must be 2 or 3.");
        if (!float.IsFinite(maxDistance) || maxDistance <= cameraNear)
            throw new ArgumentOutOfRangeException(nameof(maxDistance), "Max shadow distance must be finite and greater than cameraNear.");
        if (!float.IsFinite(splitLambda) || splitLambda is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(splitLambda), "Split lambda must be finite and between 0 and 1.");

        float effectiveFar = MathF.Min(cameraFar, maxDistance);
        var splits = new float[cascadeCount + 1];
        splits[0] = cameraNear;
        splits[cascadeCount] = effectiveFar;

        float ratio = effectiveFar / cameraNear;
        float range = effectiveFar - cameraNear;
        for (int i = 1; i < cascadeCount; i++)
        {
            float p = (float)i / cascadeCount;
            float logSplit = cameraNear * MathF.Pow(ratio, p);
            float uniformSplit = cameraNear + range * p;
            splits[i] = splitLambda * logSplit + (1f - splitLambda) * uniformSplit;
        }

        return splits;
    }

    public static SceneCsmResult Fit(
        SceneSnapshot scene,
        int viewportWidth,
        int viewportHeight,
        int cascadeCount = 3,
        int shadowResolution = 2048,
        float maxDistance = 120f,
        float splitLambda = 0.65f,
        SceneCamera? cameraOverride = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var camera = cameraOverride ?? scene.Camera;
        Vector3? casterMin = null, casterMax = null;
        if (!scene.IsEmpty)
        {
            var (min, max) = ModernDirectionalShadowProjection.ComputeFullSceneWorldBounds(scene);
            if (PerCharacterShadowProjection.Finite(min) && PerCharacterShadowProjection.Finite(max)
                && min.X <= max.X && min.Y <= max.Y && min.Z <= max.Z)
            {
                casterMin = min;
                casterMax = max;
            }
        }
        return Fit(camera, viewportWidth, viewportHeight, scene.LightDirection, cascadeCount, shadowResolution,
            maxDistance, splitLambda, casterMin, casterMax, scene.World);
    }

    public static SceneCsmResult Fit(
        SceneCamera camera,
        int viewportWidth,
        int viewportHeight,
        Vector3 lightDirection,
        int cascadeCount = 3,
        int shadowResolution = 2048,
        float maxDistance = 120f,
        float splitLambda = 0.65f,
        Vector3? sceneCasterBoundsMin = null,
        Vector3? sceneCasterBoundsMax = null,
        Matrix4x4? sceneWorld = null)
    {
        ArgumentNullException.ThrowIfNull(camera);
        camera.Validate();
        if (viewportWidth <= 0 || viewportHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(viewportWidth), "Viewport dimensions must be positive.");
        if (!PerCharacterShadowProjection.Finite(lightDirection) || !float.IsFinite(lightDirection.LengthSquared()) || lightDirection.LengthSquared() < 1e-12f)
            throw new ArgumentException("Light direction must be finite and nonzero.", nameof(lightDirection));
        if (cascadeCount is < 2 or > 3)
            throw new ArgumentOutOfRangeException(nameof(cascadeCount), "Cascade count must be 2 or 3.");
        if (shadowResolution is < 64 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(shadowResolution), "Shadow resolution must be between 64 and 4096.");
        if ((sceneCasterBoundsMin is null) != (sceneCasterBoundsMax is null))
            throw new ArgumentException("Caster bounds min and max must either both be specified or both be null.");
        if (sceneCasterBoundsMin is { } cMinCheck && sceneCasterBoundsMax is { } cMaxCheck)
        {
            if (!PerCharacterShadowProjection.Finite(cMinCheck) || !PerCharacterShadowProjection.Finite(cMaxCheck)
                || cMinCheck.X > cMaxCheck.X || cMinCheck.Y > cMaxCheck.Y || cMinCheck.Z > cMaxCheck.Z)
                throw new ArgumentException("Caster bounds must be finite with min <= max.");
        }

        float effectiveMaxDist = MathF.Max(maxDistance, camera.Near + 0.01f);
        float[] splits = ComputeSplitDistances(camera.Near, camera.Far, cascadeCount, effectiveMaxDist, splitLambda);
        float aspect = (float)viewportWidth / viewportHeight;
        Vector3 forward = Vector3.Normalize(camera.Target - camera.Eye);

        var lightView = PerCharacterShadowProjection.BuildOriginAnchoredLightView(lightDirection);
        var world = sceneWorld ?? Matrix4x4.Identity;

        float casterMinZ = float.PositiveInfinity;
        bool hasCasters = false;
        if (sceneCasterBoundsMin is { } cMin && sceneCasterBoundsMax is { } cMax)
        {
            for (int corner = 0; corner < 8; corner++)
            {
                var p = new Vector3(
                    (corner & 1) == 0 ? cMin.X : cMax.X,
                    (corner & 2) == 0 ? cMin.Y : cMax.Y,
                    (corner & 4) == 0 ? cMin.Z : cMax.Z);
                float lz = Vector3.Transform(p, lightView).Z;
                casterMinZ = MathF.Min(casterMinZ, lz);
            }
            hasCasters = true;
        }

        float snapMarginScale = shadowResolution / (shadowResolution - 2f);
        float halfParity = (shadowResolution & 1) * 0.5f;
        var cascades = new SceneCsmCascade[cascadeCount];

        for (int i = 0; i < cascadeCount; i++)
        {
            float splitNear = splits[i];
            float splitFar = splits[i + 1];
            float sliceLen = splitFar - splitNear;

            Vector3 sphereCenter;
            float sphereRadius;
            if (camera.VerticalFovDegrees is { } fovDeg)
            {
                float tanHalfFov = MathF.Tan(fovDeg * MathF.PI / 360f);
                float nearHalfH = splitNear * tanHalfFov;
                float nearHalfW = nearHalfH * aspect;
                float farHalfH = splitFar * tanHalfFov;
                float farHalfW = farHalfH * aspect;
                float rnSq = nearHalfW * nearHalfW + nearHalfH * nearHalfH;
                float rfSq = farHalfW * farHalfW + farHalfH * farHalfH;

                float centerOffset = Math.Clamp(0.5f * sliceLen + (rfSq - rnSq) / (2f * sliceLen), 0f, sliceLen);
                sphereCenter = camera.Eye + forward * (splitNear + centerOffset);
                float dNearSq = centerOffset * centerOffset + rnSq;
                float dFarSq = (sliceLen - centerOffset) * (sliceLen - centerOffset) + rfSq;
                sphereRadius = MathF.Sqrt(MathF.Max(dNearSq, dFarSq));
            }
            else
            {
                float halfH = camera.OrthographicHeight * 0.5f;
                float halfW = halfH * aspect;
                sphereCenter = camera.Eye + forward * (splitNear + sliceLen * 0.5f);
                sphereRadius = MathF.Sqrt(halfW * halfW + halfH * halfH + sliceLen * sliceLen * 0.25f);
            }

            float halfExtent = MathF.Max(sphereRadius, 0.01f) * snapMarginScale;
            float texelWorldSize = (2f * halfExtent) / shadowResolution;

            Vector3 lightCenter = Vector3.Transform(sphereCenter, lightView);
            float snappedX = (MathF.Floor(lightCenter.X / texelWorldSize - halfParity + 0.5f) + halfParity) * texelWorldSize;
            float snappedY = (MathF.Floor(lightCenter.Y / texelWorldSize - halfParity + 0.5f) + halfParity) * texelWorldSize;

            float minX = snappedX - halfExtent;
            float maxX = snappedX + halfExtent;
            float minY = snappedY - halfExtent;
            float maxY = snappedY + halfExtent;

            float minZ = lightCenter.Z - sphereRadius;
            float maxZ = lightCenter.Z + sphereRadius;
            if (hasCasters)
            {
                minZ = MathF.Min(minZ, casterMinZ);
            }
            else
            {
                minZ -= MathF.Max(sphereRadius * 2f, 50f);
            }
            float zPad = MathF.Max((maxZ - minZ) * 0.01f, 0.05f);
            minZ -= zPad;
            maxZ += zPad;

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
            var worldToLightClip = world * lightViewProjection;

            if (!PerCharacterShadowProjection.Finite(lightViewProjection)
                || !PerCharacterShadowProjection.Finite(worldToLightClip)
                || !Matrix4x4.Invert(lightViewProjection, out _))
            {
                throw new ArgumentException($"CSM cascade {i} cannot produce an invertible finite shadow projection.");
            }

            cascades[i] = new SceneCsmCascade(
                Index: i,
                SplitNear: splitNear,
                SplitFar: splitFar,
                LightView: lightView,
                LightProjection: lightProjection,
                LightViewProjection: lightViewProjection,
                WorldToLightClip: worldToLightClip,
                TexelWorldSize: texelWorldSize,
                DepthRange: rangeZ,
                BoundingSphereCenter: sphereCenter,
                BoundingSphereRadius: sphereRadius);
        }

        return new SceneCsmResult(
            Cascades: Array.AsReadOnly(cascades),
            Resolution: shadowResolution,
            MaxDistance: splits[cascadeCount],
            SplitLambda: splitLambda);
    }
}
