// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Formats.Pmx.Editing;

/// <summary>
/// Non-destructive property edits targeting an existing PMX rigid body by source index.
/// Unspecified (<see langword="null"/>) properties retain the source rigid body's values.
/// </summary>
public sealed record PmxRigidBodyChange
{
    public required int RigidBodyIndex { get; init; }

    public string? Name { get; init; }

    public string? EnglishName { get; init; }

    public int? BoneIndex { get; init; }

    public byte? Group { get; init; }

    public ushort? CollisionGroup { get; init; }

    public PmxRigidBodyShape? Shape { get; init; }

    public Vector3? ShapeSize { get; init; }

    public Vector3? Translation { get; init; }

    public Vector3? Rotation { get; init; }

    public float? Mass { get; init; }

    public float? TranslationDamping { get; init; }

    public float? RotationDamping { get; init; }

    public float? Repulsion { get; init; }

    public float? Friction { get; init; }

    public PmxRigidBodyOperation? Operation { get; init; }
}

/// <summary>
/// Non-destructive property edits targeting an existing PMX joint by source index.
/// When <see cref="PmxPhysicsEditPatch.RemovedRigidBodyIndices"/> is also used, explicitly supplied
/// <see cref="RigidBodyAIndex"/> / <see cref="RigidBodyBIndex"/> values use post-edit rigid body indices.
/// </summary>
public sealed record PmxJointChange
{
    public required int JointIndex { get; init; }

    public string? Name { get; init; }

    public string? EnglishName { get; init; }

    public PmxJointType? Type { get; init; }

    public int? RigidBodyAIndex { get; init; }

    public int? RigidBodyBIndex { get; init; }

    public Vector3? Translation { get; init; }

    public Vector3? Rotation { get; init; }

    public Vector3? TranslationLowerLimit { get; init; }

    public Vector3? TranslationUpperLimit { get; init; }

    public Vector3? RotationLowerLimit { get; init; }

    public Vector3? RotationUpperLimit { get; init; }

    public Vector3? SpringTranslationFactor { get; init; }

    public Vector3? SpringRotationFactor { get; init; }
}

/// <summary>
/// Immutable structural patch for PMX rigid bodies and joints: validates bound bone indices,
/// rigid body endpoints, finite physical parameters, limit ordering, PMX 2.0/2.1 compatibility,
/// and remaps or rejects dangling references on rigid body removal.
/// </summary>
public sealed record PmxPhysicsEditPatch : IPmxStructurePatch
{
    public IReadOnlyList<PmxRigidBodyChange> RigidBodyChanges { get; init; } = Array.Empty<PmxRigidBodyChange>();

    public IReadOnlyList<PmxRigidBody> AddedRigidBodies { get; init; } = Array.Empty<PmxRigidBody>();

    public IReadOnlyList<int> RemovedRigidBodyIndices { get; init; } = Array.Empty<int>();

    public IReadOnlyList<PmxJointChange> JointChanges { get; init; } = Array.Empty<PmxJointChange>();

    public IReadOnlyList<PmxJoint> AddedJoints { get; init; } = Array.Empty<PmxJoint>();

    public IReadOnlyList<int> RemovedJointIndices { get; init; } = Array.Empty<int>();

    public bool IsEmpty => RigidBodyChanges.Count == 0
        && AddedRigidBodies.Count == 0
        && RemovedRigidBodyIndices.Count == 0
        && JointChanges.Count == 0
        && AddedJoints.Count == 0
        && RemovedJointIndices.Count == 0;

    public void Validate(PmxModel source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _ = BuildFinalSections(source);
    }

    public PmxModel Apply(PmxModel source)
    {
        ArgumentNullException.ThrowIfNull(source);
        FinalPhysicsSections sections = BuildFinalSections(source);
        PmxHeader updatedHeader = PmxStructureEditValidation.WidenHeaderIndexSizes(
            source.Header,
            rigidBodyCount: sections.RigidBodies.Length);
        return PmxStructureEditValidation.CloneModel(
            source,
            header: updatedHeader,
            morphs: sections.Morphs,
            rigidBodies: sections.RigidBodies,
            joints: sections.Joints,
            softBodies: sections.SoftBodies);
    }

