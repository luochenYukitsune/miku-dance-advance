// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Numerics;

namespace Yukiori.Formats.Interchange;

/// <summary>
/// Bind-pose orientation description for a single humanoid bone.
/// All rotations are unit quaternions in the skeleton's coordinate space using Hamilton composition
/// (<c>world[child] = world[parent] * local[child]</c>, matching <see cref="Vector3.Transform(Vector3, Quaternion)"/>).
/// </summary>
public sealed record BoneBindPose
{
    /// <summary>Humanoid bone identifier.</summary>
    public HumanoidBoneId BoneId { get; }

    /// <summary>Optional parent humanoid bone in the skeleton hierarchy.</summary>
    public HumanoidBoneId? ParentBoneId { get; }

    /// <summary>
    /// Anatomical world rotation of this bone in bind pose relative to the canonical T-Pose
    /// (for example, <see cref="Quaternion.Identity"/> for a T-Pose limb, or a Z-axis drop rotation for an A-Pose arm).
    /// </summary>
    public Quaternion AnatomicalBindWorldRotation { get; }

    /// <summary>
    /// Accumulated node-local rest frame rotation in world space
    /// (<see cref="Quaternion.Identity"/> for world-aligned rigs such as MMD PMX and VRM 1.0 normalized rigs).
    /// </summary>
    public Quaternion LocalFrameBindWorldRotation { get; }

    public BoneBindPose(
        HumanoidBoneId boneId,
        HumanoidBoneId? parentBoneId,
        Quaternion anatomicalBindWorldRotation,
        Quaternion? localFrameBindWorldRotation = null)
    {
        if (!Enum.IsDefined(boneId))
            throw new ArgumentOutOfRangeException(nameof(boneId), boneId, "Unknown humanoid bone identifier.");

        if (parentBoneId.HasValue)
        {
            if (!Enum.IsDefined(parentBoneId.Value))
                throw new ArgumentOutOfRangeException(nameof(parentBoneId), parentBoneId.Value, "Unknown parent humanoid bone identifier.");
            if (parentBoneId.Value == boneId)
                throw new ArgumentException($"Bone '{boneId}' cannot be its own parent.", nameof(parentBoneId));
        }

        BoneId = boneId;
        ParentBoneId = parentBoneId;
        AnatomicalBindWorldRotation = CoordinateSystemTransform.NormalizeFiniteQuaternion(
            anatomicalBindWorldRotation,
            nameof(anatomicalBindWorldRotation));
        LocalFrameBindWorldRotation = localFrameBindWorldRotation.HasValue
            ? CoordinateSystemTransform.NormalizeFiniteQuaternion(
                localFrameBindWorldRotation.Value,
                nameof(localFrameBindWorldRotation))
            : Quaternion.Identity;
    }
}

/// <summary>
/// Immutable collection of bind-pose bone orientations for a humanoid skeleton.
/// </summary>
public sealed class SkeletonBindPose
{
    private readonly ReadOnlyDictionary<HumanoidBoneId, BoneBindPose> _bones;

    private SkeletonBindPose(Dictionary<HumanoidBoneId, BoneBindPose> bones)
    {
        _bones = new ReadOnlyDictionary<HumanoidBoneId, BoneBindPose>(bones);
    }

    /// <summary>All explicitly defined humanoid bone bind poses.</summary>
    public IReadOnlyDictionary<HumanoidBoneId, BoneBindPose> Bones => _bones;

    /// <summary>Returns the bind pose for <paramref name="boneId"/>, or an identity bind pose if unspecified.</summary>
    public BoneBindPose GetBoneOrDefault(HumanoidBoneId boneId) =>
        _bones.TryGetValue(boneId, out var pose)
            ? pose
            : new BoneBindPose(boneId, BindPoseNormalizer.GetCanonicalParent(boneId), Quaternion.Identity, Quaternion.Identity);

    /// <summary>
    /// Resolves the anatomical world bind rotation of the nearest present parent bone in this skeleton,
    /// or <see cref="Quaternion.Identity"/> if the bone is a root or has no present ancestor.
    /// </summary>
    public Quaternion GetParentAnatomicalBindWorldRotation(HumanoidBoneId boneId)
    {
        HumanoidBoneId? current = _bones.TryGetValue(boneId, out var pose)
            ? pose.ParentBoneId
            : BindPoseNormalizer.GetCanonicalParent(boneId);

        int guard = 0;
        while (current.HasValue && guard++ < 64)
        {
            if (_bones.TryGetValue(current.Value, out var parentPose))
                return parentPose.AnatomicalBindWorldRotation;

            current = BindPoseNormalizer.GetCanonicalParent(current.Value);
        }

        return Quaternion.Identity;
    }

