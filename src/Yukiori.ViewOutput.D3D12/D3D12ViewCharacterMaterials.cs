// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections;
using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;

namespace Yukiori.ViewOutput.D3D12;

/// <summary>
/// Explicit per-material character rendering overrides for one scene instance.
/// <see cref="LocalMaterialIndex"/> is local to the instance's source material table, not the composed frame.
/// </summary>
public sealed record D3D12ViewCharacterMaterial(
    Guid ObjectId,
    int LocalMaterialIndex,
    D3D12CharacterMaterialRole Role = D3D12CharacterMaterialRole.Body,
    bool ExplicitRole = true,
    float FaceNormalShadeStrength = 0.35f,
    float FaceGeometricShadowStrength = 1f,
    float EyeGeometricShadowStrength = 0.2f,
    CharacterToonResponse? ToonResponse = null,
    D3D12PmxMaterialTreatment? PmxTreatment = null,
    D3D12StylizedShading? StylizedShading = null,
    bool PreserveDirectLightPalette = false,
    Vector3? EmissionColor = null)
{
    public ViewCharacterMaterialRole ViewRole => (ViewCharacterMaterialRole)(int)Role;
    public ViewPmxMaterialTreatment? ViewPmxTreatment => PmxTreatment is { } t
        ? new(t.Saturation, t.TransitionWidthScale, t.ValueContrast, t.ShadeGamma, t.HairHighlightStrength, t.HairHighlightWidth)
        : null;

    public static D3D12ViewCharacterMaterial Create(
        Guid objectId,
        int localMaterialIndex,
        ViewCharacterMaterialRole role = ViewCharacterMaterialRole.Body,
        bool explicitRole = true,
        float faceNormalShadeStrength = 0.35f,
        float faceGeometricShadowStrength = 1f,
        float eyeGeometricShadowStrength = 0.2f,
        CharacterToonResponse? toonResponse = null,
        ViewPmxMaterialTreatment? pmxTreatment = null,
        ViewStylizedShading? stylizedShading = null,
        bool preserveDirectLightPalette = false,
        Vector3? emissionColor = null)
    {
        D3D12PmxMaterialTreatment? d3dTreatment = pmxTreatment is { } t
            ? new(t.Saturation, t.TransitionWidthScale, t.ValueContrast, t.ShadeGamma, t.HairHighlightStrength, t.HairHighlightWidth)
            : null;
        D3D12StylizedShading? d3dShading = stylizedShading is { } s
            ? new(s.ShadowStrength, s.ShadowValue, s.ShadowHue, s.ShadowTint, s.FaceFlatten,
                s.WarmColor, s.WarmStrength, s.RimEdge, s.RimStrength,
                s.Saturation, s.Contrast, s.Brightness,
                s.OutlineValue, s.OutlineSaturation, s.CastShadowStrength, s.FaceLightStrength, s.FaceLightDirection)
            : null;
        return new(
            objectId,
            localMaterialIndex,
            (D3D12CharacterMaterialRole)(int)role,
            explicitRole,
            faceNormalShadeStrength,
            faceGeometricShadowStrength,
            eyeGeometricShadowStrength,
            toonResponse,
            d3dTreatment,
            d3dShading,
            preserveDirectLightPalette,
            emissionColor);
    }

    public void Validate()
    {
        if (ObjectId == Guid.Empty || LocalMaterialIndex < 0)
            throw new ArgumentException("Character material overrides require a nonempty object identity and nonnegative local material index.");
        if (!Enum.IsDefined(Role))
            throw new ArgumentOutOfRangeException(nameof(Role), "Unknown character material role.");
        if (!float.IsFinite(FaceNormalShadeStrength) || FaceNormalShadeStrength is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(FaceNormalShadeStrength), "Face normal shade strength must be finite and between zero and one.");
        if (!float.IsFinite(FaceGeometricShadowStrength) || FaceGeometricShadowStrength is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(FaceGeometricShadowStrength), "Face geometric shadow strength must be finite and between zero and one.");
        if (!float.IsFinite(EyeGeometricShadowStrength) || EyeGeometricShadowStrength is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(EyeGeometricShadowStrength), "Eye geometric shadow strength must be finite and between zero and one.");
        if (ToonResponse is not null)
            CharacterToonMath.Validate(ToonResponse);
        PmxTreatment?.Validate();
        if (ExplicitRole)
        {
            if (PmxTreatment is { HairHighlightStrength: > 0f } && Role != D3D12CharacterMaterialRole.Hair)
                throw new ArgumentException("Generic hair highlights require an explicit Hair material role.", nameof(PmxTreatment));
            if (PmxTreatment is not null && Role is not (D3D12CharacterMaterialRole.Body or D3D12CharacterMaterialRole.Hair))
                throw new ArgumentException("Ordinary-PMX material treatment requires explicitly selected Body or Hair.", nameof(PmxTreatment));
        }
        StylizedShading?.Validate();
        if (EmissionColor is { } ec
            && (!float.IsFinite(ec.X) || !float.IsFinite(ec.Y) || !float.IsFinite(ec.Z)
                || ec.X < 0f || ec.Y < 0f || ec.Z < 0f))
            throw new ArgumentOutOfRangeException(nameof(EmissionColor), "Emission color must have finite non-negative components.");
    }
}