    private FinalPhysicsSections BuildFinalSections(PmxModel source)
    {
        if (RigidBodyChanges is null)
            throw new ArgumentException("RigidBodyChanges must not be null.", nameof(RigidBodyChanges));
        if (AddedRigidBodies is null)
            throw new ArgumentException("AddedRigidBodies must not be null.", nameof(AddedRigidBodies));
        if (RemovedRigidBodyIndices is null)
            throw new ArgumentException("RemovedRigidBodyIndices must not be null.", nameof(RemovedRigidBodyIndices));
        if (JointChanges is null)
            throw new ArgumentException("JointChanges must not be null.", nameof(JointChanges));
        if (AddedJoints is null)
            throw new ArgumentException("AddedJoints must not be null.", nameof(AddedJoints));
        if (RemovedJointIndices is null)
            throw new ArgumentException("RemovedJointIndices must not be null.", nameof(RemovedJointIndices));

        int sourceRbCount = source.RigidBodies.Count;
        var removedRbSet = new HashSet<int>(RemovedRigidBodyIndices.Count);
        for (int i = 0; i < RemovedRigidBodyIndices.Count; i++)
        {
            int idx = RemovedRigidBodyIndices[i];
            PmxStructureEditValidation.RequireIndexInRange(idx, sourceRbCount, $"RemovedRigidBodyIndices[{i}]");
            if (!removedRbSet.Add(idx))
                throw new ArgumentException($"Duplicate rigid body removal index {idx}.", nameof(RemovedRigidBodyIndices));
        }

        var rbChangesByOldIndex = new Dictionary<int, PmxRigidBodyChange>(RigidBodyChanges.Count);
        for (int i = 0; i < RigidBodyChanges.Count; i++)
        {
            PmxRigidBodyChange change = RigidBodyChanges[i]
                ?? throw new ArgumentException($"RigidBodyChanges[{i}] must not be null.", nameof(RigidBodyChanges));
            PmxStructureEditValidation.RequireIndexInRange(change.RigidBodyIndex, sourceRbCount, $"RigidBodyChanges[{i}].RigidBodyIndex");
            if (removedRbSet.Contains(change.RigidBodyIndex))
                throw new ArgumentException($"Rigid body index {change.RigidBodyIndex} cannot be both changed and removed.", nameof(RigidBodyChanges));
            if (!rbChangesByOldIndex.TryAdd(change.RigidBodyIndex, change))
                throw new ArgumentException($"Duplicate rigid body change targeting index {change.RigidBodyIndex}.", nameof(RigidBodyChanges));
        }

        var rbOldToNew = new int[sourceRbCount];
        int survivingRbCount = 0;
        for (int i = 0; i < sourceRbCount; i++)
            rbOldToNew[i] = removedRbSet.Contains(i) ? -1 : survivingRbCount++;

        int finalRbCount = checked(survivingRbCount + AddedRigidBodies.Count);
        var finalRigidBodies = new PmxRigidBody[finalRbCount];

        for (int oldIndex = 0; oldIndex < sourceRbCount; oldIndex++)
        {
            int newIndex = rbOldToNew[oldIndex];
            if (newIndex < 0)
                continue;

            PmxRigidBody current = source.RigidBodies[oldIndex];
            if (rbChangesByOldIndex.TryGetValue(oldIndex, out PmxRigidBodyChange? change))
            {
                PmxRigidBody updated = ApplyRigidBodyChange(current, change);
                ValidateRigidBody(updated, source.Bones.Count, $"rigidBodies[{newIndex}]", requireNonWhitespaceName: change.Name is not null);
                finalRigidBodies[newIndex] = updated;
            }
            else
            {
                finalRigidBodies[newIndex] = PmxStructureEditValidation.CloneRigidBody(current);
            }
        }

        for (int i = 0; i < AddedRigidBodies.Count; i++)
        {
            PmxRigidBody added = AddedRigidBodies[i]
                ?? throw new ArgumentException($"AddedRigidBodies[{i}] must not be null.", nameof(AddedRigidBodies));
            ValidateRigidBody(added, source.Bones.Count, $"AddedRigidBodies[{i}]", requireNonWhitespaceName: true);
            finalRigidBodies[survivingRbCount + i] = PmxStructureEditValidation.CloneRigidBody(added);
        }

        int sourceJointCount = source.Joints.Count;
        var removedJointSet = new HashSet<int>(RemovedJointIndices.Count);
        for (int i = 0; i < RemovedJointIndices.Count; i++)
        {
            int idx = RemovedJointIndices[i];
            PmxStructureEditValidation.RequireIndexInRange(idx, sourceJointCount, $"RemovedJointIndices[{i}]");
            if (!removedJointSet.Add(idx))
                throw new ArgumentException($"Duplicate joint removal index {idx}.", nameof(RemovedJointIndices));
        }

        var jointChangesByOldIndex = new Dictionary<int, PmxJointChange>(JointChanges.Count);
        for (int i = 0; i < JointChanges.Count; i++)
        {
            PmxJointChange change = JointChanges[i]
                ?? throw new ArgumentException($"JointChanges[{i}] must not be null.", nameof(JointChanges));
            PmxStructureEditValidation.RequireIndexInRange(change.JointIndex, sourceJointCount, $"JointChanges[{i}].JointIndex");
            if (removedJointSet.Contains(change.JointIndex))
                throw new ArgumentException($"Joint index {change.JointIndex} cannot be both changed and removed.", nameof(JointChanges));
            if (!jointChangesByOldIndex.TryAdd(change.JointIndex, change))
                throw new ArgumentException($"Duplicate joint change targeting index {change.JointIndex}.", nameof(JointChanges));
        }

        int survivingJointCount = sourceJointCount - removedJointSet.Count;
        int finalJointCount = checked(survivingJointCount + AddedJoints.Count);
        var finalJoints = new PmxJoint[finalJointCount];
        int jointCursor = 0;

        for (int oldIndex = 0; oldIndex < sourceJointCount; oldIndex++)
        {
            if (removedJointSet.Contains(oldIndex))
                continue;

            PmxJoint current = source.Joints[oldIndex];
            if (jointChangesByOldIndex.TryGetValue(oldIndex, out PmxJointChange? change))
            {
                int rbA = change.RigidBodyAIndex ?? RemapRigidBodyIndex(current.RigidBodyAIndex, rbOldToNew, $"joints[{oldIndex}].RigidBodyAIndex");
                int rbB = change.RigidBodyBIndex ?? RemapRigidBodyIndex(current.RigidBodyBIndex, rbOldToNew, $"joints[{oldIndex}].RigidBodyBIndex");
                PmxJoint updated = ApplyJointChange(current, change, rbA, rbB);
                ValidateJoint(updated, finalRbCount, source.Header.IsVersion21, $"joints[{jointCursor}]", requireNonWhitespaceName: change.Name is not null);
                finalJoints[jointCursor++] = updated;
            }
            else
            {
                int rbA = RemapRigidBodyIndex(current.RigidBodyAIndex, rbOldToNew, $"joints[{oldIndex}].RigidBodyAIndex");
                int rbB = RemapRigidBodyIndex(current.RigidBodyBIndex, rbOldToNew, $"joints[{oldIndex}].RigidBodyBIndex");
                finalJoints[jointCursor++] = new PmxJoint
                {
                    Name = current.Name,
                    EnglishName = current.EnglishName,
                    Type = current.Type,
                    RigidBodyAIndex = rbA,
                    RigidBodyBIndex = rbB,
                    Translation = current.Translation,
                    Rotation = current.Rotation,
                    TranslationLowerLimit = current.TranslationLowerLimit,
                    TranslationUpperLimit = current.TranslationUpperLimit,
                    RotationLowerLimit = current.RotationLowerLimit,
                    RotationUpperLimit = current.RotationUpperLimit,
                    SpringTranslationFactor = current.SpringTranslationFactor,
                    SpringRotationFactor = current.SpringRotationFactor,
                };
            }
        }

        for (int i = 0; i < AddedJoints.Count; i++)
        {
            PmxJoint added = AddedJoints[i]
                ?? throw new ArgumentException($"AddedJoints[{i}] must not be null.", nameof(AddedJoints));
            ValidateJoint(added, finalRbCount, source.Header.IsVersion21, $"AddedJoints[{i}]", requireNonWhitespaceName: true);
            finalJoints[jointCursor++] = PmxStructureEditValidation.CloneJoint(added);
        }

        IReadOnlyList<PmxMorph> finalMorphs = removedRbSet.Count == 0
            ? source.Morphs
            : RemapImpulseMorphs(source.Morphs, rbOldToNew);
        IReadOnlyList<PmxSoftBody> finalSoftBodies = removedRbSet.Count == 0
            ? source.SoftBodies
            : RemapSoftBodyAnchors(source.SoftBodies, rbOldToNew);

        return new FinalPhysicsSections(finalRigidBodies, finalJoints, finalMorphs, finalSoftBodies);
    }