    /// <summary>
    /// Creates a canonical T-Pose skeleton bind pose (all anatomical and local frame rotations are identity).
    /// </summary>
    public static SkeletonBindPose CreateTPose()
    {
        var map = new Dictionary<HumanoidBoneId, BoneBindPose>(HumanoidBoneRetargetMap.Default.Descriptors.Count);
        foreach (var descriptor in HumanoidBoneRetargetMap.Default.Descriptors)
        {
            map.Add(descriptor.BoneId, new BoneBindPose(
                descriptor.BoneId,
                BindPoseNormalizer.GetCanonicalParent(descriptor.BoneId),
                Quaternion.Identity,
                Quaternion.Identity));
        }

        return new SkeletonBindPose(map);
    }

    /// <summary>
    /// Creates a standard A-Pose skeleton bind pose in character-left = +X, up = +Y space
    /// (applicable to MMD left-handed and glTF/VRM 1.0 right-handed conventions).
    /// Positive <paramref name="armDropDegrees"/> lowers both arms downward from horizontal T-Pose;
    /// positive <paramref name="legSpreadDegrees"/> spreads both legs outward from vertical.
    /// </summary>
    public static SkeletonBindPose CreateAPose(float armDropDegrees = 35f, float legSpreadDegrees = 0f)
    {
        if (!float.IsFinite(armDropDegrees) || MathF.Abs(armDropDegrees) >= 90f)
            throw new ArgumentOutOfRangeException(nameof(armDropDegrees), armDropDegrees, "Arm drop angle must be finite and strictly within (-90, 90) degrees.");
        if (!float.IsFinite(legSpreadDegrees) || MathF.Abs(legSpreadDegrees) >= 90f)
            throw new ArgumentOutOfRangeException(nameof(legSpreadDegrees), legSpreadDegrees, "Leg spread angle must be finite and strictly within (-90, 90) degrees.");

        float armDropRad = armDropDegrees * (MathF.PI / 180f);
        float legSpreadRad = legSpreadDegrees * (MathF.PI / 180f);

        // In (+X = character-left, +Y = up), rotating +X by -theta around +Z lowers the left arm toward -Y,
        // and rotating -X by +theta around +Z lowers the right arm toward -Y.
        Quaternion leftArmRot = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -armDropRad);
        Quaternion rightArmRot = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, +armDropRad);

        // Rotating -Y by +phi around +Z moves the left leg toward +X; -phi moves the right leg toward -X.
        Quaternion leftLegRot = legSpreadRad == 0f ? Quaternion.Identity : Quaternion.CreateFromAxisAngle(Vector3.UnitZ, +legSpreadRad);
        Quaternion rightLegRot = legSpreadRad == 0f ? Quaternion.Identity : Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -legSpreadRad);

        var map = new Dictionary<HumanoidBoneId, BoneBindPose>(HumanoidBoneRetargetMap.Default.Descriptors.Count);
        foreach (var descriptor in HumanoidBoneRetargetMap.Default.Descriptors)
        {
            HumanoidBoneId id = descriptor.BoneId;
            Quaternion anatomical = GetPresetRotation(id, leftArmRot, rightArmRot, leftLegRot, rightLegRot);
            map.Add(id, new BoneBindPose(id, BindPoseNormalizer.GetCanonicalParent(id), anatomical, Quaternion.Identity));
        }

        return new SkeletonBindPose(map);
    }

    /// <summary>
    /// Estimates anatomical bind-pose world rotations from bind-pose joint positions in character-left = +X, up = +Y space,
    /// computing shortest-arc rotations from canonical T-Pose bone directions to the observed bone vectors.
    /// </summary>
    public static SkeletonBindPose CreateFromBonePositions(
        IReadOnlyDictionary<HumanoidBoneId, Vector3> bindPositions,
        IReadOnlyDictionary<HumanoidBoneId, Quaternion>? localFrameBindWorldRotations = null)
    {
        ArgumentNullException.ThrowIfNull(bindPositions);
        foreach (var (boneId, position) in bindPositions)
        {
            if (!Enum.IsDefined(boneId))
                throw new ArgumentOutOfRangeException(nameof(bindPositions), boneId, "Unknown humanoid bone identifier in bindPositions.");
            CoordinateSystemTransform.ValidateFinite(position, $"bindPositions[{boneId}]");
        }

        if (localFrameBindWorldRotations is not null)
        {
            foreach (var (boneId, frame) in localFrameBindWorldRotations)
            {
                if (!Enum.IsDefined(boneId))
                    throw new ArgumentOutOfRangeException(nameof(localFrameBindWorldRotations), boneId, "Unknown humanoid bone identifier in localFrameBindWorldRotations.");
                CoordinateSystemTransform.NormalizeFiniteQuaternion(frame, $"localFrameBindWorldRotations[{boneId}]");
            }
        }

        var anatomical = new Dictionary<HumanoidBoneId, Quaternion>();

        // Compute directional limb/torso bones from parent->child bind-pose vectors.
        foreach (var descriptor in HumanoidBoneRetargetMap.Default.Descriptors)
        {
            HumanoidBoneId id = descriptor.BoneId;
            if (!bindPositions.TryGetValue(id, out Vector3 origin))
                continue;

            if (TryGetReferenceDirectionAndChild(id, bindPositions, out Vector3 canonicalDir, out Vector3 childPos))
            {
                Vector3 actual = childPos - origin;
                if (actual.LengthSquared() > 1e-12f)
                {
                    anatomical[id] = BindPoseNormalizer.CreateShortestArcRotation(canonicalDir, actual);
                    continue;
                }
            }

            anatomical[id] = Quaternion.Identity;
        }

        // Propagate limb orientation to terminal hands/feet when child digits/toes are absent.
        PropagateLeafOrientationIfMissingChild(HumanoidBoneId.LeftHand, HumanoidBoneId.LeftLowerArm, bindPositions, anatomical);
        PropagateLeafOrientationIfMissingChild(HumanoidBoneId.RightHand, HumanoidBoneId.RightLowerArm, bindPositions, anatomical);
        PropagateLeafOrientationIfMissingChild(HumanoidBoneId.LeftFoot, HumanoidBoneId.LeftLowerLeg, bindPositions, anatomical);
        PropagateLeafOrientationIfMissingChild(HumanoidBoneId.RightFoot, HumanoidBoneId.RightLowerLeg, bindPositions, anatomical);

        // Propagate resolved hand/foot orientation along the canonical hierarchy to fingers and toes
        // so digits absent from bindPositions (or present only to orient the hand) do not fall back to Identity.
        foreach (var descriptor in HumanoidBoneRetargetMap.Default.Descriptors)
        {
            HumanoidBoneId id = descriptor.BoneId;
            if (!IsDigitOrToe(id))
                continue;

            HumanoidBoneId? parentId = BindPoseNormalizer.GetCanonicalParent(id);
            if (parentId.HasValue && anatomical.TryGetValue(parentId.Value, out var parentRot))
            {
                anatomical[id] = parentRot;
            }
        }

        var map = new Dictionary<HumanoidBoneId, BoneBindPose>(anatomical.Count);
        foreach (var descriptor in HumanoidBoneRetargetMap.Default.Descriptors)
        {
            HumanoidBoneId id = descriptor.BoneId;
            if (!anatomical.TryGetValue(id, out var anatomicalRot))
                continue;

            Quaternion? localFrame = localFrameBindWorldRotations is not null
                && localFrameBindWorldRotations.TryGetValue(id, out var frame)
                ? frame
                : null;

            map.Add(id, new BoneBindPose(
                id,
                BindPoseNormalizer.GetCanonicalParent(id),
                anatomicalRot,
                localFrame));
        }

        return new SkeletonBindPose(map);
    }

    /// <summary>Creates a custom skeleton bind pose from caller-supplied bone entries, validating acyclicity along the resolved parent chain.</summary>
    public static SkeletonBindPose CreateCustom(IEnumerable<BoneBindPose> bones)
    {
        ArgumentNullException.ThrowIfNull(bones);
        var map = new Dictionary<HumanoidBoneId, BoneBindPose>();
        foreach (var bone in bones)
        {
            ArgumentNullException.ThrowIfNull(bone);
            if (!map.TryAdd(bone.BoneId, bone))
                throw new ArgumentException($"Duplicate bind pose entry for bone '{bone.BoneId}'.", nameof(bones));
        }

        ValidateAcyclicParentChains(map, nameof(bones));
        return new SkeletonBindPose(map);
    }

    private static void ValidateAcyclicParentChains(
        Dictionary<HumanoidBoneId, BoneBindPose> map,
        string paramName)
    {
        var verifiedAcyclic = new HashSet<HumanoidBoneId>();
        var visiting = new HashSet<HumanoidBoneId>();

        foreach (HumanoidBoneId startBone in map.Keys)
        {
            if (verifiedAcyclic.Contains(startBone))
                continue;

            visiting.Clear();
            HumanoidBoneId? current = startBone;
            while (current.HasValue)
            {
                if (verifiedAcyclic.Contains(current.Value))
                    break;

                if (!visiting.Add(current.Value))
                {
                    throw new ArgumentException(
                        $"Cyclic parent hierarchy detected involving bone '{current.Value}' (starting from '{startBone}').",
                        paramName);
                }

                current = map.TryGetValue(current.Value, out var pose)
                    ? pose.ParentBoneId
                    : BindPoseNormalizer.GetCanonicalParent(current.Value);
            }

            foreach (HumanoidBoneId visited in visiting)
                verifiedAcyclic.Add(visited);
        }
    }

    private static bool IsDigitOrToe(HumanoidBoneId id) => id is
        HumanoidBoneId.LeftToes
        or HumanoidBoneId.RightToes
        or (>= HumanoidBoneId.LeftThumbMetacarpal and <= HumanoidBoneId.LeftLittleDistal)
        or (>= HumanoidBoneId.RightThumbMetacarpal and <= HumanoidBoneId.RightLittleDistal);

    private static void PropagateLeafOrientationIfMissingChild(
        HumanoidBoneId leaf,
        HumanoidBoneId parent,
        IReadOnlyDictionary<HumanoidBoneId, Vector3> positions,
        Dictionary<HumanoidBoneId, Quaternion> anatomical)
    {
        if (!positions.ContainsKey(leaf)) return;
        if (TryGetReferenceDirectionAndChild(leaf, positions, out _, out _)) return;
        if (anatomical.TryGetValue(parent, out var parentRot))
            anatomical[leaf] = parentRot;
    }

    private static bool TryGetReferenceDirectionAndChild(
        HumanoidBoneId boneId,
        IReadOnlyDictionary<HumanoidBoneId, Vector3> positions,
        out Vector3 canonicalDirection,
        out Vector3 childPosition)
    {
        canonicalDirection = default;
        childPosition = default;

        (Vector3 dir, HumanoidBoneId[] preferredChildren) = boneId switch
        {
            HumanoidBoneId.Spine => (Vector3.UnitY, new[] { HumanoidBoneId.Chest, HumanoidBoneId.UpperChest, HumanoidBoneId.Neck, HumanoidBoneId.Head }),
            HumanoidBoneId.Chest => (Vector3.UnitY, new[] { HumanoidBoneId.UpperChest, HumanoidBoneId.Neck, HumanoidBoneId.Head }),
            HumanoidBoneId.UpperChest => (Vector3.UnitY, new[] { HumanoidBoneId.Neck, HumanoidBoneId.Head }),
            HumanoidBoneId.Neck => (Vector3.UnitY, new[] { HumanoidBoneId.Head }),

            HumanoidBoneId.LeftShoulder => (Vector3.UnitX, new[] { HumanoidBoneId.LeftUpperArm }),
            HumanoidBoneId.LeftUpperArm => (Vector3.UnitX, new[] { HumanoidBoneId.LeftLowerArm }),
            HumanoidBoneId.LeftLowerArm => (Vector3.UnitX, new[] { HumanoidBoneId.LeftHand }),
            HumanoidBoneId.LeftHand => (Vector3.UnitX, new[] { HumanoidBoneId.LeftMiddleProximal, HumanoidBoneId.LeftIndexProximal }),

            HumanoidBoneId.RightShoulder => (-Vector3.UnitX, new[] { HumanoidBoneId.RightUpperArm }),
            HumanoidBoneId.RightUpperArm => (-Vector3.UnitX, new[] { HumanoidBoneId.RightLowerArm }),
            HumanoidBoneId.RightLowerArm => (-Vector3.UnitX, new[] { HumanoidBoneId.RightHand }),
            HumanoidBoneId.RightHand => (-Vector3.UnitX, new[] { HumanoidBoneId.RightMiddleProximal, HumanoidBoneId.RightIndexProximal }),

            HumanoidBoneId.LeftUpperLeg => (-Vector3.UnitY, new[] { HumanoidBoneId.LeftLowerLeg }),
            HumanoidBoneId.LeftLowerLeg => (-Vector3.UnitY, new[] { HumanoidBoneId.LeftFoot }),

            HumanoidBoneId.RightUpperLeg => (-Vector3.UnitY, new[] { HumanoidBoneId.RightLowerLeg }),
            HumanoidBoneId.RightLowerLeg => (-Vector3.UnitY, new[] { HumanoidBoneId.RightFoot }),

            _ => (default, Array.Empty<HumanoidBoneId>()),
        };

        if (preferredChildren.Length == 0)
            return false;

        foreach (HumanoidBoneId candidateChild in preferredChildren)
        {
            if (positions.TryGetValue(candidateChild, out childPosition))
            {
                canonicalDirection = dir;
                return true;
            }
        }

        return false;
    }

    private static Quaternion GetPresetRotation(
        HumanoidBoneId id,
        Quaternion leftArmRot,
        Quaternion rightArmRot,
        Quaternion leftLegRot,
        Quaternion rightLegRot) => id switch
    {
        HumanoidBoneId.LeftUpperArm
            or HumanoidBoneId.LeftLowerArm
            or HumanoidBoneId.LeftHand
            or >= HumanoidBoneId.LeftThumbMetacarpal and <= HumanoidBoneId.LeftLittleDistal => leftArmRot,

        HumanoidBoneId.RightUpperArm
            or HumanoidBoneId.RightLowerArm
            or HumanoidBoneId.RightHand
            or >= HumanoidBoneId.RightThumbMetacarpal and <= HumanoidBoneId.RightLittleDistal => rightArmRot,

        HumanoidBoneId.LeftUpperLeg
            or HumanoidBoneId.LeftLowerLeg
            or HumanoidBoneId.LeftFoot
            or HumanoidBoneId.LeftToes => leftLegRot,

        HumanoidBoneId.RightUpperLeg
            or HumanoidBoneId.RightLowerLeg
            or HumanoidBoneId.RightFoot
            or HumanoidBoneId.RightToes => rightLegRot,

        _ => Quaternion.Identity,
    };
}

