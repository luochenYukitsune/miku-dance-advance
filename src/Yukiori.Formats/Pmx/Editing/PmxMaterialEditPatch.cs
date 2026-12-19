// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text;

namespace Yukiori.Formats.Pmx.Editing;

public enum PmxTextureSlotChangeKind : byte
{
    Clear = 0,
    Index = 1,
    RelativePath = 2,
}

/// <summary>
/// Describes a validated change to a PMX material texture slot (clear, reuse existing index,
/// or bind by safe model-relative path).
/// </summary>
public sealed record PmxTextureSlotChange
{
    public PmxTextureSlotChangeKind Kind { get; }

    public int TextureIndex { get; }

    public string? RelativePath { get; }

    private PmxTextureSlotChange(PmxTextureSlotChangeKind kind, int textureIndex, string? relativePath)
    {
        Kind = kind;
        TextureIndex = textureIndex;
        RelativePath = relativePath;
    }

    public static PmxTextureSlotChange Clear() => new(PmxTextureSlotChangeKind.Clear, -1, null);

    public static PmxTextureSlotChange UseIndex(int textureIndex)
    {
        if (textureIndex < -1)
            throw new ArgumentOutOfRangeException(nameof(textureIndex), "PMX texture index must be -1 (none) or non-negative.");

        return textureIndex == -1
            ? Clear()
            : new PmxTextureSlotChange(PmxTextureSlotChangeKind.Index, textureIndex, null);
    }

    public static PmxTextureSlotChange UsePath(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        return new PmxTextureSlotChange(PmxTextureSlotChangeKind.RelativePath, -1, relativePath);
    }
}

/// <summary>
/// Describes an atomic change to a PMX material's toon configuration, ensuring
/// <see cref="PmxToonMode.Common"/> (0-9) and <see cref="PmxToonMode.Separate"/> (texture slot)
/// never enter an inconsistent state.
/// </summary>
public sealed record PmxToonChange
{
    public PmxToonMode Mode { get; }

    public int? CommonToonIndex { get; }

    public PmxTextureSlotChange? SeparateTextureSlot { get; }

    private PmxToonChange(PmxToonMode mode, int? commonToonIndex, PmxTextureSlotChange? separateTextureSlot)
    {
        Mode = mode;
        CommonToonIndex = commonToonIndex;
        SeparateTextureSlot = separateTextureSlot;
    }

    public static PmxToonChange Common(int commonToonIndex)
    {
        if (commonToonIndex is < 0 or > 9)
            throw new ArgumentOutOfRangeException(nameof(commonToonIndex), "PMX common toon index must be in [0, 9].");

        return new PmxToonChange(PmxToonMode.Common, commonToonIndex, null);
    }

    public static PmxToonChange Separate(PmxTextureSlotChange textureSlot)
    {
        ArgumentNullException.ThrowIfNull(textureSlot);
        return new PmxToonChange(PmxToonMode.Separate, null, textureSlot);
    }

    public static PmxToonChange Clear() => Separate(PmxTextureSlotChange.Clear());
}

/// <summary>
/// Non-destructive property edits targeting a single source PMX material index.
/// Unspecified (<see langword="null"/>) properties retain the source material's values.
/// </summary>
public sealed record PmxMaterialPropertyChange
{
    public required int MaterialIndex { get; init; }

    public string? Name { get; init; }

    public string? EnglishName { get; init; }

    public string? Memo { get; init; }

    public Vector4? Diffuse { get; init; }

    public float? Alpha { get; init; }

    public Vector3? Specular { get; init; }

    public float? SpecularPower { get; init; }

    public Vector3? Ambient { get; init; }

    public PmxDrawModeFlags? DrawMode { get; init; }

    public Vector4? EdgeColor { get; init; }

    public float? EdgeSize { get; init; }

    public PmxTextureSlotChange? TextureSlot { get; init; }

    public PmxTextureSlotChange? SphereTextureSlot { get; init; }

    public PmxSphereMode? SphereMode { get; init; }

