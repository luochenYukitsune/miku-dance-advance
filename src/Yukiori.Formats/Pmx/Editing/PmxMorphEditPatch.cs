// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Formats.Pmx.Editing;

/// <summary>
/// Non-destructive update targeting an existing PMX morph by pre-edit source index (<see cref="MorphIndex"/>).
/// Unspecified (<see langword="null"/>) properties retain the source morph's values unless
/// <see cref="Type"/> changes, in which case inactive offset lists are cleared automatically.
/// When <see cref="PmxMorphEditPatch.RemovedMorphIndices"/> is also used, explicitly supplied
/// <see cref="GroupOffsets"/> and <see cref="FlipOffsets"/> reference post-removal final morph indices
/// (compacted surviving morphs followed by <see cref="PmxMorphEditPatch.AddedMorphs"/>), whereas omitted
/// (<see langword="null"/>) <see cref="GroupOffsets"/>/<see cref="FlipOffsets"/> are automatically remapped
/// from source indices to final indices.
/// </summary>
public sealed record PmxMorphUpdate
{
    public required int MorphIndex { get; init; }

    public string? Name { get; init; }

    public string? EnglishName { get; init; }

    public byte? ControlPanel { get; init; }

    public PmxMorphType? Type { get; init; }

    public IReadOnlyList<PmxMorph.GroupOffset>? GroupOffsets { get; init; }

    public IReadOnlyList<PmxMorph.PositionOffset>? PositionOffsets { get; init; }

    public IReadOnlyList<PmxMorph.BoneOffset>? BoneOffsets { get; init; }

    public IReadOnlyList<PmxMorph.UvOffset>? UvOffsets { get; init; }

    public IReadOnlyList<PmxMorph.MaterialOffset>? MaterialOffsets { get; init; }

    public IReadOnlyList<PmxMorph.GroupOffset>? FlipOffsets { get; init; }

    public IReadOnlyList<PmxMorph.ImpulseOffset>? ImpulseOffsets { get; init; }
}

/// <summary>
/// Immutable structural patch for PMX morph definitions (add, modify, remove) covering
/// Position (vertex), Bone, Material, and Group morphs (plus safe preservation/remapping of
/// UV, Flip, Impulse, and DisplayFrame references), rejecting out-of-range references and group cycles.
/// <see cref="RemovedMorphIndices"/> and <see cref="PmxMorphUpdate.MorphIndex"/> use pre-edit source indices;
/// sub-morph references in <see cref="AddedMorphs"/> and explicitly supplied <see cref="PmxMorphUpdate.GroupOffsets"/>/
/// <see cref="PmxMorphUpdate.FlipOffsets"/> use post-removal final morph indices.
/// </summary>
public sealed record PmxMorphEditPatch : IPmxStructurePatch
{
    public IReadOnlyList<PmxMorph> AddedMorphs { get; init; } = Array.Empty<PmxMorph>();

    public IReadOnlyList<PmxMorphUpdate> UpdatedMorphs { get; init; } = Array.Empty<PmxMorphUpdate>();

    public IReadOnlyList<int> RemovedMorphIndices { get; init; } = Array.Empty<int>();

    public bool IsEmpty => AddedMorphs.Count == 0 && UpdatedMorphs.Count == 0 && RemovedMorphIndices.Count == 0;

    public void Validate(PmxModel source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _ = BuildFinalSections(source);
    }

    public PmxModel Apply(PmxModel source)
    {
        ArgumentNullException.ThrowIfNull(source);
        (PmxMorph[] finalMorphs, PmxDisplayFrame[]? finalDisplayFrames) = BuildFinalSections(source);
        PmxHeader updatedHeader = PmxStructureEditValidation.WidenHeaderIndexSizes(
            source.Header,
            morphCount: finalMorphs.Length);
        return PmxModelCloner.CloneWith(
            source,
            header: updatedHeader,
            morphs: finalMorphs,
            displayFrames: finalDisplayFrames);
    }