/// <summary>
/// Computes T-Pose / A-Pose reference bind-pose deltas and composes exact invertible retargeting rotations
/// across skeletons with differing rest poses, local joint rest frames, and coordinate conventions.
/// </summary>
public static class BindPoseNormalizer
{
    private const double MinDirectionSquaredLength = 1e-24;

    /// <summary>
    /// Computes the shortest-arc unit quaternion rotating <paramref name="fromDirection"/> onto
    /// <paramref name="toDirection"/>, handling parallel and 180-degree antiparallel inputs without NaN/Inf.
    /// </summary>
    public static Quaternion CreateShortestArcRotation(Vector3 fromDirection, Vector3 toDirection)
    {
        CoordinateSystemTransform.ValidateFinite(fromDirection, nameof(fromDirection));
        CoordinateSystemTransform.ValidateFinite(toDirection, nameof(toDirection));

        (double fx, double fy, double fz) = NormalizeDirection(fromDirection, nameof(fromDirection));
        (double tx, double ty, double tz) = NormalizeDirection(toDirection, nameof(toDirection));

        double dot = fx * tx + fy * ty + fz * tz;
        if (dot >= 1.0 - 1e-12)
            return Quaternion.Identity;

        if (dot <= -1.0 + 1e-12)
        {
            // Antiparallel 180-degree rotation: choose a stable unit axis orthogonal to fromDirection.
            double refX = Math.Abs(fx) < 0.9 ? 1.0 : 0.0;
            double refY = Math.Abs(fx) < 0.9 ? 0.0 : 1.0;
            double ax = fy * 0.0 - fz * refY;
            double ay = fz * refX - fx * 0.0;
            double az = fx * refY - fy * refX;
            double axisLen = Math.Sqrt(ax * ax + ay * ay + az * az);
            return new Quaternion((float)(ax / axisLen), (float)(ay / axisLen), (float)(az / axisLen), 0f);
        }

        double cx = fy * tz - fz * ty;
        double cy = fz * tx - fx * tz;
        double cz = fx * ty - fy * tx;
        double w = 1.0 + dot;
        double qLen = Math.Sqrt(cx * cx + cy * cy + cz * cz + w * w);
        return new Quaternion((float)(cx / qLen), (float)(cy / qLen), (float)(cz / qLen), (float)(w / qLen));
    }

