// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Formats.Pmx.Editing;

/// <summary>Atomic update to a bone's display connection (position offset vs. target link bone).</summary>
public sealed record PmxBoneConnectionChange
{
    public bool UseLinkBone { get; }

    public Vector3 PositionOffset { get; }

    public int LinkBoneIndex { get; }

    private PmxBoneConnectionChange(bool useLinkBone, Vector3 positionOffset, int linkBoneIndex)
    {
        UseLinkBone = useLinkBone;
        PositionOffset = positionOffset;
        LinkBoneIndex = linkBoneIndex;
    }

    public static PmxBoneConnectionChange Offset(Vector3 positionOffset)
        => new(useLinkBone: false, positionOffset, linkBoneIndex: -1);

    public static PmxBoneConnectionChange LinkBone(int linkBoneIndex)
        => new(useLinkBone: true, positionOffset: default, linkBoneIndex);
}

/// <summary>Atomic update to a bone's append-transform (追加赋予) configuration.</summary>
public sealed record PmxBoneAppendChange
{
    public bool Enabled { get; }

    public int AppendBoneIndex { get; }

    public float AppendWeight { get; }

    public bool AppendRotate { get; }

    public bool AppendTranslate { get; }

    public bool AppendLocal { get; }

    private PmxBoneAppendChange(
        bool enabled,
        int appendBoneIndex,
        float appendWeight,
        bool appendRotate,
        bool appendTranslate,
        bool appendLocal)
    {
        Enabled = enabled;
        AppendBoneIndex = appendBoneIndex;
        AppendWeight = appendWeight;
        AppendRotate = appendRotate;
        AppendTranslate = appendTranslate;
        AppendLocal = appendLocal;
    }

    public static PmxBoneAppendChange Clear()
        => new(enabled: false, appendBoneIndex: -1, appendWeight: 0f, appendRotate: false, appendTranslate: false, appendLocal: false);

    public static PmxBoneAppendChange Set(
        int appendBoneIndex,
        float appendWeight,
        bool appendRotate = true,
        bool appendTranslate = false,
        bool appendLocal = false)
        => new(enabled: true, appendBoneIndex, appendWeight, appendRotate, appendTranslate, appendLocal);
}

/// <summary>Atomic update to a bone's IK solver configuration.</summary>
public sealed record PmxBoneIkChange
{
    public bool Enabled { get; }

    public int TargetBoneIndex { get; }

    public int IterationCount { get; }

    public float Limit { get; }

    public IReadOnlyList<PmxIkLink> Links { get; }

    private PmxBoneIkChange(
        bool enabled,
        int targetBoneIndex,
        int iterationCount,
        float limit,
        IReadOnlyList<PmxIkLink> links)
    {
        Enabled = enabled;
        TargetBoneIndex = targetBoneIndex;
        IterationCount = iterationCount;
        Limit = limit;
        Links = links;
    }

    public static PmxBoneIkChange Clear()
        => new(enabled: false, targetBoneIndex: -1, iterationCount: 0, limit: 0f, links: Array.Empty<PmxIkLink>());

    public static PmxBoneIkChange Set(
        int targetBoneIndex,
        int iterationCount,
        float limit,
        IReadOnlyList<PmxIkLink> links)
    {
        ArgumentNullException.ThrowIfNull(links);
        return new(enabled: true, targetBoneIndex, iterationCount, limit, links.ToArray());
    }
}

/// <summary>
/// Non-destructive property edits targeting a single existing PMX bone index.
/// Unspecified (<see langword="null"/>) properties retain the source bone's values.
/// </summary>
public sealed record PmxBoneChange
{
    public required int BoneIndex { get; init; }

    public string? Name { get; init; }

    public string? EnglishName { get; init; }

    public Vector3? Position { get; init; }

    public int? ParentIndex { get; init; }

    public int? DeformDepth { get; init; }

    public bool? DeformAfterPhysics { get; init; }

    public bool? AllowRotate { get; init; }

    public bool? AllowTranslate { get; init; }

    public bool? Visible { get; init; }

    public bool? AllowControl { get; init; }

    public PmxBoneConnectionChange? Connection { get; init; }

    public PmxBoneAppendChange? Append { get; init; }

    public PmxBoneIkChange? Ik { get; init; }
}