    private (PmxMorph[] Morphs, PmxDisplayFrame[]? DisplayFrames) BuildFinalSections(PmxModel source)
    {
        if (AddedMorphs is null)
            throw new ArgumentException("AddedMorphs must not be null.", nameof(AddedMorphs));
        if (UpdatedMorphs is null)
            throw new ArgumentException("UpdatedMorphs must not be null.", nameof(UpdatedMorphs));
        if (RemovedMorphIndices is null)
            throw new ArgumentException("RemovedMorphIndices must not be null.", nameof(RemovedMorphIndices));

        int sourceCount = source.Morphs.Count;
        var removedSet = new HashSet<int>(RemovedMorphIndices.Count);
        for (int i = 0; i < RemovedMorphIndices.Count; i++)
        {
            int idx = RemovedMorphIndices[i];
            PmxStructureEditValidation.RequireIndexInRange(idx, sourceCount, $"RemovedMorphIndices[{i}]");
            if (!removedSet.Add(idx))
                throw new ArgumentException($"Duplicate morph removal index {idx}.", nameof(RemovedMorphIndices));
        }

        var updatesByOldIndex = new Dictionary<int, PmxMorphUpdate>(UpdatedMorphs.Count);
        for (int i = 0; i < UpdatedMorphs.Count; i++)
        {
            PmxMorphUpdate update = UpdatedMorphs[i]
                ?? throw new ArgumentException($"UpdatedMorphs[{i}] must not be null.", nameof(UpdatedMorphs));
            PmxStructureEditValidation.RequireIndexInRange(update.MorphIndex, sourceCount, $"UpdatedMorphs[{i}].MorphIndex");
            if (removedSet.Contains(update.MorphIndex))
                throw new ArgumentException($"Morph index {update.MorphIndex} cannot be both updated and removed.", nameof(UpdatedMorphs));
            if (!updatesByOldIndex.TryAdd(update.MorphIndex, update))
                throw new ArgumentException($"Duplicate morph update targeting morph index {update.MorphIndex}.", nameof(UpdatedMorphs));
        }

        var oldToNew = new int[sourceCount];
        int survivingCount = 0;
        for (int i = 0; i < sourceCount; i++)
        {
            if (removedSet.Contains(i))
            {
                oldToNew[i] = -1;
            }
            else
            {
                oldToNew[i] = survivingCount++;
            }
        }

        int finalCount = checked(survivingCount + AddedMorphs.Count);
        var finalMorphs = new PmxMorph[finalCount];

        for (int oldIndex = 0; oldIndex < sourceCount; oldIndex++)
        {
            int newIndex = oldToNew[oldIndex];
            if (newIndex < 0)
                continue;

            PmxMorph original = source.Morphs[oldIndex];
            if (updatesByOldIndex.TryGetValue(oldIndex, out PmxMorphUpdate? update))
            {
                PmxMorph updated = BuildUpdatedMorph(original, update, oldIndex, newIndex, oldToNew);
                ValidateMorph(updated, newIndex, source, finalCount, $"morphs[{newIndex}]", requireNonWhitespaceName: update.Name is not null);
                finalMorphs[newIndex] = updated;
            }
            else
            {
                finalMorphs[newIndex] = RemapSurvivingMorph(original, oldIndex, oldToNew);
            }
        }

        for (int i = 0; i < AddedMorphs.Count; i++)
        {
            PmxMorph added = AddedMorphs[i]
                ?? throw new ArgumentException($"AddedMorphs[{i}] must not be null.", nameof(AddedMorphs));
            int newIndex = survivingCount + i;
            ValidateMorph(added, newIndex, source, finalCount, $"AddedMorphs[{i}]", requireNonWhitespaceName: true);
            finalMorphs[newIndex] = PmxModelCloner.CloneMorph(added);
        }

        ValidateMorphCycles(finalMorphs);
        PmxDisplayFrame[]? finalDisplayFrames = removedSet.Count == 0
            ? null
            : RemapDisplayFrames(source.DisplayFrames, oldToNew);
        return (finalMorphs, finalDisplayFrames);
    }