    private static PmxRigidBody ApplyRigidBodyChange(PmxRigidBody current, PmxRigidBodyChange change) => new()
    {
        Name = change.Name ?? current.Name,
        EnglishName = change.EnglishName ?? current.EnglishName,
        BoneIndex = change.BoneIndex ?? current.BoneIndex,
        Group = change.Group ?? current.Group,
        CollisionGroup = change.CollisionGroup ?? current.CollisionGroup,
        Shape = change.Shape ?? current.Shape,
        ShapeSize = change.ShapeSize ?? current.ShapeSize,
        Translation = change.Translation ?? current.Translation,
        Rotation = change.Rotation ?? current.Rotation,
        Mass = change.Mass ?? current.Mass,
        TranslationDamping = change.TranslationDamping ?? current.TranslationDamping,
        RotationDamping = change.RotationDamping ?? current.RotationDamping,
        Repulsion = change.Repulsion ?? current.Repulsion,
        Friction = change.Friction ?? current.Friction,
        Operation = change.Operation ?? current.Operation,
    };

    private static PmxJoint ApplyJointChange(PmxJoint current, PmxJointChange change, int rbA, int rbB) => new()
    {
        Name = change.Name ?? current.Name,
        EnglishName = change.EnglishName ?? current.EnglishName,
        Type = change.Type ?? current.Type,
        RigidBodyAIndex = rbA,
        RigidBodyBIndex = rbB,
        Translation = change.Translation ?? current.Translation,
        Rotation = change.Rotation ?? current.Rotation,
        TranslationLowerLimit = change.TranslationLowerLimit ?? current.TranslationLowerLimit,
        TranslationUpperLimit = change.TranslationUpperLimit ?? current.TranslationUpperLimit,
        RotationLowerLimit = change.RotationLowerLimit ?? current.RotationLowerLimit,
        RotationUpperLimit = change.RotationUpperLimit ?? current.RotationUpperLimit,
        SpringTranslationFactor = change.SpringTranslationFactor ?? current.SpringTranslationFactor,
        SpringRotationFactor = change.SpringRotationFactor ?? current.SpringRotationFactor,
    };