/// <summary>
/// Immutable structural patch for PMX bones: validates names, finite positions, non-negative deform depths,
/// conditional PMX fields, and rejects parent, append, and IK dependency cycles before producing a new <see cref="PmxModel"/>.
/// </summary>
public sealed record PmxBoneEditPatch : IPmxStructurePatch
{
    private const PmxBoneFlags AppendFlagMask =
        PmxBoneFlags.AppendRotate | PmxBoneFlags.AppendTranslate | PmxBoneFlags.AppendLocal;

    public IReadOnlyList<PmxBoneChange> BoneChanges { get; init; } = Array.Empty<PmxBoneChange>();

    public IReadOnlyList<PmxBone> AddedBones { get; init; } = Array.Empty<PmxBone>();

    public bool IsEmpty => BoneChanges.Count == 0 && AddedBones.Count == 0;

    public void Validate(PmxModel source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _ = BuildFinalBones(source);
    }

    public PmxModel Apply(PmxModel source)
    {
        ArgumentNullException.ThrowIfNull(source);
        PmxBone[] finalBones = BuildFinalBones(source);
        PmxHeader updatedHeader = PmxStructureEditValidation.WidenHeaderIndexSizes(
            source.Header,
            boneCount: finalBones.Length);
        return PmxStructureEditValidation.CloneModel(source, header: updatedHeader, bones: finalBones);
    }

    private PmxBone[] BuildFinalBones(PmxModel source)
    {
        if (BoneChanges is null)
            throw new ArgumentException("BoneChanges must not be null.", nameof(BoneChanges));
        if (AddedBones is null)
            throw new ArgumentException("AddedBones must not be null.", nameof(AddedBones));

        int sourceCount = source.Bones.Count;
        int finalCount = checked(sourceCount + AddedBones.Count);
        var changesByIndex = new Dictionary<int, PmxBoneChange>(BoneChanges.Count);
        var dependencyEditedBones = new HashSet<int>();

        for (int i = 0; i < BoneChanges.Count; i++)
        {
            PmxBoneChange change = BoneChanges[i]
                ?? throw new ArgumentException($"BoneChanges[{i}] must not be null.", nameof(BoneChanges));
            PmxStructureEditValidation.RequireIndexInRange(change.BoneIndex, sourceCount, $"BoneChanges[{i}].BoneIndex");
            if (!changesByIndex.TryAdd(change.BoneIndex, change))
                throw new ArgumentException($"Duplicate bone change targeting bone index {change.BoneIndex}.", nameof(BoneChanges));
            if (change.ParentIndex.HasValue || change.Append is not null || change.Ik is not null)
                dependencyEditedBones.Add(change.BoneIndex);
        }

        var result = new PmxBone[finalCount];
        for (int i = 0; i < sourceCount; i++)
        {
            PmxBone current = source.Bones[i];
            if (!changesByIndex.TryGetValue(i, out PmxBoneChange? change))
            {
                result[i] = PmxStructureEditValidation.CloneBone(current);
                continue;
            }

            result[i] = ApplyChange(current, change, i, finalCount);
        }

        for (int i = 0; i < AddedBones.Count; i++)
        {
            PmxBone added = AddedBones[i]
                ?? throw new ArgumentException($"AddedBones[{i}] must not be null.", nameof(AddedBones));
            int boneIndex = sourceCount + i;
            ValidateCompleteBone(added, boneIndex, finalCount, $"AddedBones[{i}]");
            result[boneIndex] = PmxStructureEditValidation.CloneBone(added);
            dependencyEditedBones.Add(boneIndex);
        }

        ValidateBoneDependencyGraphs(result, dependencyEditedBones);
        return result;
    }