    private static PmxMorph BuildUpdatedMorph(
        PmxMorph original,
        PmxMorphUpdate update,
        int oldIndex,
        int newIndex,
        int[] oldToNew)
    {
        string prefix = $"UpdatedMorphs[source={oldIndex},target={newIndex}]";
        PmxMorphType targetType = update.Type ?? original.Type;
        bool typeChanged = targetType != original.Type;
        bool isUv = IsUvType(targetType);

        if (update.GroupOffsets is not null && targetType != PmxMorphType.Group)
            throw new ArgumentException($"{prefix} provided GroupOffsets for non-Group morph type {targetType}.", prefix);
        if (update.PositionOffsets is not null && targetType != PmxMorphType.Position)
            throw new ArgumentException($"{prefix} provided PositionOffsets for non-Position morph type {targetType}.", prefix);
        if (update.BoneOffsets is not null && targetType != PmxMorphType.Bone)
            throw new ArgumentException($"{prefix} provided BoneOffsets for non-Bone morph type {targetType}.", prefix);
        if (update.UvOffsets is not null && !isUv)
            throw new ArgumentException($"{prefix} provided UvOffsets for non-UV morph type {targetType}.", prefix);
        if (update.MaterialOffsets is not null && targetType != PmxMorphType.Material)
            throw new ArgumentException($"{prefix} provided MaterialOffsets for non-Material morph type {targetType}.", prefix);
        if (update.FlipOffsets is not null && targetType != PmxMorphType.Flip)
            throw new ArgumentException($"{prefix} provided FlipOffsets for non-Flip morph type {targetType}.", prefix);
        if (update.ImpulseOffsets is not null && targetType != PmxMorphType.Impulse)
            throw new ArgumentException($"{prefix} provided ImpulseOffsets for non-Impulse morph type {targetType}.", prefix);

        IReadOnlyList<PmxMorph.GroupOffset> groupOffsets = targetType == PmxMorphType.Group
            ? (update.GroupOffsets?.ToArray() ?? (typeChanged ? Array.Empty<PmxMorph.GroupOffset>() : RemapGroupOffsets(original.GroupOffsets, oldIndex, oldToNew, "groupOffsets")))
            : Array.Empty<PmxMorph.GroupOffset>();

        IReadOnlyList<PmxMorph.PositionOffset> positionOffsets = targetType == PmxMorphType.Position
            ? (update.PositionOffsets?.ToArray() ?? (typeChanged ? Array.Empty<PmxMorph.PositionOffset>() : original.PositionOffsets.ToArray()))
            : Array.Empty<PmxMorph.PositionOffset>();

        IReadOnlyList<PmxMorph.BoneOffset> boneOffsets = targetType == PmxMorphType.Bone
            ? (update.BoneOffsets?.ToArray() ?? (typeChanged ? Array.Empty<PmxMorph.BoneOffset>() : original.BoneOffsets.ToArray()))
            : Array.Empty<PmxMorph.BoneOffset>();

        IReadOnlyList<PmxMorph.UvOffset> uvOffsets = isUv
            ? (update.UvOffsets?.ToArray() ?? (typeChanged && !IsUvType(original.Type) ? Array.Empty<PmxMorph.UvOffset>() : original.UvOffsets.ToArray()))
            : Array.Empty<PmxMorph.UvOffset>();

        IReadOnlyList<PmxMorph.MaterialOffset> materialOffsets = targetType == PmxMorphType.Material
            ? (update.MaterialOffsets?.ToArray() ?? (typeChanged ? Array.Empty<PmxMorph.MaterialOffset>() : original.MaterialOffsets.ToArray()))
            : Array.Empty<PmxMorph.MaterialOffset>();

        IReadOnlyList<PmxMorph.GroupOffset> flipOffsets = targetType == PmxMorphType.Flip
            ? (update.FlipOffsets?.ToArray() ?? (typeChanged ? Array.Empty<PmxMorph.GroupOffset>() : RemapGroupOffsets(original.FlipOffsets, oldIndex, oldToNew, "flipOffsets")))
            : Array.Empty<PmxMorph.GroupOffset>();

        IReadOnlyList<PmxMorph.ImpulseOffset> impulseOffsets = targetType == PmxMorphType.Impulse
            ? (update.ImpulseOffsets?.ToArray() ?? (typeChanged ? Array.Empty<PmxMorph.ImpulseOffset>() : original.ImpulseOffsets.ToArray()))
            : Array.Empty<PmxMorph.ImpulseOffset>();

        return new PmxMorph
        {
            Name = update.Name ?? original.Name,
            EnglishName = update.EnglishName ?? original.EnglishName,
            ControlPanel = update.ControlPanel ?? original.ControlPanel,
            Type = targetType,
            GroupOffsets = groupOffsets,
            PositionOffsets = positionOffsets,
            BoneOffsets = boneOffsets,
            UvOffsets = uvOffsets,
            MaterialOffsets = materialOffsets,
            FlipOffsets = flipOffsets,
            ImpulseOffsets = impulseOffsets,
        };
    }