    /// <summary>
    /// Computes the world-space bind-pose delta rotation mapping Target's bind pose to Source's bind pose:
    /// <c>delta = sourceBindWorld * Conjugate(targetBindWorld)</c>.
    /// </summary>
    public static Quaternion ComputeBindPoseDelta(Quaternion sourceBindWorld, Quaternion targetBindWorld)
    {
        Quaternion src = CoordinateSystemTransform.NormalizeFiniteQuaternion(sourceBindWorld, nameof(sourceBindWorld));
        Quaternion tgt = CoordinateSystemTransform.NormalizeFiniteQuaternion(targetBindWorld, nameof(targetBindWorld));
        return CoordinateSystemTransform.NormalizeFiniteQuaternion(src * Quaternion.Conjugate(tgt), nameof(sourceBindWorld));
    }

    /// <summary>
    /// Computes the local rotation required to move a bone from its skeleton's bind pose into the canonical T-Pose.
    /// Equivalent to retargeting an identity T-Pose rotation onto this skeleton.
    /// </summary>
    public static Quaternion ComputeToCanonicalPoseLocalRotation(
        Quaternion boneBindWorld,
        Quaternion parentBindWorld,
        Quaternion? localFrameBindWorld = null) =>
        RetargetLocalRotation(
            sourceLocalRotation: Quaternion.Identity,
            sourceBindWorld: Quaternion.Identity,
            sourceParentBindWorld: Quaternion.Identity,
            targetBindWorld: boneBindWorld,
            targetParentBindWorld: parentBindWorld,
            sourceLocalFrameBindWorld: Quaternion.Identity,
            targetLocalFrameBindWorld: localFrameBindWorld);