    private static PmxBone ApplyChange(PmxBone current, PmxBoneChange change, int boneIndex, int finalCount)
    {
        string prefix = $"bones[{boneIndex}]";

        string name = current.Name;
        if (change.Name is not null)
        {
            PmxStructureEditValidation.RequireValidText(change.Name, prefix + ".Name", requireNonWhitespace: true);
            name = change.Name;
        }

        string englishName = current.EnglishName;
        if (change.EnglishName is not null)
        {
            PmxStructureEditValidation.RequireValidText(change.EnglishName, prefix + ".EnglishName", requireNonWhitespace: false);
            englishName = change.EnglishName;
        }

        Vector3 position = current.Position;
        if (change.Position.HasValue)
        {
            PmxStructureEditValidation.RequireFinite(change.Position.Value, prefix + ".Position");
            position = change.Position.Value;
        }

        int parentIndex = current.ParentIndex;
        if (change.ParentIndex.HasValue)
        {
            PmxStructureEditValidation.RequireIndexInRange(change.ParentIndex.Value, finalCount, prefix + ".ParentIndex", allowNone: true);
            if (change.ParentIndex.Value == boneIndex)
                throw new ArgumentException($"{prefix}.ParentIndex cannot reference itself ({boneIndex}).", prefix + ".ParentIndex");
            parentIndex = change.ParentIndex.Value;
        }

        int deformDepth = current.DeformDepth;
        if (change.DeformDepth.HasValue)
        {
            if (change.DeformDepth.Value < 0)
                throw new ArgumentOutOfRangeException(prefix + ".DeformDepth", change.DeformDepth.Value, "DeformDepth must be non-negative.");
            deformDepth = change.DeformDepth.Value;
        }

        PmxBoneFlags flags = current.Flags;
        flags = ApplyFlag(flags, PmxBoneFlags.DeformAfterPhysics, change.DeformAfterPhysics);
        flags = ApplyFlag(flags, PmxBoneFlags.AllowRotate, change.AllowRotate);
        flags = ApplyFlag(flags, PmxBoneFlags.AllowTranslate, change.AllowTranslate);
        flags = ApplyFlag(flags, PmxBoneFlags.Visible, change.Visible);
        flags = ApplyFlag(flags, PmxBoneFlags.AllowControl, change.AllowControl);

        Vector3 positionOffset = current.PositionOffset;
        int linkBoneIndex = current.LinkBoneIndex;
        if (change.Connection is not null)
        {
            if (change.Connection.UseLinkBone)
            {
                PmxStructureEditValidation.RequireIndexInRange(
                    change.Connection.LinkBoneIndex, finalCount, prefix + ".Connection.LinkBoneIndex", allowNone: true);
                if (change.Connection.LinkBoneIndex == boneIndex)
                    throw new ArgumentException($"{prefix}.Connection.LinkBoneIndex cannot reference itself ({boneIndex}).", prefix + ".Connection");
                flags |= PmxBoneFlags.TargetShowMode;
                positionOffset = default;
                linkBoneIndex = change.Connection.LinkBoneIndex;
            }
            else
            {
                PmxStructureEditValidation.RequireFinite(change.Connection.PositionOffset, prefix + ".Connection.PositionOffset");
                flags &= ~PmxBoneFlags.TargetShowMode;
                positionOffset = change.Connection.PositionOffset;
                linkBoneIndex = -1;
            }
        }

        int appendBoneIndex = current.AppendBoneIndex;
        float appendWeight = current.AppendWeight;
        if (change.Append is not null)
        {
            flags &= ~AppendFlagMask;
            if (change.Append.Enabled)
            {
                if (!change.Append.AppendRotate && !change.Append.AppendTranslate)
                    throw new ArgumentException($"{prefix}.Append must enable AppendRotate and/or AppendTranslate.", prefix + ".Append");
                PmxStructureEditValidation.RequireIndexInRange(change.Append.AppendBoneIndex, finalCount, prefix + ".Append.AppendBoneIndex");
                if (change.Append.AppendBoneIndex == boneIndex)
                    throw new ArgumentException($"{prefix}.Append.AppendBoneIndex cannot reference itself ({boneIndex}).", prefix + ".Append");
                PmxStructureEditValidation.RequireFinite(change.Append.AppendWeight, prefix + ".Append.AppendWeight");

                if (change.Append.AppendRotate) flags |= PmxBoneFlags.AppendRotate;
                if (change.Append.AppendTranslate) flags |= PmxBoneFlags.AppendTranslate;
                if (change.Append.AppendLocal) flags |= PmxBoneFlags.AppendLocal;
                appendBoneIndex = change.Append.AppendBoneIndex;
                appendWeight = change.Append.AppendWeight;
            }
            else
            {
                appendBoneIndex = -1;
                appendWeight = 0f;
            }
        }

        int ikTargetBoneIndex = current.IkTargetBoneIndex;
        int ikIterationCount = current.IkIterationCount;
        float ikLimit = current.IkLimit;
        IReadOnlyList<PmxIkLink> ikLinks = current.IkLinks.Count == 0 ? Array.Empty<PmxIkLink>() : current.IkLinks.ToArray();
        if (change.Ik is not null)
        {
            if (change.Ik.Enabled)
            {
                ValidateIkConfig(
                    boneIndex,
                    finalCount,
                    change.Ik.TargetBoneIndex,
                    change.Ik.IterationCount,
                    change.Ik.Limit,
                    change.Ik.Links,
                    prefix + ".Ik");
                flags |= PmxBoneFlags.Ik;
                ikTargetBoneIndex = change.Ik.TargetBoneIndex;
                ikIterationCount = change.Ik.IterationCount;
                ikLimit = change.Ik.Limit;
                ikLinks = change.Ik.Links.ToArray();
            }
            else
            {
                flags &= ~PmxBoneFlags.Ik;
                ikTargetBoneIndex = -1;
                ikIterationCount = 0;
                ikLimit = 0f;
                ikLinks = Array.Empty<PmxIkLink>();
            }
        }

        return new PmxBone
        {
            Name = name,
            EnglishName = englishName,
            Position = position,
            ParentIndex = parentIndex,
            DeformDepth = deformDepth,
            Flags = flags,
            PositionOffset = positionOffset,
            LinkBoneIndex = linkBoneIndex,
            AppendBoneIndex = appendBoneIndex,
            AppendWeight = appendWeight,
            FixedAxis = current.FixedAxis,
            LocalXAxis = current.LocalXAxis,
            LocalZAxis = current.LocalZAxis,
            ExternalParentKey = current.ExternalParentKey,
            IkTargetBoneIndex = ikTargetBoneIndex,
            IkIterationCount = ikIterationCount,
            IkLimit = ikLimit,
            IkLinks = ikLinks,
        };
    }