    public PmxToonChange? Toon { get; init; }
}

/// <summary>
/// Validates and immutably applies native PMX material edits and optional display-order
/// permutations without ever modifying the source <see cref="PmxModel"/>.
/// </summary>
public sealed record PmxMaterialEditPatch : IPmxStructurePatch
{
    private const PmxDrawModeFlags Pmx21OnlyDrawModeMask =
        PmxDrawModeFlags.VertexColor | PmxDrawModeFlags.DrawPoint | PmxDrawModeFlags.DrawLine;

    public IReadOnlyList<PmxMaterialPropertyChange> MaterialChanges { get; init; } = Array.Empty<PmxMaterialPropertyChange>();

    /// <summary>
    /// Optional material display-order permutation where <c>MaterialOrder[newIndex] == oldIndex</c>.
    /// Reorders materials, their owned triangle slices in <see cref="PmxModel.Faces"/>, and
    /// material indices referenced by material morphs and PMX 2.1 soft bodies.
    /// </summary>
    public IReadOnlyList<int>? MaterialOrder { get; init; }

    public bool IsEmpty => MaterialChanges.Count == 0 && MaterialOrder is null;

    public void Validate(PmxModel source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _ = BuildValidatedPlan(source);
    }

    public PmxModel Apply(PmxModel source)
    {
        ArgumentNullException.ThrowIfNull(source);
        ValidatedPlan plan = BuildValidatedPlan(source);

        var workingTextures = new List<string>(source.Textures);
        var editedMaterials = new PmxMaterial[source.Materials.Count];

        for (int i = 0; i < source.Materials.Count; i++)
        {
            PmxMaterial current = source.Materials[i];
            if (!plan.ChangesByIndex.TryGetValue(i, out PmxMaterialPropertyChange? change))
            {
                editedMaterials[i] = current;
                continue;
            }

            Vector4 diffuse = change.Diffuse ?? current.Diffuse;
            if (change.Alpha.HasValue)
                diffuse = new Vector4(diffuse.X, diffuse.Y, diffuse.Z, change.Alpha.Value);

            int textureIndex = ResolveTextureSlot(change.TextureSlot, current.TextureIndex, workingTextures);
            int sphereTextureIndex = ResolveTextureSlot(change.SphereTextureSlot, current.SphereTextureIndex, workingTextures);
            PmxToonMode toonMode = current.ToonMode;
            int toonTextureIndex = current.ToonTextureIndex;
            if (change.Toon is not null)
            {
                toonMode = change.Toon.Mode;
                toonTextureIndex = change.Toon.Mode == PmxToonMode.Common
                    ? change.Toon.CommonToonIndex!.Value
                    : ResolveTextureSlot(change.Toon.SeparateTextureSlot, -1, workingTextures);
            }

            editedMaterials[i] = new PmxMaterial
            {
                Name = change.Name ?? current.Name,
                EnglishName = change.EnglishName ?? current.EnglishName,
                Diffuse = diffuse,
                Specular = change.Specular ?? current.Specular,
                SpecularPower = change.SpecularPower ?? current.SpecularPower,
                Ambient = change.Ambient ?? current.Ambient,
                DrawMode = change.DrawMode ?? current.DrawMode,
                EdgeColor = change.EdgeColor ?? current.EdgeColor,
                EdgeSize = change.EdgeSize ?? current.EdgeSize,
                TextureIndex = textureIndex,
                SphereTextureIndex = sphereTextureIndex,
                SphereMode = change.SphereMode ?? current.SphereMode,
                ToonMode = toonMode,
                ToonTextureIndex = toonTextureIndex,
                Memo = change.Memo ?? current.Memo,
                FaceVertexCount = current.FaceVertexCount,
            };
        }

        PmxHeader updatedHeader = PmxStructureEditValidation.WidenHeaderIndexSizes(
            source.Header,
            textureCount: workingTextures.Count);

        IReadOnlyList<PmxMaterial> finalMaterials = editedMaterials;
        IReadOnlyList<PmxTriangle>? finalFaces = null;
        IReadOnlyList<PmxMorph>? finalMorphs = null;
        IReadOnlyList<PmxSoftBody>? finalSoftBodies = null;

        if (plan.NewOrder is not null && plan.OldToNew is not null && plan.IsNonIdentityOrder)
        {
            int materialCount = editedMaterials.Length;
            var reorderedMaterials = new PmxMaterial[materialCount];
            for (int newIndex = 0; newIndex < materialCount; newIndex++)
                reorderedMaterials[newIndex] = editedMaterials[plan.NewOrder[newIndex]];

            var sliceStarts = new int[materialCount];
            var sliceCounts = new int[materialCount];
            int cursor = 0;
            for (int oldIndex = 0; oldIndex < materialCount; oldIndex++)
            {
                int triangleCount = source.Materials[oldIndex].FaceVertexCount / 3;
                sliceStarts[oldIndex] = cursor;
                sliceCounts[oldIndex] = triangleCount;
                cursor += triangleCount;
            }

            var reorderedFaces = new PmxTriangle[source.Faces.Count];
            int writeCursor = 0;
            for (int newIndex = 0; newIndex < materialCount; newIndex++)
            {
                int oldIndex = plan.NewOrder[newIndex];
                int start = sliceStarts[oldIndex];
                int count = sliceCounts[oldIndex];
                for (int k = 0; k < count; k++)
                    reorderedFaces[writeCursor++] = source.Faces[start + k];
            }

            var remappedMorphs = new PmxMorph[source.Morphs.Count];
            for (int i = 0; i < source.Morphs.Count; i++)
                remappedMorphs[i] = RemapMorphMaterialIndices(source.Morphs[i], plan.OldToNew);

            var remappedSoftBodies = new PmxSoftBody[source.SoftBodies.Count];
            for (int i = 0; i < source.SoftBodies.Count; i++)
                remappedSoftBodies[i] = RemapSoftBodyMaterialIndex(source.SoftBodies[i], plan.OldToNew);

            finalMaterials = reorderedMaterials;
            finalFaces = reorderedFaces;
            finalMorphs = remappedMorphs;
            finalSoftBodies = remappedSoftBodies;
        }

        return PmxModelCloner.CloneWith(
            source,
            header: updatedHeader,
            faces: finalFaces,
            textures: workingTextures,
            materials: finalMaterials,
            morphs: finalMorphs,
            softBodies: finalSoftBodies);
    }