    private static PmxMorph RemapSurvivingMorph(PmxMorph original, int oldIndex, int[] oldToNew)
    {
        if (original.Type == PmxMorphType.Group)
        {
            return new PmxMorph
            {
                Name = original.Name,
                EnglishName = original.EnglishName,
                ControlPanel = original.ControlPanel,
                Type = original.Type,
                GroupOffsets = RemapGroupOffsets(original.GroupOffsets, oldIndex, oldToNew, "groupOffsets"),
            };
        }

        if (original.Type == PmxMorphType.Flip)
        {
            return new PmxMorph
            {
                Name = original.Name,
                EnglishName = original.EnglishName,
                ControlPanel = original.ControlPanel,
                Type = original.Type,
                FlipOffsets = RemapGroupOffsets(original.FlipOffsets, oldIndex, oldToNew, "flipOffsets"),
            };
        }

        return PmxModelCloner.CloneMorph(original);
    }

    private static PmxMorph.GroupOffset[] RemapGroupOffsets(
        IReadOnlyList<PmxMorph.GroupOffset> offsets,
        int ownerOldIndex,
        int[] oldToNew,
        string field)
    {
        if (offsets.Count == 0)
            return Array.Empty<PmxMorph.GroupOffset>();

        var remapped = new PmxMorph.GroupOffset[offsets.Count];
        for (int i = 0; i < offsets.Count; i++)
        {
            PmxMorph.GroupOffset item = offsets[i];
            if (item.MorphIndex < 0 || item.MorphIndex >= oldToNew.Length)
            {
                throw new ArgumentOutOfRangeException(
                    $"morphs[{ownerOldIndex}].{field}[{i}].MorphIndex",
                    item.MorphIndex,
                    "Group/Flip morph offset references an out-of-range morph index.");
            }

            int target = oldToNew[item.MorphIndex];
            if (target < 0)
            {
                throw new ArgumentException(
                    $"Cannot remove morph index {item.MorphIndex} while surviving morph {ownerOldIndex} references it in {field}[{i}].",
                    nameof(RemovedMorphIndices));
            }

            remapped[i] = new PmxMorph.GroupOffset(target, item.Weight);
        }

        return remapped;
    }