    private static void ValidateCompleteBone(PmxBone bone, int boneIndex, int finalCount, string prefix)
    {
        PmxStructureEditValidation.RequireValidText(bone.Name, prefix + ".Name", requireNonWhitespace: true);
        PmxStructureEditValidation.RequireValidText(bone.EnglishName, prefix + ".EnglishName", requireNonWhitespace: false);
        PmxStructureEditValidation.RequireFinite(bone.Position, prefix + ".Position");
        PmxStructureEditValidation.RequireIndexInRange(bone.ParentIndex, finalCount, prefix + ".ParentIndex", allowNone: true);
        if (bone.ParentIndex == boneIndex)
            throw new ArgumentException($"{prefix}.ParentIndex cannot reference itself ({boneIndex}).", prefix + ".ParentIndex");
        if (bone.DeformDepth < 0)
            throw new ArgumentOutOfRangeException(prefix + ".DeformDepth", bone.DeformDepth, "DeformDepth must be non-negative.");

        if ((bone.Flags & PmxBoneFlags.TargetShowMode) != 0)
        {
            if (bone.PositionOffset != default)
                throw new ArgumentException($"{prefix}.PositionOffset must be zero when TargetShowMode is set.", prefix);
            PmxStructureEditValidation.RequireIndexInRange(bone.LinkBoneIndex, finalCount, prefix + ".LinkBoneIndex", allowNone: true);
            if (bone.LinkBoneIndex == boneIndex)
                throw new ArgumentException($"{prefix}.LinkBoneIndex cannot reference itself ({boneIndex}).", prefix);
        }
        else
        {
            if (bone.LinkBoneIndex != -1)
                throw new ArgumentException($"{prefix}.LinkBoneIndex must be -1 when TargetShowMode is clear.", prefix);
            PmxStructureEditValidation.RequireFinite(bone.PositionOffset, prefix + ".PositionOffset");
        }

        if ((bone.Flags & (PmxBoneFlags.AppendRotate | PmxBoneFlags.AppendTranslate)) != 0)
        {
            PmxStructureEditValidation.RequireIndexInRange(bone.AppendBoneIndex, finalCount, prefix + ".AppendBoneIndex");
            if (bone.AppendBoneIndex == boneIndex)
                throw new ArgumentException($"{prefix}.AppendBoneIndex cannot reference itself ({boneIndex}).", prefix);
            PmxStructureEditValidation.RequireFinite(bone.AppendWeight, prefix + ".AppendWeight");
        }
        else if (bone.AppendBoneIndex != -1 || bone.AppendWeight != 0f)
        {
            throw new ArgumentException($"{prefix} has inactive append data without AppendRotate/AppendTranslate flags.", prefix);
        }

        if ((bone.Flags & PmxBoneFlags.FixedAxis) != 0)
            PmxStructureEditValidation.RequireFinite(bone.FixedAxis, prefix + ".FixedAxis");
        else if (bone.FixedAxis != default)
            throw new ArgumentException($"{prefix}.FixedAxis must be zero when FixedAxis flag is clear.", prefix);

        if ((bone.Flags & PmxBoneFlags.LocalAxis) != 0)
        {
            PmxStructureEditValidation.RequireFinite(bone.LocalXAxis, prefix + ".LocalXAxis");
            PmxStructureEditValidation.RequireFinite(bone.LocalZAxis, prefix + ".LocalZAxis");
        }
        else if (bone.LocalXAxis != default || bone.LocalZAxis != default)
        {
            throw new ArgumentException($"{prefix}.LocalXAxis/LocalZAxis must be zero when LocalAxis flag is clear.", prefix);
        }

        if ((bone.Flags & PmxBoneFlags.DeformOuterParent) == 0 && bone.ExternalParentKey != 0)
            throw new ArgumentException($"{prefix}.ExternalParentKey must be zero when DeformOuterParent flag is clear.", prefix);

        if ((bone.Flags & PmxBoneFlags.Ik) != 0)
        {
            ValidateIkConfig(boneIndex, finalCount, bone.IkTargetBoneIndex, bone.IkIterationCount, bone.IkLimit, bone.IkLinks, prefix + ".Ik");
        }
        else if (bone.IkTargetBoneIndex != -1 || bone.IkIterationCount != 0 || bone.IkLimit != 0f || bone.IkLinks.Count != 0)
        {
            throw new ArgumentException($"{prefix} has inactive IK data without Ik flag.", prefix);
        }
    }

