// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;

namespace Yukiori.ViewOutput.D3D12;

/// <summary>
/// Detached source-local inputs for the D3D12 View renderers. No device, evaluated skeleton,
/// or composed-frame texture ordinal is created while restoring a model mapping.
/// </summary>
public sealed class D3D12ResolvedMaterialBindingProfile
{
    public IReadOnlyList<D3D12ViewCharacterMaterial> CharacterMaterials { get; }
    public IReadOnlyList<D3D12ViewPluginMaterialBinding> PluginBindings { get; }
    public IReadOnlyList<D3D12ViewOutlineWidthBinding> OutlineWidths { get; }
    public IReadOnlyList<ViewMaterialEmissionOverride> MaterialEmissions { get; }

    internal D3D12ResolvedMaterialBindingProfile(
        IEnumerable<D3D12ViewCharacterMaterial> materials,
        IEnumerable<D3D12ViewPluginMaterialBinding> pluginBindings,
        IEnumerable<D3D12ViewOutlineWidthBinding> outlineWidths,
        IEnumerable<ViewMaterialEmissionOverride>? materialEmissions = null)
    {
        CharacterMaterials = D3D12ViewCharacterMaterials.Detach(materials);
        PluginBindings = D3D12ViewPluginMaterialBindings.Detach(pluginBindings);
        OutlineWidths = Array.AsReadOnly(outlineWidths.ToArray());
        MaterialEmissions = materialEmissions is null
            ? Array.Empty<ViewMaterialEmissionOverride>()
            : Array.AsReadOnly(materialEmissions.ToArray());
    }

    public OriginalFrameScene ApplyMaterialEmissions(OriginalFrameScene sourceRest)
    {
        ArgumentNullException.ThrowIfNull(sourceRest);
        if (MaterialEmissions.Count == 0)
            return sourceRest;
        var materials = sourceRest.Surface.Snapshot.Materials.ToArray();
        bool changed = false;
        foreach (var em in MaterialEmissions)
        {
            if ((uint)em.LocalMaterialIndex < (uint)materials.Length && materials[em.LocalMaterialIndex].Emission != em.EmissionColor)
            {
                materials[em.LocalMaterialIndex] = materials[em.LocalMaterialIndex] with { Emission = em.EmissionColor };
                changed = true;
            }
        }
        if (!changed)
            return sourceRest;
        var updatedSnapshot = sourceRest.Surface.Snapshot.WithMaterials(materials);
        return new(
            new(updatedSnapshot, sourceRest.Surface.Materials, sourceRest.Surface.Profile),
            sourceRest.Outline,
            sourceRest.OutlineOptions,
            sourceRest.Options,
            sourceRest.Materials,
            sourceRest.Lighting,
            sourceRest.EditorOverlay);
    }
}