    private static void ValidateMorph(
        PmxMorph morph,
        int selfIndex,
        PmxModel source,
        int finalMorphCount,
        string prefix,
        bool requireNonWhitespaceName)
    {
        PmxStructureEditValidation.RequireValidText(morph.Name, prefix + ".Name", requireNonWhitespace: requireNonWhitespaceName);
        PmxStructureEditValidation.RequireValidText(morph.EnglishName, prefix + ".EnglishName", requireNonWhitespace: false);
        if (morph.ControlPanel > 4)
            throw new ArgumentOutOfRangeException(prefix + ".ControlPanel", morph.ControlPanel, "PMX morph control panel must be in [0, 4].");
        if (morph.Type is < PmxMorphType.Group or > PmxMorphType.Impulse)
            throw new ArgumentOutOfRangeException(prefix + ".Type", morph.Type, "Unknown PMX morph type.");
        if (!source.Header.IsVersion21 && morph.Type >= PmxMorphType.Flip)
            throw new ArgumentException($"{prefix}.Type ({morph.Type}) requires PMX 2.1.", prefix + ".Type");

        bool isUv = IsUvType(morph.Type);
        RequireNullOrEmptyUnless(morph.Type == PmxMorphType.Group, morph.GroupOffsets, prefix + ".GroupOffsets");
        RequireNullOrEmptyUnless(morph.Type == PmxMorphType.Position, morph.PositionOffsets, prefix + ".PositionOffsets");
        RequireNullOrEmptyUnless(morph.Type == PmxMorphType.Bone, morph.BoneOffsets, prefix + ".BoneOffsets");
        RequireNullOrEmptyUnless(isUv, morph.UvOffsets, prefix + ".UvOffsets");
        RequireNullOrEmptyUnless(morph.Type == PmxMorphType.Material, morph.MaterialOffsets, prefix + ".MaterialOffsets");
        RequireNullOrEmptyUnless(morph.Type == PmxMorphType.Flip, morph.FlipOffsets, prefix + ".FlipOffsets");
        RequireNullOrEmptyUnless(morph.Type == PmxMorphType.Impulse, morph.ImpulseOffsets, prefix + ".ImpulseOffsets");

        switch (morph.Type)
        {
            case PmxMorphType.Position:
                for (int i = 0; i < morph.PositionOffsets.Count; i++)
                {
                    var offset = morph.PositionOffsets[i];
                    PmxStructureEditValidation.RequireIndexInRange(offset.VertexIndex, source.Vertices.Count, $"{prefix}.PositionOffsets[{i}].VertexIndex");
                    PmxStructureEditValidation.RequireFinite(offset.Position, $"{prefix}.PositionOffsets[{i}].Position");
                }

                break;

            case PmxMorphType.Bone:
                for (int i = 0; i < morph.BoneOffsets.Count; i++)
                {
                    var offset = morph.BoneOffsets[i];
                    PmxStructureEditValidation.RequireIndexInRange(offset.BoneIndex, source.Bones.Count, $"{prefix}.BoneOffsets[{i}].BoneIndex");
                    PmxStructureEditValidation.RequireFinite(offset.Position, $"{prefix}.BoneOffsets[{i}].Position");
                    PmxStructureEditValidation.RequireFinite(offset.Rotation, $"{prefix}.BoneOffsets[{i}].Rotation");
                }

                break;

            case PmxMorphType.Material:
                for (int i = 0; i < morph.MaterialOffsets.Count; i++)
                {
                    var offset = morph.MaterialOffsets[i];
                    string itemField = $"{prefix}.MaterialOffsets[{i}]";
                    PmxStructureEditValidation.RequireIndexInRange(offset.MaterialIndex, source.Materials.Count, itemField + ".MaterialIndex", allowNone: true);
                    if (offset.Operation is not (PmxMaterialMorphOperation.Multiply or PmxMaterialMorphOperation.Add))
                        throw new ArgumentOutOfRangeException(itemField + ".Operation", offset.Operation, "Unknown material morph operation.");
                    PmxStructureEditValidation.RequireFinite(offset.Diffuse, itemField + ".Diffuse");
                    PmxStructureEditValidation.RequireFinite(offset.Specular, itemField + ".Specular");
                    PmxStructureEditValidation.RequireFinite(offset.SpecularPower, itemField + ".SpecularPower");
                    PmxStructureEditValidation.RequireFinite(offset.Ambient, itemField + ".Ambient");
                    PmxStructureEditValidation.RequireFinite(offset.EdgeColor, itemField + ".EdgeColor");
                    PmxStructureEditValidation.RequireFinite(offset.EdgeSize, itemField + ".EdgeSize");
                    PmxStructureEditValidation.RequireFinite(offset.TextureFactor, itemField + ".TextureFactor");
                    PmxStructureEditValidation.RequireFinite(offset.SphereTextureFactor, itemField + ".SphereTextureFactor");
                    PmxStructureEditValidation.RequireFinite(offset.ToonTextureFactor, itemField + ".ToonTextureFactor");
                }

                break;

            case PmxMorphType.Group:
                ValidateGroupLikeOffsets(morph.GroupOffsets, selfIndex, finalMorphCount, prefix + ".GroupOffsets");
                break;

            case PmxMorphType.Flip:
                ValidateGroupLikeOffsets(morph.FlipOffsets, selfIndex, finalMorphCount, prefix + ".FlipOffsets");
                break;

            case >= PmxMorphType.Uv and <= PmxMorphType.AdditionalUv4:
                int channel = (int)morph.Type - (int)PmxMorphType.Uv;
                if (channel > source.Header.AdditionalUvCount)
                    throw new ArgumentException($"{prefix}.Type references undeclared additional UV channel {channel}.", prefix + ".Type");
                for (int i = 0; i < morph.UvOffsets.Count; i++)
                {
                    var offset = morph.UvOffsets[i];
                    PmxStructureEditValidation.RequireIndexInRange(offset.VertexIndex, source.Vertices.Count, $"{prefix}.UvOffsets[{i}].VertexIndex");
                    PmxStructureEditValidation.RequireFinite(offset.Uv, $"{prefix}.UvOffsets[{i}].Uv");
                }

                break;

            case PmxMorphType.Impulse:
                for (int i = 0; i < morph.ImpulseOffsets.Count; i++)
                {
                    var offset = morph.ImpulseOffsets[i];
                    string itemField = $"{prefix}.ImpulseOffsets[{i}]";
                    PmxStructureEditValidation.RequireIndexInRange(offset.RigidBodyIndex, source.RigidBodies.Count, itemField + ".RigidBodyIndex");
                    PmxStructureEditValidation.RequireFinite(offset.TranslationVelocity, itemField + ".TranslationVelocity");
                    PmxStructureEditValidation.RequireFinite(offset.RotationTorque, itemField + ".RotationTorque");
                }

                break;
        }
    }