    /// <summary>
    /// Retargets a single bone's local animated delta rotation from Source to Target in a common coordinate space:
    /// <code>
    /// qSourceWorld = sourceFrame * qSourceLocal * inv(sourceFrame)
    /// deltaParent  = sourceParentBind * inv(targetParentBind)
    /// deltaBone    = sourceBind * inv(targetBind)
    /// qTargetWorld = inv(deltaParent) * qSourceWorld * deltaBone
    /// qTargetLocal = inv(targetFrame) * qTargetWorld * targetFrame
    /// </code>
    /// This transform is algebraically invertible under Source/Target swap.
    /// </summary>
    public static Quaternion RetargetLocalRotation(
        Quaternion sourceLocalRotation,
        Quaternion sourceBindWorld,
        Quaternion sourceParentBindWorld,
        Quaternion targetBindWorld,
        Quaternion targetParentBindWorld,
        Quaternion? sourceLocalFrameBindWorld = null,
        Quaternion? targetLocalFrameBindWorld = null)
    {
        Quaternion qSrcLocal = CoordinateSystemTransform.NormalizeFiniteQuaternion(sourceLocalRotation, nameof(sourceLocalRotation));
        Quaternion srcBind = CoordinateSystemTransform.NormalizeFiniteQuaternion(sourceBindWorld, nameof(sourceBindWorld));
        Quaternion srcParentBind = CoordinateSystemTransform.NormalizeFiniteQuaternion(sourceParentBindWorld, nameof(sourceParentBindWorld));
        Quaternion tgtBind = CoordinateSystemTransform.NormalizeFiniteQuaternion(targetBindWorld, nameof(targetBindWorld));
        Quaternion tgtParentBind = CoordinateSystemTransform.NormalizeFiniteQuaternion(targetParentBindWorld, nameof(targetParentBindWorld));

        Quaternion srcFrame = sourceLocalFrameBindWorld.HasValue
            ? CoordinateSystemTransform.NormalizeFiniteQuaternion(sourceLocalFrameBindWorld.Value, nameof(sourceLocalFrameBindWorld))
            : Quaternion.Identity;
        Quaternion tgtFrame = targetLocalFrameBindWorld.HasValue
            ? CoordinateSystemTransform.NormalizeFiniteQuaternion(targetLocalFrameBindWorld.Value, nameof(targetLocalFrameBindWorld))
            : Quaternion.Identity;

        Quaternion qSrcWorldEquiv = srcFrame * qSrcLocal * Quaternion.Conjugate(srcFrame);
        Quaternion deltaParent = srcParentBind * Quaternion.Conjugate(tgtParentBind);
        Quaternion deltaBone = srcBind * Quaternion.Conjugate(tgtBind);
        Quaternion qTgtWorldEquiv = Quaternion.Conjugate(deltaParent) * qSrcWorldEquiv * deltaBone;
        Quaternion qTgtLocal = Quaternion.Conjugate(tgtFrame) * qTgtWorldEquiv * tgtFrame;

        return CoordinateSystemTransform.NormalizeFiniteQuaternion(qTgtLocal, nameof(sourceLocalRotation));
    }

