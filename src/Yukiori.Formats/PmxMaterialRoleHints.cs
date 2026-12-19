// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;

namespace Yukiori.Formats;

/// <summary>Evidence available only before PMX texture slots are remapped or discarded.
/// Never infer across models, from a diffuse atlas alone, or from a missing sphere slot.</summary>
internal sealed class PmxMaterialRoleHints
{
    private readonly record struct ShadingKey(PmxSphereMode Mode, int Sphere, PmxToonMode Ramp, int Toon);

    private readonly int textureCount;
    private readonly HashSet<ShadingKey> skin = [];
    private readonly HashSet<string> clothedParts = new(StringComparer.OrdinalIgnoreCase);

    public PmxMaterialRoleHints(PmxModel model)
    {
        textureCount = model.Textures.Count;
        HashSet<ShadingKey> clothing = [];
        foreach (var part in model.Materials)
        {
            if (!HasShadingPair(part)) continue;
            var key = Shading(part);
            if (MaterialSemanticClassifier.Guess(part.Name) == MaterialSemanticRole.Cloth)
            {
                clothing.Add(key);
                continue;
            }
            // Exclude mouth and socket detail layers as skin references.
            var name = Label(part.Name);
            if (part.SphereMode == PmxSphereMode.Multiply && part.ToonMode == PmxToonMode.Common
                && (name.Equals("head", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("face", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("skin", StringComparison.OrdinalIgnoreCase)
                    || name is "顔" or "脸" or "臉" or "颜" or "顏" or "肌" or "皮肤" or "皮膚"))
                skin.Add(key);
        }

        if (clothing.Count == 0) return;
        // A shared clothing pair vetoes bare-skin inference regardless of draw order.
        skin.ExceptWith(clothing);
        foreach (var part in model.Materials)
        {
            if (!clothing.Contains(Shading(part))) continue;
            var label = Label(part.Name);
            if (IsLimb(label)) clothedParts.Add(label.ToString());
        }
    }

    public MaterialSemanticRole? For(PmxMaterial part)
    {
        var label = Label(part.Name);
        // A lone 面 can also be a surface. Require corroboration in the other field.
        if (label is "面" && MaterialSemanticClassifier.Guess(part.EnglishName) == MaterialSemanticRole.Face)
            return MaterialSemanticRole.Face;

        // Numbered sections of a dressed limb may omit the sphere on a trim layer.
        if (clothedParts.Count > 0 && IsLimb(label) && clothedParts.Contains(label.ToString()))
            return MaterialSemanticRole.Body;
        // A material morph can make an overlay opaque later. Require the original
        // draw to qualify on both sides before carrying any skin hint forward.
        if (skin.Count == 0 || !HasShadingPair(part) || !skin.Contains(Shading(part)))
            return null;
        if (!label.Equals("body", StringComparison.OrdinalIgnoreCase) && label is not ("体" or "體" or "身体" or "身體" or "躯" or "軀"))
            return null;
        return MaterialSemanticClassifier.Guess(part.EnglishName) is MaterialSemanticRole.Body or MaterialSemanticRole.Skin
            ? MaterialSemanticRole.Skin : null;
    }

    private static ShadingKey Shading(PmxMaterial part) =>
        new(part.SphereMode, part.SphereTextureIndex, part.ToonMode, part.ToonTextureIndex);

    private bool HasShadingPair(PmxMaterial part) =>
        part.FaceVertexCount > 0 && part.Diffuse.W >= 0.99f && part.SphereMode is PmxSphereMode.Multiply or PmxSphereMode.Add
        && (uint)part.SphereTextureIndex < (uint)textureCount
        && (uint)part.ToonTextureIndex < (part.ToonMode == PmxToonMode.Common ? 10u : (uint)textureCount);

    private static bool IsLimb(ReadOnlySpan<char> name) =>
        name is "腿" or "腕" || name.Equals("leg", StringComparison.OrdinalIgnoreCase)
        || name.Equals("legs", StringComparison.OrdinalIgnoreCase) || name.Equals("arm", StringComparison.OrdinalIgnoreCase)
        || name.Equals("arms", StringComparison.OrdinalIgnoreCase);

    private static ReadOnlySpan<char> Label(string name) =>
        name.AsSpan().Trim().TrimEnd("0123456789._-+ ");
}
