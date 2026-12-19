// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Animation;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;

namespace Yukiori.Application;

internal sealed class CharacterFrozenAttachmentReprojector
{
    private readonly PmxModel model;
    private readonly CharacterAnimator animator;

    // Immutable frozen display baseline. A capable coupled provider also projects its live collider;
    // the solver keeps its original saved nodes, velocities and remainder.
    // Advance remains forbidden until an explicit seek/reset restarts it at a new sampled pose.
    private Matrix4x4[]? frozenBoneWorlds;
    private IReadOnlyDictionary<int, Matrix4x4>? frozenOutsideParents;
    private SceneVertex[]? frozenSoftVertices;
    private int[]? softVertexIndices;

    public CharacterFrozenAttachmentReprojector(PmxModel model, CharacterAnimator animator)
    {
        this.model = model;
        this.animator = animator;
    }

    internal readonly record struct FrozenAnchor(
        Matrix4x4[] BoneWorlds,
        IReadOnlyDictionary<int, Matrix4x4>? OutsideParents);

    internal readonly record struct FrozenAnchorState(
        Matrix4x4[]? BoneWorlds,
        IReadOnlyDictionary<int, Matrix4x4>? OutsideParents,
        SceneVertex[]? SoftVertices);

    private int[] SoftVertexIndices => softVertexIndices ??= PmxSoftBodyAdapter.Convert(model).Definitions
        .SelectMany(definition => definition.VertexIndices).Distinct().ToArray();

    public bool HasFrozenAnchor => frozenBoneWorlds is not null;

    public bool HasAnyFrozenState => frozenBoneWorlds is not null
        || frozenOutsideParents is not null
        || frozenSoftVertices is not null;

    public FrozenAnchor ResolveAnchor(
        IReadOnlyList<Matrix4x4> currentBoneWorlds,
        IReadOnlyDictionary<int, Matrix4x4>? currentOutsideParents)
    {
        var anchorWorlds = frozenBoneWorlds ?? currentBoneWorlds.ToArray();
        // Null is a meaningful baseline: PMM may attach a previously unattached stopped actor.
        var anchorParents = frozenBoneWorlds is not null ? frozenOutsideParents : currentOutsideParents;
        return new FrozenAnchor(anchorWorlds, anchorParents);
    }

    public SceneVertex[] ResolveSoftBaseline(ReadOnlySpan<SceneVertex> currentVertices)
        => frozenSoftVertices ?? currentVertices.ToArray();

    public void CommitAnchor(FrozenAnchor anchor, SceneVertex[]? softBaseline)
    {
        frozenBoneWorlds = anchor.BoneWorlds;
        frozenOutsideParents = anchor.OutsideParents;
        frozenSoftVertices = softBaseline;
    }

    public void CommitBoneAnchor(FrozenAnchor anchor)
    {
        frozenBoneWorlds = anchor.BoneWorlds;
        frozenOutsideParents = anchor.OutsideParents;
    }

    public FrozenAnchorState CaptureState()
        => new(frozenBoneWorlds, frozenOutsideParents, frozenSoftVertices);

    public void RestoreState(FrozenAnchorState state)
    {
        frozenBoneWorlds = state.BoneWorlds;
        frozenOutsideParents = state.OutsideParents;
        frozenSoftVertices = state.SoftVertices;
    }

    public void Clear()
    {
        frozenBoneWorlds = null;
        frozenOutsideParents = null;
        frozenSoftVertices = null;
    }

    public Matrix4x4[] FrozenWorlds(
        IReadOnlyList<Matrix4x4> currentBoneWorlds,
        IReadOnlyDictionary<int, Matrix4x4>? currentOutsideParents,
        Dictionary<int, Matrix4x4>? next,
        FrozenAttachmentPose? attachmentPose,
        uint durationFrames)
        => FrozenWorlds(ResolveAnchor(currentBoneWorlds, currentOutsideParents), next, attachmentPose, durationFrames);