    private static void ValidateGroupLikeOffsets(
        IReadOnlyList<PmxMorph.GroupOffset> offsets,
        int selfIndex,
        int finalMorphCount,
        string prefix)
    {
        for (int i = 0; i < offsets.Count; i++)
        {
            var offset = offsets[i];
            PmxStructureEditValidation.RequireIndexInRange(offset.MorphIndex, finalMorphCount, $"{prefix}[{i}].MorphIndex");
            if (offset.MorphIndex == selfIndex)
                throw new ArgumentException($"{prefix}[{i}].MorphIndex cannot reference itself ({selfIndex}).", prefix);
            PmxStructureEditValidation.RequireFinite(offset.Weight, $"{prefix}[{i}].Weight");
        }
    }

    private static void ValidateMorphCycles(PmxMorph[] morphs)
    {
        PmxStructureEditValidation.RequireNoDirectedCycle(
            morphs.Length,
            i =>
            {
                PmxMorph m = morphs[i];
                if (m.Type == PmxMorphType.Group)
                    return m.GroupOffsets.Select(x => x.MorphIndex);
                if (m.Type == PmxMorphType.Flip)
                    return m.FlipOffsets.Select(x => x.MorphIndex);
                return Array.Empty<int>();
            },
            "morph group/flip hierarchy");
    }

    private static PmxDisplayFrame[] RemapDisplayFrames(IReadOnlyList<PmxDisplayFrame> sourceFrames, int[] oldToNew)
    {
        var result = new PmxDisplayFrame[sourceFrames.Count];
        for (int i = 0; i < sourceFrames.Count; i++)
        {
            PmxDisplayFrame frame = sourceFrames[i];
            var targets = new List<PmxDisplayTarget>(frame.Targets.Count);
            for (int j = 0; j < frame.Targets.Count; j++)
            {
                PmxDisplayTarget target = frame.Targets[j];
                if (target.Type == PmxDisplayTargetType.Morph)
                {
                    if (target.Index >= 0 && target.Index < oldToNew.Length)
                    {
                        int remapped = oldToNew[target.Index];
                        if (remapped >= 0)
                            targets.Add(new PmxDisplayTarget(PmxDisplayTargetType.Morph, remapped));
                    }
                    else if (target.Index == -1)
                    {
                        targets.Add(target);
                    }
                }
                else
                {
                    targets.Add(target);
                }
            }

            result[i] = new PmxDisplayFrame
            {
                Name = frame.Name,
                EnglishName = frame.EnglishName,
                Type = frame.Type,
                Targets = targets.Count == 0 ? Array.Empty<PmxDisplayTarget>() : targets.ToArray(),
            };
        }

        return result;
    }

    private static bool IsUvType(PmxMorphType type)
        => type is >= PmxMorphType.Uv and <= PmxMorphType.AdditionalUv4;

    private static void RequireNullOrEmptyUnless<T>(bool allowed, IReadOnlyList<T>? list, string field)
    {
        if (list is null)
            throw new ArgumentException($"{field} must not be null.", field);
        if (!allowed && list.Count > 0)
            throw new ArgumentException($"{field} must be empty for this morph type.", field);
    }
}