    /// <summary>
    /// Retargets a dictionary of local humanoid bone rotations from <paramref name="sourceBindPose"/>
    /// to <paramref name="targetBindPose"/>. When <paramref name="coordinateTransform"/> is supplied,
    /// <paramref name="sourceLocalRotations"/> and <paramref name="sourceBindPose"/> are assumed to be
    /// expressed in <see cref="CoordinateSystemTransform.Source"/> space and converted into
    /// <see cref="CoordinateSystemTransform.Target"/> space prior to bind-pose composition.
    /// </summary>
    public static IReadOnlyDictionary<HumanoidBoneId, Quaternion> RetargetPose(
        IReadOnlyDictionary<HumanoidBoneId, Quaternion> sourceLocalRotations,
        SkeletonBindPose sourceBindPose,
        SkeletonBindPose targetBindPose,
        CoordinateSystemTransform? coordinateTransform = null,
        bool includeBindPoseDifferences = false)
    {
        ArgumentNullException.ThrowIfNull(sourceLocalRotations);
        ArgumentNullException.ThrowIfNull(sourceBindPose);
        ArgumentNullException.ThrowIfNull(targetBindPose);

        var boneIds = new HashSet<HumanoidBoneId>(sourceLocalRotations.Keys);
        if (includeBindPoseDifferences)
        {
            foreach (HumanoidBoneId id in targetBindPose.Bones.Keys)
                boneIds.Add(id);
            foreach (HumanoidBoneId id in sourceBindPose.Bones.Keys)
                boneIds.Add(id);
        }

        var result = new Dictionary<HumanoidBoneId, Quaternion>(boneIds.Count);
        foreach (HumanoidBoneId id in boneIds)
        {
            Quaternion rawSourceLocal = sourceLocalRotations.TryGetValue(id, out var q) ? q : Quaternion.Identity;
            result.Add(id, RetargetBone(id, rawSourceLocal, sourceBindPose, targetBindPose, coordinateTransform));
        }

        return new ReadOnlyDictionary<HumanoidBoneId, Quaternion>(result);
    }