    internal static bool IsSafeRelativeTexturePath(string path)
        => PmxStructureEditValidation.IsSafeRelativeTexturePath(path);

    private ValidatedPlan BuildValidatedPlan(PmxModel source)
    {
        if (source.Header is null)
            throw new ArgumentException("PMX model header cannot be null.", nameof(source));
        if (source.Materials is null)
            throw new ArgumentException("PMX model materials cannot be null.", nameof(source));
        if (source.Textures is null)
            throw new ArgumentException("PMX model textures cannot be null.", nameof(source));
        if (source.Faces is null)
            throw new ArgumentException("PMX model faces cannot be null.", nameof(source));
        if (source.Morphs is null)
            throw new ArgumentException("PMX model morphs cannot be null.", nameof(source));
        if (source.SoftBodies is null)
            throw new ArgumentException("PMX model soft bodies cannot be null.", nameof(source));
        if (MaterialChanges is null)
            throw new ArgumentException("MaterialChanges cannot be null.", nameof(MaterialChanges));

        for (int i = 0; i < source.Materials.Count; i++)
        {
            if (source.Materials[i] is null)
                throw new ArgumentException($"materials[{i}] cannot be null.", nameof(source));
        }

        Encoding strictEncoding = source.Header.TextEncoding switch
        {
            PmxTextEncoding.Utf8 => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
            PmxTextEncoding.Utf16LittleEndian => new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true),
            _ => throw new ArgumentException($"Unsupported PMX text encoding '{source.Header.TextEncoding}'.", nameof(source)),
        };