    private static void ValidateIkConfig(
        int boneIndex,
        int finalCount,
        int targetBoneIndex,
        int iterationCount,
        float limit,
        IReadOnlyList<PmxIkLink> links,
        string prefix)
    {
        if (links is null)
            throw new ArgumentException($"{prefix}.Links must not be null.", prefix);
        PmxStructureEditValidation.RequireIndexInRange(targetBoneIndex, finalCount, prefix + ".TargetBoneIndex");
        if (targetBoneIndex == boneIndex)
            throw new ArgumentException($"{prefix}.TargetBoneIndex cannot reference the IK solver bone itself ({boneIndex}).", prefix);
        if (iterationCount < 0)
            throw new ArgumentOutOfRangeException(prefix + ".IterationCount", iterationCount, "IK iteration count must be non-negative.");
        PmxStructureEditValidation.RequireNonNegativeFinite(limit, prefix + ".Limit");

        var seenLinks = new HashSet<int>(links.Count);
        for (int i = 0; i < links.Count; i++)
        {
            PmxIkLink link = links[i];
            string linkField = $"{prefix}.Links[{i}]";
            PmxStructureEditValidation.RequireIndexInRange(link.BoneIndex, finalCount, linkField + ".BoneIndex");
            if (link.BoneIndex == boneIndex)
                throw new ArgumentException($"{linkField}.BoneIndex cannot reference the IK solver bone itself ({boneIndex}).", linkField);
            if (link.BoneIndex == targetBoneIndex)
                throw new ArgumentException($"{linkField}.BoneIndex cannot equal IkTargetBoneIndex ({targetBoneIndex}).", linkField);
            if (!seenLinks.Add(link.BoneIndex))
                throw new ArgumentException($"{linkField}.BoneIndex duplicates bone index {link.BoneIndex} in IK chain.", linkField);

            if (link.EnableLimit)
            {
                PmxStructureEditValidation.RequireRangeBounds(link.LimitMin, link.LimitMax, linkField + ".Limit");
            }
            else if (link.LimitMin != default || link.LimitMax != default)
            {
                throw new ArgumentException($"{linkField} inactive rotation limits must be zero when EnableLimit is false.", linkField);
            }
        }
    }