    internal static Quaternion RetargetBone(
        HumanoidBoneId id, Quaternion rawSourceLocal, SkeletonBindPose sourceBindPose,
        SkeletonBindPose targetBindPose, CoordinateSystemTransform? coordinateTransform)
    {
        BoneBindPose srcBone = sourceBindPose.GetBoneOrDefault(id);
        BoneBindPose tgtBone = targetBindPose.GetBoneOrDefault(id);
        Quaternion srcParentBind = sourceBindPose.GetParentAnatomicalBindWorldRotation(id);
        Quaternion tgtParentBind = targetBindPose.GetParentAnatomicalBindWorldRotation(id);

        Quaternion srcLocal = coordinateTransform is null
            ? rawSourceLocal
            : coordinateTransform.TransformRotation(rawSourceLocal);
        Quaternion srcBind = coordinateTransform is null
            ? srcBone.AnatomicalBindWorldRotation
            : coordinateTransform.TransformRotation(srcBone.AnatomicalBindWorldRotation);
        Quaternion srcParent = coordinateTransform is null
            ? srcParentBind
            : coordinateTransform.TransformRotation(srcParentBind);
        Quaternion srcFrame = coordinateTransform is null
            ? srcBone.LocalFrameBindWorldRotation
            : coordinateTransform.TransformRotation(srcBone.LocalFrameBindWorldRotation);

        return RetargetLocalRotation(
            srcLocal,
            srcBind,
            srcParent,
            tgtBone.AnatomicalBindWorldRotation,
            tgtParentBind,
            srcFrame,
            tgtBone.LocalFrameBindWorldRotation);
    }

    /// <summary>
    /// Retargets a root / hips translation delta from Source to Target using each skeleton's native hips height
    /// (<paramref name="sourceHipsHeight"/> in Source units, <paramref name="targetHipsHeight"/> in Target units)
    /// and optional coordinate axis conversion without double-applying unit scale.
    /// </summary>
    public static Vector3 RetargetRootTranslation(
        Vector3 sourceTranslation,
        float sourceHipsHeight,
        float targetHipsHeight,
        CoordinateSystemTransform? coordinateTransform = null)
    {
        CoordinateSystemTransform.ValidateFinite(sourceTranslation, nameof(sourceTranslation));
        if (!float.IsFinite(sourceHipsHeight) || sourceHipsHeight <= 0f)
            throw new ArgumentOutOfRangeException(nameof(sourceHipsHeight), sourceHipsHeight, "Source hips height must be finite and positive.");
        if (!float.IsFinite(targetHipsHeight) || targetHipsHeight <= 0f)
            throw new ArgumentOutOfRangeException(nameof(targetHipsHeight), targetHipsHeight, "Target hips height must be finite and positive.");

        Vector3 oriented = coordinateTransform is null
            ? sourceTranslation
            : coordinateTransform.TransformDirection(sourceTranslation);

        double ratio = (double)targetHipsHeight / sourceHipsHeight;
        var result = new Vector3(
            (float)(oriented.X * ratio),
            (float)(oriented.Y * ratio),
            (float)(oriented.Z * ratio));

        if (!float.IsFinite(result.X) || !float.IsFinite(result.Y) || !float.IsFinite(result.Z))
            throw new OverflowException("Retargeted root translation overflowed single-precision finite range.");

        return result;
    }

