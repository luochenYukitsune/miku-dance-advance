// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Yukiori.Core;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Yukiori.Rendering.D3D12;

/// <summary>Executed direct-light work, with the recorded secondary-GI participation reported separately.
/// ShadowDrawCalls are recorded draws. Every eligible caster draw of every face (ShadowCasterDraws) is either
/// recorded, rejected by the face frustum, or covered by a face whose identical previous result was reused.</summary>
public sealed record D3D12NativeLightStatistics(int EnabledLights, int ShadowFaces, int ShadowDrawCalls,
    int ShadowTileSize, bool NativeLightsContributeToGi = false)
{
    public int ShadowCasterDraws { get; init; }
    public int ShadowCulledDraws { get; init; }
    public int ShadowReusedFaces { get; init; }
    public int ShadowReusedDraws { get; init; }
}

internal static class NativeLightShadowProjection
{
    internal static Vector3 Direction(NativeSceneLight light) => Vector3.Normalize(Vector3.Transform(-Vector3.UnitZ, light.Rotation));

    /// <summary>World-position to light clip; model World must be applied exactly once by the vertex shader.</summary>
    internal static Matrix4x4[] Create(SceneSnapshot scene, NativeSceneLight light)
    {
        if (light.Kind == SceneLightKind.Area)
            return Enumerable.Range(0, NativeAreaLight.Samples).SelectMany(sample => Create(scene,
                light with { Kind = SceneLightKind.Point, Position = NativeAreaLight.SamplePosition(light, sample) })).ToArray();
        if (light.Kind == SceneLightKind.Directional)
        {
            var (center, radius) = directionalBounds.GetValue(scene, ComputeDirectionalBounds);
            var direction = Direction(light);
            var view = Matrix4x4.CreateLookAt(center - direction * (radius + 1), center, Up(direction));
            return RequireFinite([view * Matrix4x4.CreateOrthographic(2 * radius, 2 * radius, .01f, 2 * radius + 2)]);
        }
        float near = MathF.Max(light.Range * .001f, float.Epsilon);
        if (light.Kind == SceneLightKind.Spot)
        {
            var direction = Direction(light);
            float angle = MathF.Min(2 * light.OuterConeRadians, MathF.PI - .001f);
            return RequireFinite([Matrix4x4.CreateLookAt(light.Position, light.Position + direction, Up(direction)) *
                Matrix4x4.CreatePerspectiveFieldOfView(angle, 1, near, light.Range)]);
        }
        Vector3[] directions = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 2, 1, near, light.Range);
        return RequireFinite(directions.Select(direction => Matrix4x4.CreateLookAt(light.Position, light.Position + direction, Up(direction)) * projection).ToArray());
    }

    // Geometry and its world transform are immutable for the lifetime of a snapshot.
    private sealed record DirectionalBounds(Vector3 Center, float Radius);
    private static readonly ConditionalWeakTable<SceneSnapshot, DirectionalBounds> directionalBounds = new();

    private static DirectionalBounds ComputeDirectionalBounds(SceneSnapshot scene)
    {
        if (scene.Indices.IsEmpty) return new(Vector3.Zero, .1f);
        Vector3 minimum = new(float.MaxValue), maximum = new(float.MinValue);
        if (!scene.HasDeferredDeformation)
        {
            foreach (uint index in scene.Indices)
            {
                var p = Vector3.Transform(scene.GetVertex((int)index).Position, scene.World);
                minimum = Vector3.Min(minimum, p); maximum = Vector3.Max(maximum, p);
            }
        }
        else
        {
            ModernDirectionalShadowProjection.ComputeDeferredWorldBounds(scene, ref minimum, ref maximum);
        }
        Vector3 center = minimum * .5f + maximum * .5f;
        float radius = MathF.Max((maximum - minimum).Length() * .53f, .1f);
        if (!float.IsFinite(radius)) throw new ArgumentException("Scene bounds exceed the native shadow projection range.", nameof(scene));
        return new(center, radius);
    }

    private static Matrix4x4[] RequireFinite(Matrix4x4[] matrices)
    {
        // Finite positions can still lose a unit look-direction at large magnitudes;
        // LookAt then normalizes zero and produces NaNs. Never upload those matrices.
        foreach (var matrix in matrices)
            if (!float.IsFinite(matrix.M11) || !float.IsFinite(matrix.M12) || !float.IsFinite(matrix.M13) || !float.IsFinite(matrix.M14)
                || !float.IsFinite(matrix.M21) || !float.IsFinite(matrix.M22) || !float.IsFinite(matrix.M23) || !float.IsFinite(matrix.M24)
                || !float.IsFinite(matrix.M31) || !float.IsFinite(matrix.M32) || !float.IsFinite(matrix.M33) || !float.IsFinite(matrix.M34)
                || !float.IsFinite(matrix.M41) || !float.IsFinite(matrix.M42) || !float.IsFinite(matrix.M43) || !float.IsFinite(matrix.M44))
                throw new ArgumentException("Native light shadow projection exceeds the supported finite coordinate range.");
        return matrices;
    }

    private static Vector3 Up(Vector3 direction) => MathF.Abs(direction.Y) < .99f ? Vector3.UnitY : Vector3.UnitZ;
}