    private static void ValidateRigidBody(
        PmxRigidBody rb,
        int boneCount,
        string prefix,
        bool requireNonWhitespaceName)
    {
        PmxStructureEditValidation.RequireValidText(rb.Name, prefix + ".Name", requireNonWhitespace: requireNonWhitespaceName);
        PmxStructureEditValidation.RequireValidText(rb.EnglishName, prefix + ".EnglishName", requireNonWhitespace: false);
        PmxStructureEditValidation.RequireIndexInRange(rb.BoneIndex, boneCount, prefix + ".BoneIndex", allowNone: true);
        if (rb.Group > 15)
            throw new ArgumentOutOfRangeException(prefix + ".Group", rb.Group, "PMX rigid body group must be in [0, 15].");
        if (rb.Shape is < PmxRigidBodyShape.Sphere or > PmxRigidBodyShape.Capsule)
            throw new ArgumentOutOfRangeException(prefix + ".Shape", rb.Shape, "Unknown PMX rigid body shape.");
        if (rb.Operation is < PmxRigidBodyOperation.Static or > PmxRigidBodyOperation.DynamicAndBoneMerge)
            throw new ArgumentOutOfRangeException(prefix + ".Operation", rb.Operation, "Unknown PMX rigid body operation.");

        PmxStructureEditValidation.RequireFinite(rb.ShapeSize, prefix + ".ShapeSize");
        switch (rb.Shape)
        {
            case PmxRigidBodyShape.Sphere:
                PmxStructureEditValidation.RequirePositiveFinite(rb.ShapeSize.X, prefix + ".ShapeSize.X");
                PmxStructureEditValidation.RequireNonNegativeFinite(rb.ShapeSize.Y, prefix + ".ShapeSize.Y");
                PmxStructureEditValidation.RequireNonNegativeFinite(rb.ShapeSize.Z, prefix + ".ShapeSize.Z");
                break;

            case PmxRigidBodyShape.Box:
                PmxStructureEditValidation.RequirePositiveFinite(rb.ShapeSize.X, prefix + ".ShapeSize.X");
                PmxStructureEditValidation.RequirePositiveFinite(rb.ShapeSize.Y, prefix + ".ShapeSize.Y");
                PmxStructureEditValidation.RequirePositiveFinite(rb.ShapeSize.Z, prefix + ".ShapeSize.Z");
                break;

            case PmxRigidBodyShape.Capsule:
                PmxStructureEditValidation.RequirePositiveFinite(rb.ShapeSize.X, prefix + ".ShapeSize.X");
                PmxStructureEditValidation.RequireNonNegativeFinite(rb.ShapeSize.Y, prefix + ".ShapeSize.Y");
                PmxStructureEditValidation.RequireNonNegativeFinite(rb.ShapeSize.Z, prefix + ".ShapeSize.Z");
                break;
        }

        PmxStructureEditValidation.RequireFinite(rb.Translation, prefix + ".Translation");
        PmxStructureEditValidation.RequireFinite(rb.Rotation, prefix + ".Rotation");
        PmxStructureEditValidation.RequireNonNegativeFinite(rb.Mass, prefix + ".Mass");
        PmxStructureEditValidation.RequireNonNegativeFinite(rb.TranslationDamping, prefix + ".TranslationDamping");
        PmxStructureEditValidation.RequireNonNegativeFinite(rb.RotationDamping, prefix + ".RotationDamping");
        PmxStructureEditValidation.RequireNonNegativeFinite(rb.Repulsion, prefix + ".Repulsion");
        PmxStructureEditValidation.RequireNonNegativeFinite(rb.Friction, prefix + ".Friction");
    }