    public Matrix4x4[] FrozenWorlds(
        FrozenAnchor anchor,
        Dictionary<int, Matrix4x4>? next,
        FrozenAttachmentPose? attachmentPose,
        uint durationFrames)
    {
        var anchorWorlds = anchor.BoneWorlds;
        var anchorParents = anchor.OutsideParents;
        if (attachmentPose is { } pose && pose.NeedsIk(anchorParents, next))
        {
            // Replay only the pose. Do not reset, advance or pull the frozen solver.
            var options = pose.Options with { OutsideParents = next, CaptureFrozenAttachments = false };
            return animator.SampleWorldPalette(durationFrames, options, pose).World;
        }

        var worlds = new Matrix4x4[anchorWorlds.Length];
        for (int bone = 0; bone < worlds.Length; bone++)
        {
            // Single-bone slot changes require full evaluation. For an unchanged slot
            // its rest offset cancels, so retain the original matrices for exact rebasing.
            var oldParent = animator.FrozenAttachment(bone, anchorParents, attachmentPose).Frame;
            var newParent = animator.FrozenAttachment(bone, next, attachmentPose).Frame;
            if (oldParent == newParent)
            {
                worlds[bone] = anchorWorlds[bone];
                continue;
            }

            // Preserve exact cancellation where the completed local bone frame is identity.
            if (anchorWorlds[bone] == oldParent)
            {
                worlds[bone] = newParent;
                continue;
            }

            if (!Matrix4x4.Invert(oldParent, out var inverse))
            {
                throw new NotSupportedException("Frozen outside-parent baseline is not invertible.");
            }

            worlds[bone] = anchorWorlds[bone] * inverse * newParent;
            worlds[bone].M14 = worlds[bone].M24 = worlds[bone].M34 = 0;
            worlds[bone].M44 = 1;
        }

        return worlds;
    }

    public SceneVertex[] ReprojectFrozenSoftVertices(Matrix4x4[] anchorWorlds, CharacterSample pose, SceneVertex[] baseline)
    {
        var oldMaps = animator.CalculateVertexSkinTransforms(anchorWorlds);
        var newMaps = animator.CalculateVertexSkinTransforms(pose.BoneWorldMatrices);
        var vertices = pose.Vertices.ToArray();
        foreach (int id in SoftVertexIndices)
        {
            if (!FiniteMap(oldMaps[id]) || !FiniteMap(newMaps[id])
                || !Matrix4x4.Invert(oldMaps[id], out var inverseOld) || !FiniteMap(inverseOld)
                || !Matrix4x4.Invert(newMaps[id], out _))
            {
                throw new NotSupportedException($"Frozen soft vertex {id} has a singular or invalid skin map; seek before refreshing.");
            }

            if (oldMaps[id] == newMaps[id])
            {
                vertices[id] = vertices[id] with { Position = baseline[id].Position, Normal = baseline[id].Normal };
                continue;
            }

            var delta = inverseOld * newMaps[id];
            if (!FiniteMap(delta) || !Matrix4x4.Invert(delta, out var inverseDelta) || !FiniteMap(inverseDelta))
            {
                throw new NotSupportedException($"Frozen soft vertex {id} has an invalid deformation map; seek before refreshing.");
            }

            var position = Vector3.Transform(baseline[id].Position, delta);
            var normal = Vector3.TransformNormal(baseline[id].Normal, Matrix4x4.Transpose(inverseDelta));
            if (!FiniteVector(position) || !FiniteVector(normal))
            {
                throw new NotSupportedException($"Frozen soft vertex {id} overflows its projected coordinates.");
            }

            float scale = MathF.Max(MathF.Abs(normal.X), MathF.Max(MathF.Abs(normal.Y), MathF.Abs(normal.Z)));
            normal = scale > 0 ? Vector3.Normalize(normal / scale) : Vector3.Zero;
            vertices[id] = vertices[id] with { Position = position, Normal = normal };
        }

        return vertices;
    }

    public SceneVertex[] RetainFrozenSoftVertices(CharacterSample pose, ReadOnlySpan<SceneVertex> previousVertices)
    {
        var vertices = pose.Vertices.ToArray();
        foreach (int id in SoftVertexIndices)
        {
            vertices[id] = vertices[id] with { Position = previousVertices[id].Position, Normal = previousVertices[id].Normal };
        }

        return vertices;
    }