    private static void ValidateBoneDependencyGraphs(PmxBone[] bones, HashSet<int> dependencyEditedBones)
    {
        int count = bones.Length;

        PmxStructureEditValidation.RequireNoDirectedCycle(
            count,
            i => bones[i].ParentIndex >= 0 ? [bones[i].ParentIndex] : Array.Empty<int>(),
            "bone parent hierarchy");

        PmxStructureEditValidation.RequireNoDirectedCycle(
            count,
            i => HasActiveAppend(bones[i]) ? [bones[i].AppendBoneIndex] : Array.Empty<int>(),
            "bone append hierarchy");

        PmxStructureEditValidation.RequireNoDirectedCycle(
            count,
            i => EnumerateParentAndAppend(bones[i]),
            "bone parent/append transform graph");

        PmxStructureEditValidation.RequireNoDirectedCycle(
            count,
            i => EnumerateIkDrivenBones(bones[i]),
            "bone IK solver graph");

        if (dependencyEditedBones.Count == 0)
            return;

        // Verify that no edited/added IK solver (or IK solver whose parent/append ancestry was edited)
        // depends on its own IK target or IK links via parent/append transforms.
        for (int i = 0; i < count; i++)
        {
            PmxBone bone = bones[i];
            if ((bone.Flags & PmxBoneFlags.Ik) == 0)
                continue;

            var ancestors = CollectAncestors(bones, i);
            bool touchesEditedAncestry = dependencyEditedBones.Contains(i);
            if (!touchesEditedAncestry)
            {
                foreach (int ancestor in ancestors)
                {
                    if (dependencyEditedBones.Contains(ancestor))
                    {
                        touchesEditedAncestry = true;
                        break;
                    }
                }
            }

            if (!touchesEditedAncestry)
                continue;

            if (bone.IkTargetBoneIndex >= 0 && ancestors.Contains(bone.IkTargetBoneIndex))
            {
                throw new ArgumentException(
                    $"IK cycle detected: bone {i} depends on its own IK target bone {bone.IkTargetBoneIndex} via parent/append hierarchy.",
                    "bone IK/parent/append graph");
            }

            for (int j = 0; j < bone.IkLinks.Count; j++)
            {
                int linkBone = bone.IkLinks[j].BoneIndex;
                if (ancestors.Contains(linkBone))
                {
                    throw new ArgumentException(
                        $"IK cycle detected: bone {i} depends on its own IK link bone {linkBone} via parent/append hierarchy.",
                        "bone IK/parent/append graph");
                }
            }
        }
    }

    private static HashSet<int> CollectAncestors(PmxBone[] bones, int startIndex)
    {
        var visited = new HashSet<int>();
        var queue = new Queue<int>();
        queue.Enqueue(startIndex);
        while (queue.Count > 0)
        {
            int current = queue.Dequeue();
            foreach (int next in EnumerateParentAndAppend(bones[current]))
            {
                if (next >= 0 && next < bones.Length && visited.Add(next))
                    queue.Enqueue(next);
            }
        }

        return visited;
    }

    private static bool HasActiveAppend(PmxBone bone)
        => (bone.Flags & (PmxBoneFlags.AppendRotate | PmxBoneFlags.AppendTranslate)) != 0 && bone.AppendBoneIndex >= 0;

    private static IEnumerable<int> EnumerateParentAndAppend(PmxBone bone)
    {
        if (bone.ParentIndex >= 0)
            yield return bone.ParentIndex;
        if (HasActiveAppend(bone))
            yield return bone.AppendBoneIndex;
    }

    private static IEnumerable<int> EnumerateIkDrivenBones(PmxBone bone)
    {
        if ((bone.Flags & PmxBoneFlags.Ik) == 0)
            yield break;

        if (bone.IkTargetBoneIndex >= 0)
            yield return bone.IkTargetBoneIndex;
        for (int i = 0; i < bone.IkLinks.Count; i++)
        {
            if (bone.IkLinks[i].BoneIndex >= 0)
                yield return bone.IkLinks[i].BoneIndex;
        }
    }

    private static PmxBoneFlags ApplyFlag(PmxBoneFlags current, PmxBoneFlags bit, bool? value)
    {
        if (!value.HasValue)
            return current;
        return value.Value ? current | bit : current & ~bit;
    }
}