    private static void ValidateJoint(
        PmxJoint joint,
        int finalRigidBodyCount,
        bool isVersion21,
        string prefix,
        bool requireNonWhitespaceName)
    {
        PmxStructureEditValidation.RequireValidText(joint.Name, prefix + ".Name", requireNonWhitespace: requireNonWhitespaceName);
        PmxStructureEditValidation.RequireValidText(joint.EnglishName, prefix + ".EnglishName", requireNonWhitespace: false);
        if (joint.Type is < PmxJointType.SpringDof6 or > PmxJointType.Hinge)
            throw new ArgumentOutOfRangeException(prefix + ".Type", joint.Type, "Unknown PMX joint type.");
        if (!isVersion21 && joint.Type != PmxJointType.SpringDof6)
            throw new ArgumentException($"{prefix}.Type ({joint.Type}) requires PMX 2.1.", prefix + ".Type");

        PmxStructureEditValidation.RequireIndexInRange(joint.RigidBodyAIndex, finalRigidBodyCount, prefix + ".RigidBodyAIndex");
        PmxStructureEditValidation.RequireIndexInRange(joint.RigidBodyBIndex, finalRigidBodyCount, prefix + ".RigidBodyBIndex");
        if (joint.RigidBodyAIndex == joint.RigidBodyBIndex)
            throw new ArgumentException($"{prefix} cannot bind rigid body {joint.RigidBodyAIndex} to itself.", prefix);

        PmxStructureEditValidation.RequireFinite(joint.Translation, prefix + ".Translation");
        PmxStructureEditValidation.RequireFinite(joint.Rotation, prefix + ".Rotation");
        PmxStructureEditValidation.RequireRangeBounds(joint.TranslationLowerLimit, joint.TranslationUpperLimit, prefix + ".TranslationLimit");
        PmxStructureEditValidation.RequireRangeBounds(joint.RotationLowerLimit, joint.RotationUpperLimit, prefix + ".RotationLimit");
        PmxStructureEditValidation.RequireNonNegativeFinite(joint.SpringTranslationFactor, prefix + ".SpringTranslationFactor");
        PmxStructureEditValidation.RequireNonNegativeFinite(joint.SpringRotationFactor, prefix + ".SpringRotationFactor");
    }