    /// <summary>Returns the canonical humanoid hierarchy parent for <paramref name="boneId"/>.</summary>
    public static HumanoidBoneId? GetCanonicalParent(HumanoidBoneId boneId) => boneId switch
    {
        HumanoidBoneId.Hips => null,
        HumanoidBoneId.Spine => HumanoidBoneId.Hips,
        HumanoidBoneId.Chest => HumanoidBoneId.Spine,
        HumanoidBoneId.UpperChest => HumanoidBoneId.Chest,
        HumanoidBoneId.Neck => HumanoidBoneId.UpperChest,
        HumanoidBoneId.Head => HumanoidBoneId.Neck,
        HumanoidBoneId.LeftEye or HumanoidBoneId.RightEye or HumanoidBoneId.Jaw => HumanoidBoneId.Head,

        HumanoidBoneId.LeftShoulder => HumanoidBoneId.UpperChest,
        HumanoidBoneId.LeftUpperArm => HumanoidBoneId.LeftShoulder,
        HumanoidBoneId.LeftLowerArm => HumanoidBoneId.LeftUpperArm,
        HumanoidBoneId.LeftHand => HumanoidBoneId.LeftLowerArm,

        HumanoidBoneId.RightShoulder => HumanoidBoneId.UpperChest,
        HumanoidBoneId.RightUpperArm => HumanoidBoneId.RightShoulder,
        HumanoidBoneId.RightLowerArm => HumanoidBoneId.RightUpperArm,
        HumanoidBoneId.RightHand => HumanoidBoneId.RightLowerArm,

        HumanoidBoneId.LeftUpperLeg => HumanoidBoneId.Hips,
        HumanoidBoneId.LeftLowerLeg => HumanoidBoneId.LeftUpperLeg,
        HumanoidBoneId.LeftFoot => HumanoidBoneId.LeftLowerLeg,
        HumanoidBoneId.LeftToes => HumanoidBoneId.LeftFoot,

        HumanoidBoneId.RightUpperLeg => HumanoidBoneId.Hips,
        HumanoidBoneId.RightLowerLeg => HumanoidBoneId.RightUpperLeg,
        HumanoidBoneId.RightFoot => HumanoidBoneId.RightLowerLeg,
        HumanoidBoneId.RightToes => HumanoidBoneId.RightFoot,

        HumanoidBoneId.LeftThumbMetacarpal => HumanoidBoneId.LeftHand,
        HumanoidBoneId.LeftThumbProximal => HumanoidBoneId.LeftThumbMetacarpal,
        HumanoidBoneId.LeftThumbDistal => HumanoidBoneId.LeftThumbProximal,
        HumanoidBoneId.LeftIndexProximal => HumanoidBoneId.LeftHand,
        HumanoidBoneId.LeftIndexIntermediate => HumanoidBoneId.LeftIndexProximal,
        HumanoidBoneId.LeftIndexDistal => HumanoidBoneId.LeftIndexIntermediate,
        HumanoidBoneId.LeftMiddleProximal => HumanoidBoneId.LeftHand,
        HumanoidBoneId.LeftMiddleIntermediate => HumanoidBoneId.LeftMiddleProximal,
        HumanoidBoneId.LeftMiddleDistal => HumanoidBoneId.LeftMiddleIntermediate,
        HumanoidBoneId.LeftRingProximal => HumanoidBoneId.LeftHand,
        HumanoidBoneId.LeftRingIntermediate => HumanoidBoneId.LeftRingProximal,
        HumanoidBoneId.LeftRingDistal => HumanoidBoneId.LeftRingIntermediate,
        HumanoidBoneId.LeftLittleProximal => HumanoidBoneId.LeftHand,
        HumanoidBoneId.LeftLittleIntermediate => HumanoidBoneId.LeftLittleProximal,
        HumanoidBoneId.LeftLittleDistal => HumanoidBoneId.LeftLittleIntermediate,

        HumanoidBoneId.RightThumbMetacarpal => HumanoidBoneId.RightHand,
        HumanoidBoneId.RightThumbProximal => HumanoidBoneId.RightThumbMetacarpal,
        HumanoidBoneId.RightThumbDistal => HumanoidBoneId.RightThumbProximal,
        HumanoidBoneId.RightIndexProximal => HumanoidBoneId.RightHand,
        HumanoidBoneId.RightIndexIntermediate => HumanoidBoneId.RightIndexProximal,
        HumanoidBoneId.RightIndexDistal => HumanoidBoneId.RightIndexIntermediate,
        HumanoidBoneId.RightMiddleProximal => HumanoidBoneId.RightHand,
        HumanoidBoneId.RightMiddleIntermediate => HumanoidBoneId.RightMiddleProximal,
        HumanoidBoneId.RightMiddleDistal => HumanoidBoneId.RightMiddleIntermediate,
        HumanoidBoneId.RightRingProximal => HumanoidBoneId.RightHand,
        HumanoidBoneId.RightRingIntermediate => HumanoidBoneId.RightRingProximal,
        HumanoidBoneId.RightRingDistal => HumanoidBoneId.RightRingIntermediate,
        HumanoidBoneId.RightLittleProximal => HumanoidBoneId.RightHand,
        HumanoidBoneId.RightLittleIntermediate => HumanoidBoneId.RightLittleProximal,
        HumanoidBoneId.RightLittleDistal => HumanoidBoneId.RightLittleIntermediate,

        _ => throw new ArgumentOutOfRangeException(nameof(boneId), boneId, "Unknown humanoid bone identifier."),
    };

    private static (double X, double Y, double Z) NormalizeDirection(Vector3 v, string paramName)
    {
        double lengthSq = (double)v.X * v.X + (double)v.Y * v.Y + (double)v.Z * v.Z;
        if (!double.IsFinite(lengthSq) || lengthSq <= MinDirectionSquaredLength)
            throw new ArgumentException("Direction vector must be finite and non-zero.", paramName);

        double invLength = 1.0 / Math.Sqrt(lengthSq);
        return (v.X * invLength, v.Y * invLength, v.Z * invLength);
    }
}