        var changesByIndex = new Dictionary<int, PmxMaterialPropertyChange>(MaterialChanges.Count);
        for (int i = 0; i < MaterialChanges.Count; i++)
        {
            PmxMaterialPropertyChange change = MaterialChanges[i]
                ?? throw new ArgumentException($"MaterialChanges[{i}] cannot be null.", nameof(MaterialChanges));

            if (change.MaterialIndex < 0 || change.MaterialIndex >= source.Materials.Count)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(MaterialChanges),
                    $"Material index {change.MaterialIndex} is outside [0, {source.Materials.Count}).");
            }

            if (!changesByIndex.TryAdd(change.MaterialIndex, change))
            {
                throw new ArgumentException(
                    $"Duplicate material edit targeting material index {change.MaterialIndex}.",
                    nameof(MaterialChanges));
            }

            ValidatePropertyChange(change, source.Header, source.Textures.Count, strictEncoding);
        }

        int[]? newOrder = null;
        int[]? oldToNew = null;
        bool isNonIdentityOrder = false;

        if (MaterialOrder is not null)
        {
            int count = source.Materials.Count;
            if (MaterialOrder.Count != count)
            {
                throw new ArgumentException(
                    $"MaterialOrder length {MaterialOrder.Count} must match material count {count}.",
                    nameof(MaterialOrder));
            }

            newOrder = new int[count];
            oldToNew = new int[count];
            Array.Fill(oldToNew, -1);

            for (int newIndex = 0; newIndex < count; newIndex++)
            {
                int oldIndex = MaterialOrder[newIndex];
                if (oldIndex < 0 || oldIndex >= count)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(MaterialOrder),
                        $"MaterialOrder[{newIndex}] = {oldIndex} is outside [0, {count}).");
                }

                if (oldToNew[oldIndex] != -1)
                {
                    throw new ArgumentException(
                        $"MaterialOrder contains duplicate material index {oldIndex}.",
                        nameof(MaterialOrder));
                }

                newOrder[newIndex] = oldIndex;
                oldToNew[oldIndex] = newIndex;
                if (oldIndex != newIndex)
                    isNonIdentityOrder = true;
            }

            ValidateFacePartition(source);
            if (isNonIdentityOrder)
                ValidateReorderReferences(source, count);
        }

        return new ValidatedPlan(changesByIndex, newOrder, oldToNew, isNonIdentityOrder);
    }

    private static void ValidatePropertyChange(
        PmxMaterialPropertyChange change,
        PmxHeader header,
        int existingTextureCount,
        Encoding strictEncoding)
    {
        if (change.Name is not null)
            ValidatePmxText(change.Name, strictEncoding, $"materials[{change.MaterialIndex}].name");
        if (change.EnglishName is not null)
            ValidatePmxText(change.EnglishName, strictEncoding, $"materials[{change.MaterialIndex}].englishName");
        if (change.Memo is not null)
            ValidatePmxText(change.Memo, strictEncoding, $"materials[{change.MaterialIndex}].memo");

        if (change.Diffuse is Vector4 diffuse)
            ValidateColorRgba(diffuse, $"materials[{change.MaterialIndex}].diffuse");

        if (change.Alpha is float alpha)
        {
            if (!float.IsFinite(alpha) || alpha is < 0f or > 1f)
                throw new ArgumentOutOfRangeException(nameof(MaterialChanges), $"materials[{change.MaterialIndex}].alpha must be finite and in [0, 1].");
        }

        if (change.Specular is Vector3 specular)
            ValidateColorRgb(specular, $"materials[{change.MaterialIndex}].specular");

        if (change.SpecularPower is float specularPower)
        {
            if (!float.IsFinite(specularPower) || specularPower < 0f)
                throw new ArgumentOutOfRangeException(nameof(MaterialChanges), $"materials[{change.MaterialIndex}].specularPower must be finite and non-negative.");
        }

        if (change.Ambient is Vector3 ambient)
            ValidateColorRgb(ambient, $"materials[{change.MaterialIndex}].ambient");

        if (change.DrawMode is PmxDrawModeFlags drawMode)
        {
            if (!header.IsVersion21 && (drawMode & Pmx21OnlyDrawModeMask) != 0)
            {
                throw new ArgumentException(
                    $"materials[{change.MaterialIndex}].drawMode uses PMX 2.1-only flags ({drawMode}) on a PMX {header.Version:0.0} model.",
                    nameof(MaterialChanges));
            }
        }

        if (change.EdgeColor is Vector4 edgeColor)
            ValidateColorRgba(edgeColor, $"materials[{change.MaterialIndex}].edgeColor");

        if (change.EdgeSize is float edgeSize)
        {
            if (!float.IsFinite(edgeSize) || edgeSize < 0f)
                throw new ArgumentOutOfRangeException(nameof(MaterialChanges), $"materials[{change.MaterialIndex}].edgeSize must be finite and non-negative.");
        }

        if (change.TextureSlot is not null)
            ValidateTextureSlot(change.TextureSlot, existingTextureCount, strictEncoding, $"materials[{change.MaterialIndex}].textureSlot");

        if (change.SphereTextureSlot is not null)
            ValidateTextureSlot(change.SphereTextureSlot, existingTextureCount, strictEncoding, $"materials[{change.MaterialIndex}].sphereTextureSlot");

        if (change.SphereMode is PmxSphereMode sphereMode && !Enum.IsDefined(sphereMode))
            throw new ArgumentOutOfRangeException(nameof(MaterialChanges), $"materials[{change.MaterialIndex}].sphereMode '{sphereMode}' is not defined.");

        if (change.Toon is not null)
        {
            if (change.Toon.Mode == PmxToonMode.Common)
            {
                if (change.Toon.CommonToonIndex is not (>= 0 and <= 9) || change.Toon.SeparateTextureSlot is not null)
                    throw new ArgumentOutOfRangeException(nameof(MaterialChanges), $"materials[{change.MaterialIndex}].toon common index must be in [0, 9].");
            }
            else if (change.Toon.Mode == PmxToonMode.Separate)
            {
                if (change.Toon.SeparateTextureSlot is null || change.Toon.CommonToonIndex is not null)
                    throw new ArgumentException($"materials[{change.MaterialIndex}].toon separate mode requires a texture slot.", nameof(MaterialChanges));

                ValidateTextureSlot(change.Toon.SeparateTextureSlot, existingTextureCount, strictEncoding, $"materials[{change.MaterialIndex}].toonTextureSlot");
            }
            else
            {
                throw new ArgumentOutOfRangeException(nameof(MaterialChanges), $"materials[{change.MaterialIndex}].toon mode '{change.Toon.Mode}' is not defined.");
            }
        }
    }

    private static void ValidateTextureSlot(
        PmxTextureSlotChange slot,
        int existingTextureCount,
        Encoding strictEncoding,
        string field)
    {
        switch (slot.Kind)
        {
            case PmxTextureSlotChangeKind.Clear:
                return;
            case PmxTextureSlotChangeKind.Index:
                if (slot.TextureIndex < -1 || slot.TextureIndex >= existingTextureCount)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(MaterialChanges),
                        $"{field} index {slot.TextureIndex} is outside [-1, {existingTextureCount}).");
                }
                return;
            case PmxTextureSlotChangeKind.RelativePath:
                if (string.IsNullOrWhiteSpace(slot.RelativePath))
                    throw new ArgumentException($"{field} relative path cannot be null or whitespace.", nameof(MaterialChanges));
                ValidatePmxText(slot.RelativePath, strictEncoding, field);
                if (!IsSafeRelativeTexturePath(slot.RelativePath))
                {
                    throw new ArgumentException(
                        $"{field} path '{slot.RelativePath}' must be a safe model-relative path without root qualifiers or parent traversal.",
                        nameof(MaterialChanges));
                }
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(MaterialChanges), $"{field} has unsupported slot change kind '{slot.Kind}'.");
        }
    }

    private static void ValidatePmxText(string value, Encoding strictEncoding, string field)
    {
        if (value.Contains('\0'))
            throw new ArgumentException($"{field} cannot contain NUL characters.", nameof(MaterialChanges));

        try
        {
            _ = strictEncoding.GetByteCount(value);
        }
        catch (EncoderFallbackException error)
        {
            throw new ArgumentException($"{field} contains invalid Unicode sequences that cannot be encoded in PMX.", nameof(MaterialChanges), error);
        }
    }

    private static void ValidateColorRgb(Vector3 color, string field)
    {
        if (!float.IsFinite(color.X) || !float.IsFinite(color.Y) || !float.IsFinite(color.Z))
            throw new ArgumentOutOfRangeException(nameof(MaterialChanges), $"{field} RGB components must be finite.");
        if (color.X < 0f || color.Y < 0f || color.Z < 0f)
            throw new ArgumentOutOfRangeException(nameof(MaterialChanges), $"{field} RGB components must be non-negative.");
    }

    private static void ValidateColorRgba(Vector4 color, string field)
    {
        if (!float.IsFinite(color.X) || !float.IsFinite(color.Y) || !float.IsFinite(color.Z) || !float.IsFinite(color.W))
            throw new ArgumentOutOfRangeException(nameof(MaterialChanges), $"{field} RGBA components must be finite.");
        if (color.X < 0f || color.Y < 0f || color.Z < 0f)
            throw new ArgumentOutOfRangeException(nameof(MaterialChanges), $"{field} RGB components must be non-negative.");
        if (color.W is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(MaterialChanges), $"{field} alpha must be in [0, 1].");
    }

    private static void ValidateFacePartition(PmxModel source)
    {
        long totalFaceVertices = 0;
        for (int i = 0; i < source.Materials.Count; i++)
        {
            PmxMaterial material = source.Materials[i]
                ?? throw new ArgumentException($"materials[{i}] cannot be null.", nameof(source));
            if (material.FaceVertexCount < 0 || material.FaceVertexCount % 3 != 0)
            {
                throw new ArgumentException(
                    $"materials[{i}].faceVertexCount ({material.FaceVertexCount}) must be a non-negative multiple of 3.",
                    nameof(source));
            }
            totalFaceVertices += material.FaceVertexCount;
        }

        long expectedFaceVertices = (long)source.Faces.Count * 3;
        if (totalFaceVertices != expectedFaceVertices)
        {
            throw new ArgumentException(
                $"Material face vertex counts sum to {totalFaceVertices}, but model faces contain {expectedFaceVertices} indices.",
                nameof(source));
        }
    }

    private static void ValidateReorderReferences(PmxModel source, int materialCount)
    {
        for (int i = 0; i < source.Morphs.Count; i++)
        {
            PmxMorph morph = source.Morphs[i]
                ?? throw new ArgumentException($"morphs[{i}] cannot be null.", nameof(source));
            if (morph.MaterialOffsets is null)
                throw new ArgumentException($"morphs[{i}].materialOffsets cannot be null.", nameof(source));
            if (morph.Type != PmxMorphType.Material || morph.MaterialOffsets.Count == 0)
                continue;

            for (int j = 0; j < morph.MaterialOffsets.Count; j++)
            {
                int oldIndex = morph.MaterialOffsets[j].MaterialIndex;
                if (oldIndex >= materialCount)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(source),
                        $"morphs['{morph.Name}'].materialOffsets[{j}] references material index {oldIndex}, outside [0, {materialCount}).");
                }
            }
        }

        for (int i = 0; i < source.SoftBodies.Count; i++)
        {
            PmxSoftBody softBody = source.SoftBodies[i]
                ?? throw new ArgumentException($"softBodies[{i}] cannot be null.", nameof(source));
            if (softBody.MaterialIndex >= materialCount)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(source),
                    $"softBodies['{softBody.Name}'].materialIndex references material index {softBody.MaterialIndex}, outside [0, {materialCount}).");
            }
        }
    }

    private static int ResolveTextureSlot(PmxTextureSlotChange? slot, int currentIndex, List<string> workingTextures)
    {
        if (slot is null)
            return currentIndex;

        switch (slot.Kind)
        {
            case PmxTextureSlotChangeKind.Clear:
                return -1;
            case PmxTextureSlotChangeKind.Index:
                return slot.TextureIndex;
            case PmxTextureSlotChangeKind.RelativePath:
                string targetPath = slot.RelativePath!;
                for (int i = 0; i < workingTextures.Count; i++)
                {
                    if (string.Equals(workingTextures[i], targetPath, StringComparison.Ordinal))
                        return i;
                }
                workingTextures.Add(targetPath);
                return workingTextures.Count - 1;
            default:
                throw new ArgumentOutOfRangeException(nameof(slot), $"Unsupported texture slot kind '{slot.Kind}'.");
        }
    }

    private static PmxMorph RemapMorphMaterialIndices(PmxMorph morph, int[] oldToNew)
    {
        if (morph.Type != PmxMorphType.Material || morph.MaterialOffsets.Count == 0)
            return morph;

        var remappedOffsets = new PmxMorph.MaterialOffset[morph.MaterialOffsets.Count];
        for (int i = 0; i < morph.MaterialOffsets.Count; i++)
        {
            PmxMorph.MaterialOffset offset = morph.MaterialOffsets[i];
            int mappedIndex = offset.MaterialIndex >= 0
                ? MapMaterialIndex(offset.MaterialIndex, oldToNew, $"morphs['{morph.Name}'].materialOffsets[{i}]")
                : offset.MaterialIndex;
            remappedOffsets[i] = offset with { MaterialIndex = mappedIndex };
        }

        return new PmxMorph
        {
            Name = morph.Name,
            EnglishName = morph.EnglishName,
            ControlPanel = morph.ControlPanel,
            Type = morph.Type,
            GroupOffsets = morph.GroupOffsets,
            PositionOffsets = morph.PositionOffsets,
            BoneOffsets = morph.BoneOffsets,
            UvOffsets = morph.UvOffsets,
            MaterialOffsets = remappedOffsets,
            FlipOffsets = morph.FlipOffsets,
            ImpulseOffsets = morph.ImpulseOffsets,
        };
    }

    private static PmxSoftBody RemapSoftBodyMaterialIndex(PmxSoftBody softBody, int[] oldToNew)
    {
        int mappedIndex = softBody.MaterialIndex >= 0
            ? MapMaterialIndex(softBody.MaterialIndex, oldToNew, $"softBodies['{softBody.Name}'].materialIndex")
            : softBody.MaterialIndex;

        return new PmxSoftBody
        {
            Name = softBody.Name,
            EnglishName = softBody.EnglishName,
            Type = softBody.Type,
            MaterialIndex = mappedIndex,
            Group = softBody.Group,
            CollisionGroup = softBody.CollisionGroup,
            Flags = softBody.Flags,
            BLinkLength = softBody.BLinkLength,
            ClusterCount = softBody.ClusterCount,
            TotalMass = softBody.TotalMass,
            CollisionMargin = softBody.CollisionMargin,
            AeroModel = softBody.AeroModel,
            Config = softBody.Config,
            ClusterConfig = softBody.ClusterConfig,
            Iterations = softBody.Iterations,
            MaterialConfig = softBody.MaterialConfig,
            Anchors = softBody.Anchors,
            PinVertexIndices = softBody.PinVertexIndices,
        };
    }

    private static int MapMaterialIndex(int oldIndex, int[] oldToNew, string field)
    {
        if (oldIndex < 0 || oldIndex >= oldToNew.Length)
            throw new ArgumentOutOfRangeException(nameof(oldIndex), $"{field} references material index {oldIndex}, outside [0, {oldToNew.Length}).");
        return oldToNew[oldIndex];
    }

    private sealed record ValidatedPlan(
        Dictionary<int, PmxMaterialPropertyChange> ChangesByIndex,
        int[]? NewOrder,
        int[]? OldToNew,
        bool IsNonIdentityOrder);
}