    private static int RemapRigidBodyIndex(int oldIndex, int[] rbOldToNew, string field)
    {
        if (oldIndex == -1)
            return -1;
        if (oldIndex < 0 || oldIndex >= rbOldToNew.Length)
            throw new ArgumentOutOfRangeException(field, oldIndex, $"{field} references out-of-range rigid body {oldIndex}.");

        int mapped = rbOldToNew[oldIndex];
        if (mapped < 0)
            throw new ArgumentException($"Cannot remove rigid body {oldIndex} while {field} still references it.", nameof(RemovedRigidBodyIndices));
        return mapped;
    }

    private static PmxMorph[] RemapImpulseMorphs(IReadOnlyList<PmxMorph> morphs, int[] rbOldToNew)
    {
        var result = new PmxMorph[morphs.Count];
        for (int i = 0; i < morphs.Count; i++)
        {
            PmxMorph m = morphs[i];
            if (m.Type != PmxMorphType.Impulse || m.ImpulseOffsets.Count == 0)
            {
                result[i] = PmxStructureEditValidation.CloneMorph(m);
                continue;
            }

            var offsets = new PmxMorph.ImpulseOffset[m.ImpulseOffsets.Count];
            for (int j = 0; j < m.ImpulseOffsets.Count; j++)
            {
                PmxMorph.ImpulseOffset item = m.ImpulseOffsets[j];
                int mapped = RemapRigidBodyIndex(item.RigidBodyIndex, rbOldToNew, $"morphs[{i}].ImpulseOffsets[{j}].RigidBodyIndex");
                offsets[j] = item with { RigidBodyIndex = mapped };
            }

            result[i] = new PmxMorph
            {
                Name = m.Name,
                EnglishName = m.EnglishName,
                ControlPanel = m.ControlPanel,
                Type = m.Type,
                ImpulseOffsets = offsets,
            };
        }

        return result;
    }

    private static PmxSoftBody[] RemapSoftBodyAnchors(IReadOnlyList<PmxSoftBody> softBodies, int[] rbOldToNew)
    {
        var result = new PmxSoftBody[softBodies.Count];
        for (int i = 0; i < softBodies.Count; i++)
        {
            PmxSoftBody sb = softBodies[i];
            if (sb.Anchors.Count == 0)
            {
                result[i] = PmxStructureEditValidation.CloneSoftBody(sb);
                continue;
            }

            var anchors = new PmxSoftBodyAnchor[sb.Anchors.Count];
            for (int j = 0; j < sb.Anchors.Count; j++)
            {
                PmxSoftBodyAnchor anchor = sb.Anchors[j];
                int mapped = RemapRigidBodyIndex(anchor.RigidBodyIndex, rbOldToNew, $"softBodies[{i}].Anchors[{j}].RigidBodyIndex");
                anchors[j] = anchor with { RigidBodyIndex = mapped };
            }

            result[i] = new PmxSoftBody
            {
                Name = sb.Name,
                EnglishName = sb.EnglishName,
                Type = sb.Type,
                MaterialIndex = sb.MaterialIndex,
                Group = sb.Group,
                CollisionGroup = sb.CollisionGroup,
                Flags = sb.Flags,
                BLinkLength = sb.BLinkLength,
                ClusterCount = sb.ClusterCount,
                TotalMass = sb.TotalMass,
                CollisionMargin = sb.CollisionMargin,
                AeroModel = sb.AeroModel,
                Config = sb.Config,
                ClusterConfig = sb.ClusterConfig,
                Iterations = sb.Iterations,
                MaterialConfig = sb.MaterialConfig,
                Anchors = anchors,
                PinVertexIndices = sb.PinVertexIndices.ToArray(),
            };
        }

        return result;
    }

    private readonly record struct FinalPhysicsSections(
        PmxRigidBody[] RigidBodies,
        PmxJoint[] Joints,
        IReadOnlyList<PmxMorph> Morphs,
        IReadOnlyList<PmxSoftBody> SoftBodies);
}