    public Matrix4x4? CoupledFrozenDelta(
        PmxCoupledSoftBodyPlayback? coupledSoftBodies,
        IReadOnlyList<Matrix4x4> currentBoneWorlds,
        Matrix4x4[] nextWorlds)
    {
        if (coupledSoftBodies is null || coupledSoftBodies.SupportsFrozenCollisionSurface)
        {
            return null;
        }

        var oldMaps = animator.CalculateVertexSkinTransforms(currentBoneWorlds.ToArray());
        var nextMaps = animator.CalculateVertexSkinTransforms(nextWorlds);
        Matrix4x4? common = null;
        foreach (int vertex in SoftVertexIndices)
        {
            if (!Matrix4x4.Invert(oldMaps[vertex], out var inverse))
            {
                throw new NotSupportedException("Coupled frozen soft nodes have a singular skin map; seek before refreshing.");
            }

            var delta = inverse * nextMaps[vertex];
            delta.M14 = delta.M24 = delta.M34 = 0;
            delta.M44 = 1;
            try
            {
                PhysicsMath.ValidateRigid(delta, nameof(nextWorlds));
            }
            catch (ArgumentException error)
            {
                throw new NotSupportedException("Coupled frozen soft history requires a uniform rigid skin rebase.", error);
            }

            if (common is { } first && !EquivalentRigid(first, delta))
            {
                throw new NotSupportedException("Coupled frozen soft history cannot yet rebase different nodes by different skin maps; seek before refreshing.");
            }

            common ??= delta;
        }

        return common;
    }

    public bool CanDeferFrozenAttachmentBoundary(
        IReadOnlyDictionary<int, Matrix4x4>? currentOutsideParents,
        FrozenAttachmentPose? attachmentPose,
        bool softBodiesEnabled,
        bool hasFinalBonePose,
        IReadOnlyList<SceneOutsideParentBinding> bindings,
        IReadOnlyList<ScenePmmGroundOutsideParent> groundParents,
        bool trackWindowChanged)
    {
        if (trackWindowChanged || attachmentPose is { HasSplitIk: true } || softBodiesEnabled || model.SoftBodies.Count != 0 || !hasFinalBonePose)
        {
            return false;
        }

        var current = currentOutsideParents;
        int nonRootCount = 0;
        for (int i = 0; i < bindings.Count; i++)
        {
            int bone = bindings[i].BoneIndex;
            if (bone < 0) continue;
            if (current is null || !current.ContainsKey(bone))
            {
                return false;
            }

            nonRootCount++;
        }

        for (int i = 0; i < groundParents.Count; i++)
        {
            int bone = groundParents[i].BoneIndex;
            if (bone < 0) continue;
            if (current is null || !current.ContainsKey(bone))
            {
                return false;
            }

            for (int b = 0; b < bindings.Count; b++)
            {
                if (bindings[b].BoneIndex == bone) return false;
            }

            nonRootCount++;
        }

        int currentNonRootCount = 0;
        if (current is not null)
        {
            foreach (int key in current.Keys)
            {
                if (key >= 0) currentNonRootCount++;
            }
        }

        return nonRootCount == currentNonRootCount;
    }

    public static bool RequiresFullEvaluationForFrozenOutsideParents(
        IReadOnlyDictionary<int, Matrix4x4>? currentOutsideParents,
        IReadOnlyDictionary<int, Matrix4x4>? next,
        bool trackWindowChanged)
    {
        if (trackWindowChanged) return true;
        if (currentOutsideParents is not null)
        {
            // With unchanged slots the completed pose owns both the effective
            // parent spaces and the inputs needed to recompute split IK.
            foreach (int key in currentOutsideParents.Keys)
            {
                if (key >= 0 && (next is null || !next.ContainsKey(key))) return true;
            }
        }

        if (next is not null)
        {
            foreach (int key in next.Keys)
            {
                if (key >= 0 && (currentOutsideParents is null || !currentOutsideParents.ContainsKey(key))) return true;
            }
        }

        return false;
    }

    internal static bool EquivalentRigid(Matrix4x4 first, Matrix4x4 second)
        => Vector3.Distance(first.Translation, second.Translation) < 1e-4f
            && Vector3.Distance(Vector3.TransformNormal(Vector3.UnitX, first), Vector3.TransformNormal(Vector3.UnitX, second)) < 1e-4f
            && Vector3.Distance(Vector3.TransformNormal(Vector3.UnitY, first), Vector3.TransformNormal(Vector3.UnitY, second)) < 1e-4f
            && Vector3.Distance(Vector3.TransformNormal(Vector3.UnitZ, first), Vector3.TransformNormal(Vector3.UnitZ, second)) < 1e-4f;

    internal static bool FiniteVector(Vector3 value)
        => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    internal static bool FiniteMap(Matrix4x4 value)
        => FiniteVector(new(value.M11, value.M12, value.M13))
            && FiniteVector(new(value.M21, value.M22, value.M23))
            && FiniteVector(new(value.M31, value.M32, value.M33))
            && FiniteVector(value.Translation)
            && value.M14 == 0 && value.M24 == 0 && value.M34 == 0
            && float.IsFinite(value.M44) && MathF.Abs(value.M44 - 1) < 1e-4f;
}
