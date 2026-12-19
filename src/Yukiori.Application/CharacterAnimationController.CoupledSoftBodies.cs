// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Animation;
using Yukiori.Core;
using Yukiori.Physics;

namespace Yukiori.Application;

public sealed partial class CharacterAnimationController
{
    private PmxCoupledSoftBodyPlayback? sharedCoupledSoftBodies;
    private PmxCoupledSoftBodyPlayback? CoupledSoftBodies => physics?.CoupledSoftBodies ?? sharedCoupledSoftBodies;
    public bool UsesCoupledSoftBodies => CoupledSoftBodies is not null;

    /// <summary>Explicitly selects a coupled numerical owner. Prepares a complete replacement before publication;
    /// pin targets use pre-physics skinning, unlike the independent one-way soft backend.</summary>
    public void EnableCoupledPhysicsAt(ICharacterPhysicsBackend backend, double frame, bool enableIk = true, bool enableMorphs = true)
    {
        ObjectDisposedException.ThrowIf(disposed, this); ArgumentNullException.ThrowIfNull(backend);
        if (OwnsBackend(backend)) throw new InvalidOperationException("A replacement coupled world requires a newly owned backend.");
        CharacterPhysicsPlayback? candidate = null; bool transferred = false;
        try
        {
            ValidateFrame(frame);
            if (!SupportsSoftBodies) throw new NotSupportedException("Model contains no PMX soft bodies.");
            if (backend is not ICharacterSoftBodyProvider) throw new NotSupportedException("The selected backend does not provide a coupled rigid-soft world.");
            if (sharedPhysicsStatus is not null) throw new InvalidOperationException("Detach shared physics before replacing an independent world.");
            frame = Math.Min(frame, DurationFrames);
            var prepared = PrepareMorphs(frame, enableMorphs); var adapted = PmxCharacterPhysicsAdapter.Convert(model);
            transferred = true; candidate = new(animator, adapted.Definition, backend); candidate.EnableCoupledSoftBodies(model);
            var pose = candidate.ResetAt(frame, Evaluation(frame, enableIk, enableMorphs));
            var scene = CreateScene(pose, prepared, candidate.CoupledSoftBodies!.Apply(pose.Vertices));
            var previous = physics; var previousSoft = softBodies;
            physics = candidate; candidate = null; physicsBackend = backend; diagnostics.SetPhysicsDiagnostics(adapted.Diagnostics);
            softBodies = null; softBackend = null; softBackendName = null;
            StorePreparedScene(pose, frame, enableIk, enableMorphs, prepared, scene, atReset: true);
            diagnostics.Retire(previous, "Retired coupled world cleanup failed");
            diagnostics.Retire(previousSoft, "Retired standalone soft cleanup failed");
        }
        catch (Exception error)
        {
            PhysicsCleanup.DisposeAfterFailure(transferred ? candidate : backend, error);
            throw;
        }
    }

    internal void ResetSharedCoupledSoftBodies(SharedCharacterPhysicsSession world, Guid actorId, Matrix4x4 placement,
        SharedPreparedPhysicsSample prepared)
    {
        var candidate = new PmxCoupledSoftBodyPlayback(model, world.CreateSoftBodyBinding(actorId), prepared.BeforePhysicsVertices(), placement);
        var previous = sharedCoupledSoftBodies; sharedCoupledSoftBodies = candidate; previous?.Dispose();
    }

    internal Vector3[]? PrepareCoupledTargets(SharedPreparedPhysicsSample prepared)
        => sharedCoupledSoftBodies?.PrepareTargets(prepared.BeforePhysicsVertices());
    internal void PublishCoupledTargets(Vector3[]? targets, bool frozen, bool updateTargets = true)
    { if (targets is not null) sharedCoupledSoftBodies!.PublishTargets(targets, frozen, updateTargets); }

    internal SharedPreparedPhysicsSample ProjectCoupledParent(bool ik, bool morphs, IReadOnlySet<int> disabled,
        IReadOnlyDictionary<int, Matrix4x4>? parents, IReadOnlyDictionary<int, OutsideParentTrackWindow>? windows)
    {
        Matrix4x4[] Project(IReadOnlyDictionary<int, Matrix4x4>? outside)
            => PreviewCoupledBoundary(DurationFrames, ik, morphs, outside, disabled, frozen: true, windows);
        var prepared = PrepareMorphs(DurationFrames, morphs);
        return new(this, DurationFrames, ik, morphs, prepared, null, Project(parents), [], null, false)
            { ProjectFrozen = Project };
    }

    // Preflight the complete dependency graph before any outside-parent setter, gravity, node, body-mode or clock mutation.
    internal Matrix4x4[] PreviewCoupledBoundary(double frame, bool ik, bool morphs, IReadOnlyDictionary<int, Matrix4x4>? parents,
        IReadOnlySet<int> disabled, bool frozen, IReadOnlyDictionary<int, OutsideParentTrackWindow>? trackWindows = null)
    {
        var next = CopyOutsideParents(parents);
        bool fullEvalFrozen = frozen && RequiresFullEvaluationForFrozenOutsideParents(next, !TrackWindowsEqual(outsideParentTrackWindows, trackWindows));
        if (frozen && (!fullEvalFrozen || SupportsPhysics || UsesCoupledSoftBodies))
        {
            var worlds = fullEvalFrozen
                ? RebuildFrozenPalette(ik, morphs, disabled, next, trackWindows, capture: false).World
                : frozenReprojector.FrozenWorlds(BoneWorldMatrices, outsideParents, next, attachmentPose, DurationFrames);
            if (CoupledSoftBodies is { SupportsFrozenCollisionSurface: true } frozenSoft)
            {
                var prepared = PrepareMorphs(DurationFrames, sampledMorphs);
                var pose = animator.SkinWorldPose(worlds, Evaluation(DurationFrames, sampledIk, sampledMorphs).Morphs);
                var baseline = frozenReprojector.ResolveSoftBaseline(sampled.Surface.Snapshot.Vertices);
                var anchor = frozenReprojector.ResolveAnchor(BoneWorldMatrices, outsideParents);
                var vertices = frozenReprojector.ReprojectFrozenSoftVertices(anchor.BoneWorlds, pose, baseline);
                _ = frozenSoft.PrepareFrozenSurface(vertices);
                _ = CreateScene(pose, prepared, vertices);
            }
            else _ = frozenReprojector.CoupledFrozenDelta(CoupledSoftBodies, BoneWorldMatrices, worlds);
            return worlds;
        }
        var driven = model.RigidBodies.Where(body => body.BoneIndex >= 0 && body.Operation != Yukiori.Formats.PmxRigidBodyOperation.Static
            && !disabled.Contains(body.BoneIndex)).Select(body => body.BoneIndex).Distinct().ToArray();
        var options = Evaluation(frame, ik, morphs) with
            { OutsideParents = next, PhysicsDrivenBoneIndices = driven, OutsideParentTrackWindows = trackWindows };
        _ = PrepareMorphs(frame, morphs);
        using var sample = animator.BeginPhysicsSample(frame, options);
        var before = sample.BeforePhysicsBoneWorldMatrices.ToArray();
        if (CoupledSoftBodies is { } soft) _ = soft.PrepareTargets(animator.SkinWorldPose(before, options.Morphs).Vertices);
        return before;
    }
}