internal static class D3D12ViewCharacterMaterials
{
    /// <summary>Snapshots host input before a device is created; already detached adapter input is reused.</summary>
    public static IReadOnlyList<D3D12ViewCharacterMaterial> Detach(
        IEnumerable<D3D12ViewCharacterMaterial>? materials)
    {
        if (materials is DetachedMaterials detached)
            return detached;

        var values = materials?.ToArray() ?? [];
        var keys = new HashSet<(Guid, int)>();
        foreach (var material in values)
        {
            if (material is null)
                throw new ArgumentException("Character material overrides cannot contain null.", nameof(materials));
            material.Validate();
            if (!keys.Add((material.ObjectId, material.LocalMaterialIndex)))
                throw new ArgumentException("Character material overrides must be unique for each object identity and local material index.", nameof(materials));
        }
        return new DetachedMaterials(values);
    }

    public static void ValidateObjects(
        IReadOnlyList<SceneRenderingStyleBinding> objects,
        IReadOnlyList<D3D12ViewCharacterMaterial> materials,
        List<string>? diagnostics = null)
    {
        if (materials.Count == 0)
            return;

        var byObject = objects.ToDictionary(instance => instance.ObjectId);
        foreach (var material in materials)
        {
            if (!byObject.TryGetValue(material.ObjectId, out var instance))
                throw new ArgumentException($"Character material override refers to unknown object '{material.ObjectId:D}'.", nameof(materials));
            if (instance.Role != ModelRole.Character)
                throw new ArgumentException($"Object '{material.ObjectId:D}' is {instance.Role}; character material overrides require an explicit Character role.", nameof(materials));
            if (!instance.Visible)
            {
                diagnostics?.Add($"Hidden object '{material.ObjectId:D}' retains local material {material.LocalMaterialIndex} ({material.Role}) without consuming a frame material; its upper bound is checked when the object is visible.");
                continue;
            }
            if (material.LocalMaterialIndex >= instance.MaterialCount)
                throw new ArgumentException($"Local material {material.LocalMaterialIndex} is outside visible object '{material.ObjectId:D}' with {instance.MaterialCount} materials.", nameof(materials));
        }
    }

    private sealed class DetachedMaterials(D3D12ViewCharacterMaterial[] values)
        : IReadOnlyList<D3D12ViewCharacterMaterial>
    {
        public int Count => values.Length;
        public D3D12ViewCharacterMaterial this[int index] => values[index];
        public IEnumerator<D3D12ViewCharacterMaterial> GetEnumerator()
            => ((IEnumerable<D3D12ViewCharacterMaterial>)values).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