/// <summary>
/// Validates an explicit immutable rest input before creating any renderer. A profile is
/// model-specific rather than a general style preset. All saved image guards are checked even for
/// dormant style bindings; selecting MMD or an unloaded style never injects plugin surface payloads.
/// </summary>
public static class D3D12MaterialBindingProfileResolver
{
    public static D3D12ResolvedMaterialBindingProfile Resolve(
        D3D12MaterialBindingProfile profile,
        OriginalFrameScene sourceRest,
        Guid objectId,
        string pipelineId,
        D3D12ViewStyleCatalog? styleCatalog = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(sourceRest);
        if (objectId == Guid.Empty)
            throw new ArgumentException("A model mapping requires an explicit object identity.", nameof(objectId));
        D3D12StylePresetDefinition.ValidateIdentifier(pipelineId, nameof(pipelineId));

        var catalog = styleCatalog ?? D3D12ViewStyleCatalog.Empty;
        var layout = D3D12MaterialBindingLayout.Capture(sourceRest);
        layout.ValidateFingerprint(profile.LayoutFingerprint, profile.LayoutVersion);

        var materials = new List<D3D12ViewCharacterMaterial>(profile.Materials.Count);
        var activeBindings = new List<D3D12ViewPluginMaterialBinding>();
        var outlineWidths = new List<D3D12ViewOutlineWidthBinding>(profile.OutlineWidths.Count);
        var materialEmissions = new List<ViewMaterialEmissionOverride>();

        foreach (var outline in profile.OutlineWidths)
        {
            if ((uint)outline.LocalMaterialIndex >= (uint)layout.MaterialCount)
                throw new ArgumentException("The selected outline material is outside the explicit source-rest layout.", nameof(profile));
            outlineWidths.Add(new(objectId, outline.LocalMaterialIndex, outline.Scale));
        }

        var activeBindingsByMaterial = new Dictionary<int, (D3D12ViewCharacterMaterial CharMat, List<StyleMaterialBindingData> Bindings)>();

        foreach (var row in profile.Materials)
        {
            if ((uint)row.LocalMaterialIndex >= (uint)layout.MaterialCount)
                throw new ArgumentException("The selected material is outside the explicit source-rest layout.", nameof(profile));

            var charMat = new D3D12ViewCharacterMaterial(
                objectId,
                row.LocalMaterialIndex,
                row.Role,
                row.ExplicitRole,
                row.FaceNormalShadeStrength,
                row.FaceGeometricShadowStrength,
                row.EyeGeometricShadowStrength,
                PmxTreatment: row.PmxMaterialTreatment,
                EmissionColor: row.EmissionColor);
            materials.Add(charMat);
            if (row.EmissionColor is { } emissionColor)
                materialEmissions.Add(new(objectId, row.LocalMaterialIndex, emissionColor));

            foreach (var guard in row.TextureGuards)
                layout.ValidateTexture(guard);

            foreach (var binding in row.PluginBindings)
            {
                if (binding.TextureSlots is not null)
                {
                    foreach (var (slotName, ordinal) in binding.TextureSlots)
                    {
                        if ((uint)ordinal >= (uint)layout.TextureCount)
                            throw new ArgumentOutOfRangeException(
                                nameof(profile),
                                $"Plugin binding '{binding.StyleId}/{binding.ModeId}' slot '{slotName}' references texture ordinal {ordinal} outside the {layout.TextureCount}-texture source layout.");
                    }
                }

                if (string.Equals(binding.StyleId, pipelineId, StringComparison.Ordinal))
                {
                    activeBindings.Add(new D3D12ViewPluginMaterialBinding(objectId, row.LocalMaterialIndex, binding));
                    if (!activeBindingsByMaterial.TryGetValue(row.LocalMaterialIndex, out var entry))
                    {
                        entry = (charMat, new List<StyleMaterialBindingData>());
                        activeBindingsByMaterial.Add(row.LocalMaterialIndex, entry);
                    }
                    entry.Bindings.Add(binding);
                }
            }
        }

        if (activeBindingsByMaterial.Count > 0 && catalog.FindStyle(pipelineId) is { } activeStyle)
        {
            var textures = sourceRest.Surface.Snapshot.Textures;
            var snapshotMaterials = sourceRest.Surface.Snapshot.Materials;
            var dimensions = new (int Width, int Height)[textures.Count];
            for (int i = 0; i < textures.Count; i++)
                dimensions[i] = (textures[i].Width, textures[i].Height);

            foreach (var (localMatIdx, (charMat, matBindings)) in activeBindingsByMaterial)
            {
                var bindingArray = matBindings.ToArray();
                string? materialName = (uint)localMatIdx < (uint)snapshotMaterials.Count
                    ? snapshotMaterials[localMatIdx].Name
                    : null;
                var role = D3D12ViewPluginMaterialBindings.ResolveInspectionRole(
                    activeStyle,
                    objectId,
                    localMatIdx,
                    materialName: materialName,
                    charMat,
                    profile.GuessMaterialRoles,
                    bindingArray).ResolvedRole;

                var validation = activeStyle.ValidateMaterial(new StyleMaterialValidationContext(
                    objectId,
                    localMatIdx,
                    MaterialName: materialName,
                    ResolvedRole: role,
                    Bindings: bindingArray,
                    SourceTextureCount: textures.Count,
                    SourceTextureDimensions: dimensions));

                if (!validation.IsValid)
                    throw new ArgumentException(
                        validation.ErrorMessage ?? $"Material {localMatIdx} validation failed for style '{pipelineId}'.",
                        nameof(profile));

                var requests = activeStyle.GetSceneTextureRequests(new StyleMaterialBindingContext(
                    objectId,
                    localMatIdx,
                    MaterialName: materialName,
                    ResolvedRole: role,
                    Bindings: bindingArray,
                    SourceTextureCount: textures.Count));

                if (requests is not null)
                {
                    foreach (var req in requests)
                    {
                        if (req is null)
                            throw new ArgumentException($"Style '{pipelineId}' returned a null scene texture request.", nameof(styleCatalog));
                        if (req.LocalTextureIndex < -1)
                            throw new ArgumentOutOfRangeException(nameof(styleCatalog), $"Style '{pipelineId}' requested invalid texture ordinal {req.LocalTextureIndex}.");
                        if (req.LocalTextureIndex < 0)
                            continue;
                        if (req.LocalTextureIndex >= textures.Count)
                            throw new ArgumentOutOfRangeException(nameof(profile), $"Requested source texture ordinal {req.LocalTextureIndex} is out of range.");
                        var tex = textures[req.LocalTextureIndex];
                        if (req.ExpectedWidth is { } ew && tex.Width != ew)
                            throw new ArgumentException($"Source texture {req.LocalTextureIndex} width {tex.Width} does not match expected width {ew}.", nameof(profile));
                        if (req.ExpectedHeight is { } eh && tex.Height != eh)
                            throw new ArgumentException($"Source texture {req.LocalTextureIndex} height {tex.Height} does not match expected height {eh}.", nameof(profile));
                    }
                }
            }
        }

        return new D3D12ResolvedMaterialBindingProfile(materials, activeBindings, outlineWidths, materialEmissions);
    }
}
